using System.Buffers;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace EasyReasy.Claude.AgentSdk.Mcp;

/// <summary>
/// What one tool accepts as its arguments: the single description its input schema is written from and every call is
/// checked against, so the two can't disagree on what is required or may be null. Which members an object type has
/// comes from the serializer that binds them, as does whether a value is an object, a list, a dictionary or read as a
/// whole. Immutable once created, so concurrent calls can share it.
/// </summary>
internal sealed class McpArgumentContract
{
    /// <summary>
    /// How arguments are read. Only for reading: tool results are written with their own options.
    /// </summary>
    public static readonly JsonSerializerOptions BindingOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new EnumByNameConverterFactory() },
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    private static readonly JsonElement NoArguments = JsonSerializer.SerializeToElement(new Dictionary<string, object?>());

    private readonly IReadOnlyList<ParameterInfo> _parameters;
    private readonly bool _bindsWholeObject;

    private McpArgumentContract(IReadOnlyList<ParameterInfo> parameters, bool bindsWholeObject, ArgumentValue root)
    {
        _parameters = parameters;
        _bindsWholeObject = bindsWholeObject;
        Root = root;
    }

    /// <summary>The whole arguments object.</summary>
    public ArgumentValue Root { get; }

    /// <summary>
    /// The contract of a tool that takes <paramref name="parameters"/>. A single one that is read from an object binds
    /// from the whole arguments object, otherwise each binds from one property of it.
    /// </summary>
    public static McpArgumentContract Create(IReadOnlyList<ParameterInfo> parameters)
    {
        McpArgumentReader reader = new McpArgumentReader();
        List<ArgumentMember> arguments = parameters.Select(reader.ReadParameter).ToList();

        if (parameters.Count == 1 && BindsFromWholeObject(arguments[0].Value))
            return new McpArgumentContract(parameters, bindsWholeObject: true, arguments[0].Value);

        ArgumentObject root = new ArgumentObject();
        root.SetMembers(arguments);
        return new McpArgumentContract(
            parameters,
            bindsWholeObject: false,
            new ArgumentValue(new TypeShape.ObjectOf(root), IsNullable: false, AcceptsNull: false));
    }

    // The arguments are always an object, so a value that can't be read from one (a scalar or a list) is a property of
    // it even when it is the only parameter. Whether a type with its own converter can, only the converter knows: it gets
    // the whole object, as a class does, so one that reads anything else has to be one of several parameters or a member.
    private static bool BindsFromWholeObject(ArgumentValue value) => value.Shape switch
    {
        TypeShape.Scalar scalar => scalar.Type == typeof(object)
            || scalar.Type == typeof(JsonNode)
            || scalar.Type == typeof(JsonObject)
            || scalar.Type == typeof(JsonDocument),
        TypeShape.ArrayOf => false,
        TypeShape.Converted converted => !converted.Type.IsEnum,
        _ => true
    };

    /// <summary>
    /// The value each parameter gets from a call's arguments.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// Arguments are missing or null where they can't be, all of them named, or a separate parameter's argument can't
    /// be read as its type.
    /// </exception>
    /// <exception cref="JsonException">Something in a whole arguments object can't be read as its type.</exception>
    public object?[] Bind(JsonElement args)
    {
        if (_bindsWholeObject)
            return [PrepareForBinding(args).Deserialize(_parameters[0].ParameterType, BindingOptions)];

        JsonElement accepted = PrepareForBinding(args.ValueKind == JsonValueKind.Object ? args : NoArguments);
        Dictionary<string, JsonElement> sent = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty property in accepted.EnumerateObject())
            sent[property.Name] = property.Value;

        return _parameters.Select(p => BindParameter(p, sent)).ToArray();
    }

    private static object? BindParameter(ParameterInfo parameter, Dictionary<string, JsonElement> sent)
    {
        string name = ArgumentName(parameter);
        if (!sent.TryGetValue(name, out JsonElement value))
            return DefaultOf(parameter);

        try
        {
            return value.Deserialize(parameter.ParameterType, BindingOptions);
        }
        catch (JsonException ex)
        {
            // The serializer's path starts at the parameter's own value, so it can't name the parameter.
            throw new ArgumentException($"Argument '{name}' can't be read. {ex.Message}", ex);
        }
    }

    /// <summary>
    /// What a parameter gets when nothing is given for it: its default value, or null when it declares none.
    /// </summary>
    public static object? DefaultOf(ParameterInfo parameter)
    {
        if (!parameter.HasDefaultValue || parameter.DefaultValue is not object value)
            return null;

        // Reflection gives a nullable enum's default as its number, which such a parameter doesn't take.
        return Nullable.GetUnderlyingType(parameter.ParameterType) is { IsEnum: true } enumType
            ? Enum.ToObject(enumType, value)
            : value;
    }

    /// <summary>The name a parameter's argument is sent under.</summary>
    public static string ArgumentName(ParameterInfo parameter)
        => JsonNamingPolicy.CamelCase.ConvertName(
            parameter.Name ?? throw new ArgumentException("Delegate parameters must have names."));

    /// <summary>
    /// Checks the arguments and returns them ready to bind: an explicit null that a default stands in for is left out, everything else
    /// is as it was sent.
    /// </summary>
    private JsonElement PrepareForBinding(JsonElement args)
    {
        List<string> problems = new List<string>();
        ArrayBufferWriter<byte> buffer = new ArrayBufferWriter<byte>();
        using (Utf8JsonWriter writer = new Utf8JsonWriter(buffer))
            CopyChecked(args, Root, "", writer, problems);

        if (problems.Count > 0)
            throw new ArgumentException(string.Join(" ", problems));

        return JsonSerializer.Deserialize<JsonElement>(buffer.WrittenSpan);
    }

    private static void CopyChecked(JsonElement element, ArgumentValue value, string path, Utf8JsonWriter writer, List<string> problems)
    {
        if (element.ValueKind == JsonValueKind.Null && !value.AcceptsNull)
            problems.Add(path.Length == 0 ? "The arguments must not be null." : $"Argument '{path}' must not be null.");

        switch (value.Shape)
        {
            case TypeShape.ArrayOf array when element.ValueKind == JsonValueKind.Array:
                writer.WriteStartArray();
                int index = 0;
                foreach (JsonElement item in element.EnumerateArray())
                    CopyChecked(item, array.Items, $"{path}[{index++}]", writer, problems);
                writer.WriteEndArray();
                break;

            case TypeShape.MapOf map when element.ValueKind == JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (JsonProperty entry in element.EnumerateObject())
                {
                    writer.WritePropertyName(entry.Name);
                    CopyChecked(entry.Value, map.Values, PathTo(path, entry.Name), writer, problems);
                }
                writer.WriteEndObject();
                break;

            case TypeShape.ObjectOf shape when element.ValueKind == JsonValueKind.Object:
                CopyCheckedObject(element, shape.Object, path, writer, problems);
                break;

            // Copied as raw text: what a converter reads is its own to judge, and a value of the wrong kind is the
            // serializer's to refuse, with its own message.
            default:
                writer.WriteRawValue(element.GetRawText(), skipInputValidation: true);
                break;
        }
    }

    private static void CopyCheckedObject(JsonElement element, ArgumentObject target, string path, Utf8JsonWriter writer, List<string> problems)
    {
        HashSet<ArgumentMember> sent = new HashSet<ArgumentMember>(ReferenceEqualityComparer.Instance);

        writer.WriteStartObject();
        foreach (JsonProperty property in element.EnumerateObject())
        {
            ArgumentMember? member = target.Members.FirstOrDefault(m => string.Equals(m.JsonName, property.Name, StringComparison.OrdinalIgnoreCase));
            if (member == null)
            {
                writer.WritePropertyName(property.Name);
                writer.WriteRawValue(property.Value.GetRawText(), skipInputValidation: true);
                continue;
            }

            sent.Add(member);
            if (property.Value.ValueKind == JsonValueKind.Null && !member.Value.AcceptsNull && !member.IsRequired)
                continue;

            writer.WritePropertyName(property.Name);
            CopyChecked(property.Value, member.Value, PathTo(path, member.JsonName), writer, problems);
        }
        writer.WriteEndObject();

        problems.AddRange(target.Members
            .Where(m => m.IsRequired && !sent.Contains(m))
            .Select(m => $"Missing required argument '{PathTo(path, m.JsonName)}'."));
    }

    private static string PathTo(string path, string name) => path.Length == 0 ? name : $"{path}.{name}";

    /// <summary>Whether the type itself declares the converter it is read with.</summary>
    public static bool HasOwnConverter(Type type) => type.IsDefined(typeof(JsonConverterAttribute), inherit: false);

    /// <summary>
    /// Reads an enum from its names, as schemas list them, and from its numbers. An enum that declares a converter
    /// keeps it: converters in the options would otherwise win over it.
    /// </summary>
    /// <remarks>
    /// Schemas list only the names. Numbers are accepted beside them because they are what enums in an args object used
    /// to bind from, so callers may send them.
    /// </remarks>
    private sealed class EnumByNameConverterFactory : JsonConverterFactory
    {
        private readonly JsonStringEnumConverter _byName = new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: true);

        public override bool CanConvert(Type typeToConvert)
            => typeToConvert.IsEnum && !HasOwnConverter(typeToConvert);

        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
            => _byName.CreateConverter(typeToConvert, options);
    }
}
