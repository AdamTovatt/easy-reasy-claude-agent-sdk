using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace EasyReasy.Claude.AgentSdk.Mcp;

/// <summary>
/// Reads what <see cref="McpArgumentContract"/> holds from the declared types. Create one per contract: the nullability reader it holds is not
/// thread-safe, and sharing one between registrations that run concurrently corrupts it for every later
/// registration in the process.
/// </summary>
internal sealed class McpArgumentReader
{
    private readonly NullabilityInfoContext _nullability = new NullabilityInfoContext();
    private readonly Dictionary<Type, ArgumentObject> _objects = new Dictionary<Type, ArgumentObject>();

    public ArgumentMember ReadParameter(ParameterInfo parameter)
    {
        return ReadMember(McpArgumentContract.ArgumentName(parameter), parameter.ParameterType, [parameter], parameter, parameter.HasDefaultValue);
    }

    /// <param name="jsonName">The name the argument is sent under.</param>
    /// <param name="type">The type it is read as.</param>
    /// <param name="declarations">Where it is declared, the one that receives the value first.</param>
    /// <param name="nullabilitySource">The declaration that says whether it may be null.</param>
    /// <param name="hasDefault">Whether leaving it out gives it a value of its own.</param>
    /// <param name="isRequired">Whether the serializer itself requires it.</param>
    /// <param name="converter">The converter the member itself names, if any.</param>
    private ArgumentMember ReadMember(
        string jsonName,
        Type type,
        IReadOnlyList<ICustomAttributeProvider> declarations,
        ICustomAttributeProvider nullabilitySource,
        bool hasDefault,
        bool isRequired = false,
        JsonConverter? converter = null)
    {
        ArgumentValue value = ReadValue(type, ReadNullability(nullabilitySource), converter);

        bool markedRequired = declarations.Any(d => d.IsDefined(typeof(RequiredAttribute), inherit: true));
        if (markedRequired)
            value = value with { AcceptsNull = false };

        if (ReadDescription(declarations) is string description)
            value = value with { Description = description };

        return new ArgumentMember(
            jsonName,
            value,
            IsRequired: isRequired || markedRequired || (!value.IsNullable && !hasDefault));
    }

    private static string? ReadDescription(IEnumerable<ICustomAttributeProvider> declarations)
        => declarations
            .SelectMany(d => d.GetCustomAttributes(typeof(DescriptionAttribute), inherit: true))
            .Cast<DescriptionAttribute>()
            .Select(d => d.Description)
            .FirstOrDefault(d => !string.IsNullOrWhiteSpace(d));

    private Nullability ReadNullability(ICustomAttributeProvider declaration)
    {
        switch (declaration)
        {
            case ParameterInfo parameter:
                NullabilityInfo ofParameter = _nullability.Create(parameter);
                return new Nullability(ofParameter, ofParameter.WriteState);
            case PropertyInfo property:
                // A property with no setter has no write nullability (it reports Unknown), so its getter's is what it declares.
                NullabilityInfo ofProperty = _nullability.Create(property);
                return new Nullability(ofProperty, property.SetMethod != null ? ofProperty.WriteState : ofProperty.ReadState);
            case FieldInfo field:
                NullabilityInfo ofField = _nullability.Create(field);
                return new Nullability(ofField, ofField.WriteState);
            default:
                throw new InvalidOperationException($"No nullability is known for {declaration.GetType().Name}.");
        }
    }

    private ArgumentValue ReadValue(Type declaredType, Nullability? nullability, JsonConverter? memberConverter = null)
    {
        // What a collection type of its own (class Names : List<string>) says about its items can't be read, so
        // those are held to nothing.
        bool isNullable = Nullable.GetUnderlyingType(declaredType) != null
            || (nullability == null ? !declaredType.IsValueType : nullability.State == NullabilityState.Nullable);

        Type type = Unwrap(declaredType);
        JsonTypeInfo contract = McpArgumentContract.BindingOptions.GetTypeInfo(type);
        JsonConverter? converter = memberConverter ?? (McpArgumentContract.HasOwnConverter(type) ? contract.Converter : null);

        return new ArgumentValue(
            converter != null ? new TypeShape.Converted(type, type.IsEnum ? WrittenValues(type, converter) : null) : ReadShape(type, contract, nullability),
            isNullable,
            AcceptsNull: isNullable || type == typeof(JsonElement) || ReadsNullItself(converter),
            ReadDescription([type]));
    }

    /// <summary>
    /// Whether the converter asked to be given nulls, so what one means is its to say.
    /// </summary>
    private static bool ReadsNullItself(JsonConverter? converter)
        => converter?.GetType().GetProperty(nameof(JsonConverter<object>.HandleNull))?.GetValue(converter) is true;

    /// <summary>
    /// How an enum's converter writes each of its values, which is what it is taken to read. Null when it can't write.
    /// </summary>
    private static IReadOnlyList<JsonElement>? WrittenValues(Type enumType, JsonConverter converter)
    {
        // Attached to a property, as it is where it is declared, and not added to the options: a converter that hands
        // the value on to the options it is given would get it back without end.
        JsonTypeInfo<WrittenValue> holder = JsonTypeInfo.CreateJsonTypeInfo<WrittenValue>(McpArgumentContract.BindingOptions);
        JsonPropertyInfo property = holder.CreateJsonPropertyInfo(converter.Type ?? enumType, "value");
        property.Get = held => ((WrittenValue)held).Value;
        property.CustomConverter = converter;
        holder.Properties.Add(property);

        try
        {
            return Enum.GetValues(enumType).Cast<object>()
                .Select(v => JsonSerializer.SerializeToElement(new WrittenValue(v), holder).GetProperty("value"))
                .DistinctBy(w => w.GetRawText())
                .ToList();
        }
        catch (Exception)
        {
            // Arguments are only read, so a converter may not support writing. That never costs the registration.
            return null;
        }
    }

    private sealed record WrittenValue(object Value);

    private TypeShape ReadShape(Type type, JsonTypeInfo contract, Nullability? nullability)
    {
        return contract.Kind switch
        {
            JsonTypeInfoKind.Dictionary => MapShape(DictionaryValueType(type) ?? typeof(object), nullability),
            JsonTypeInfoKind.Enumerable => ArrayShape(EnumerableElementType(type) ?? typeof(object), nullability),
            JsonTypeInfoKind.Object => new TypeShape.ObjectOf(ReadObject(type, contract)),
            _ => new TypeShape.Scalar(type)
        };
    }

    private TypeShape MapShape(Type valueType, Nullability? nullability)
        => new TypeShape.MapOf(ReadValue(valueType, nullability?.OfItems(valueType)));

    private TypeShape ArrayShape(Type elementType, Nullability? nullability)
        => new TypeShape.ArrayOf(ReadValue(elementType, nullability?.OfItems(elementType)));

    private ArgumentObject ReadObject(Type type, JsonTypeInfo contract)
    {
        if (_objects.TryGetValue(type, out ArgumentObject? known))
            return known;

        // Known before its members are read, so a type that refers back to itself finds itself.
        ArgumentObject read = new ArgumentObject(type, ReadDescription([type]));
        _objects[type] = read;
        read.SetMembers(ReadBoundMembers(contract));
        return read;
    }

    /// <summary>
    /// The members the serializer sets. One it never sets (computed, ignored, or without a setter it can use) is
    /// not an argument, since a value sent for it would go nowhere.
    /// </summary>
    private List<ArgumentMember> ReadBoundMembers(JsonTypeInfo contract)
    {
        ConstructorInfo? constructor = DeserializationConstructor(contract);
        ParameterInfo[] constructorParameters = constructor?.GetParameters() ?? [];
        Lazy<object?> untouched = new Lazy<object?>(() => CreateUntouched(contract, constructor));

        List<ArgumentMember> members = new List<ArgumentMember>();
        foreach (JsonPropertyInfo property in contract.Properties)
        {
            bool isIgnored = property.Get == null && property.Set == null;
            if (isIgnored || property.IsExtensionData || property.AttributeProvider is not MemberInfo member)
                continue;

            ParameterInfo? parameter = constructorParameters.FirstOrDefault(p =>
                p.ParameterType == property.PropertyType && string.Equals(p.Name, member.Name, StringComparison.OrdinalIgnoreCase));

            if (parameter == null && property.Set == null && !IsPopulated(property, contract))
                continue;

            // .NET 8 reads a generic type's T parameter as never null, whatever T allows, while the property
            // the parameter fills is read right.
            ICustomAttributeProvider nullabilitySource = parameter != null && !contract.Type.IsGenericType ? parameter : member;

            members.Add(ReadMember(
                property.Name,
                property.PropertyType,
                parameter != null ? [parameter, member] : [member],
                nullabilitySource,
                hasDefault: parameter != null ? parameter.HasDefaultValue : HasInitialValue(property, member, untouched),
                property.IsRequired,
                property.CustomConverter));
        }

        return members;
    }

    /// <summary>
    /// A new instance to read initializers from, its constructor given nothing. Null when the type can't be
    /// created that way, which leaves its initializers unknown.
    /// </summary>
    private static object? CreateUntouched(JsonTypeInfo contract, ConstructorInfo? constructor)
    {
        if (contract.Type.IsAbstract)
            return null;

        try
        {
            if (constructor == null)
                return contract.CreateObject?.Invoke();

            return constructor.Invoke(constructor.GetParameters().Select(McpArgumentContract.DefaultOf).ToArray());
        }
        catch (Exception)
        {
            // The constructor is its author's and may do anything, such as refuse to be given nothing. That
            // costs its defaults, never the registration.
            return null;
        }
    }

    /// <summary>
    /// Whether leaving the property out gives it a value: <c>[DefaultValue]</c> says so, or a new instance already
    /// holds one. An initializer that sets the type's own default (<c>int Count = 0</c>) can't be told from none
    /// without the attribute.
    /// </summary>
    private static bool HasInitialValue(JsonPropertyInfo property, MemberInfo member, Lazy<object?> untouched)
    {
        if (member.IsDefined(typeof(DefaultValueAttribute)))
            return true;

        if (property.IsRequired || property.Get == null || untouched.Value == null)
            return false;

        object? value;
        try
        {
            value = property.Get(untouched.Value);
        }
        catch (Exception)
        {
            // A getter that throws before the property is set has no default to give.
            return false;
        }

        return value != null && !(property.PropertyType.IsValueType && value.Equals(Activator.CreateInstance(property.PropertyType)));
    }

    private static bool IsPopulated(JsonPropertyInfo property, JsonTypeInfo contract)
        => (property.ObjectCreationHandling ?? contract.PreferredPropertyObjectCreationHandling) == JsonObjectCreationHandling.Populate
           && McpArgumentContract.BindingOptions.GetTypeInfo(property.PropertyType).Kind != JsonTypeInfoKind.None;

    /// <summary>
    /// The constructor with parameters the serializer creates the type with, or null when it uses none. Copies the
    /// serializer's documented rule, because the serializer of .NET 8, which this library targets, doesn't tell which
    /// it chose. From .NET 9 it does (JsonTypeInfo.ConstructorAttributeProvider and
    /// JsonPropertyInfo.AssociatedParameter), so targeting that replaces this method.
    /// </summary>
    internal static ConstructorInfo? DeserializationConstructor(JsonTypeInfo contract)
    {
        if (contract.CreateObject != null)
            return null;

        Type type = contract.Type;
        ConstructorInfo? marked = type
            .GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .FirstOrDefault(c => c.IsDefined(typeof(JsonConstructorAttribute)));
        if (marked != null)
            return marked;

        ConstructorInfo[] constructors = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        return constructors.Length == 1 ? constructors[0] : null;
    }

    private static Type? EnumerableElementType(Type type)
        => type.IsArray ? type.GetElementType() : InterfaceArguments(type, typeof(IEnumerable<>))?[0];

    private static Type? DictionaryValueType(Type type)
        => (InterfaceArguments(type, typeof(IDictionary<,>)) ?? InterfaceArguments(type, typeof(IReadOnlyDictionary<,>)))?[1];

    private static Type[]? InterfaceArguments(Type type, Type genericInterface)
        => type.GetInterfaces()
            .Append(type)
            .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == genericInterface)
            ?.GetGenericArguments();

    /// <summary>
    /// The type a value of <paramref name="type"/> holds: <c>T</c> for <c>Nullable&lt;T&gt;</c>, otherwise the type itself.
    /// </summary>
    private static Type Unwrap(Type type) => Nullable.GetUnderlyingType(type) ?? type;

    /// <summary>
    /// What a declaration says about null: for the value itself, and through <see cref="OfItems"/> for what it holds.
    /// </summary>
    private sealed record Nullability(NullabilityInfo Info, NullabilityState State)
    {
        public Nullability? OfItems(Type itemType)
        {
            NullabilityInfo? items = Info.ElementType ?? Info.GenericTypeArguments.LastOrDefault(a => a.Type == itemType);
            return items == null ? null : new Nullability(items, items.WriteState);
        }
    }
}
