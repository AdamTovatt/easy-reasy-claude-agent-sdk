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

        return new ArgumentMember(
            jsonName,
            value,
            IsRequired: isRequired || markedRequired || (!value.IsNullable && !hasDefault),
            ReadDescription(declarations));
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
        JsonConverter converter = memberConverter ?? contract.Converter;

        return new ArgumentValue(
            ReadShape(type, contract, nullability),
            isNullable,
            AcceptsNull: isNullable || type == typeof(JsonElement) || ReadsNullItself(converter),
            IsOpaque: memberConverter != null || contract.Kind == JsonTypeInfoKind.None);
    }

    /// <summary>
    /// Whether a converter from outside the serializer asked to be given nulls, so what one means is its to say.
    /// </summary>
    private static bool ReadsNullItself(JsonConverter converter)
        => !IsBuiltIn(converter) && converter.GetType().GetProperty(nameof(JsonConverter<object>.HandleNull))?.GetValue(converter) is true;

    private static bool IsBuiltIn(JsonConverter converter) => converter.GetType().Assembly == typeof(JsonConverter).Assembly;

    private TypeShape ReadShape(Type type, JsonTypeInfo contract, Nullability? nullability)
    {
        switch (contract.Kind)
        {
            case JsonTypeInfoKind.Dictionary:
                return MapShape(DictionaryValueType(type) ?? typeof(object), nullability);
            case JsonTypeInfoKind.Enumerable:
                return ArrayShape(EnumerableElementType(type) ?? typeof(object), nullability);
            case JsonTypeInfoKind.None when type.IsEnum || IsBuiltIn(contract.Converter):
                return new TypeShape.Scalar(type);
        }

        // A type with a converter of its own is described by how it is declared, the best guess at what the
        // converter reads. A call is not held to it.
        if (contract.Kind == JsonTypeInfoKind.None && DictionaryValueType(type) is Type valueType)
            return MapShape(valueType, nullability);
        if (contract.Kind == JsonTypeInfoKind.None && EnumerableElementType(type) is Type elementType)
            return ArrayShape(elementType, nullability);

        return new TypeShape.ObjectOf(ReadObject(type, contract));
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
        read.SetMembers(contract.Kind == JsonTypeInfoKind.Object ? ReadBoundMembers(contract) : ReadDeclaredProperties(type));
        return read;
    }

    /// <summary>
    /// The members the serializer sets. One it never sets (computed, ignored, or without a setter it can use) is
    /// not an argument, since a value sent for it would go nowhere.
    /// </summary>
    private List<ArgumentMember> ReadBoundMembers(JsonTypeInfo contract)
    {
        ConstructorInfo? constructor = contract.CreateObject == null ? DeserializationConstructor(contract.Type) : null;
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
    /// The public properties of a type a converter reads. Which of them the converter wants can't be known, so
    /// this only serves to describe the type.
    /// </summary>
    private List<ArgumentMember> ReadDeclaredProperties(Type type)
        => type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetMethod is { IsPublic: true } && p.GetIndexParameters().Length == 0)
            .Select(p => ReadMember(
                p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? JsonNamingPolicy.CamelCase.ConvertName(p.Name),
                p.PropertyType,
                [p],
                p,
                hasDefault: false))
            .ToList();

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
    /// The constructor with parameters the serializer creates the type with, chosen by its documented rule. The
    /// serializer of .NET 8 doesn't tell which it chose (JsonPropertyInfo.AssociatedParameter does from .NET 9),
    /// and reading it from the newer package would be this library's only dependency.
    /// </summary>
    private static ConstructorInfo? DeserializationConstructor(Type type)
    {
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
