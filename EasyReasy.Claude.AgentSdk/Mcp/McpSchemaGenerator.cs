using System.Text.Json;
using System.Text.Json.Nodes;

namespace EasyReasy.Claude.AgentSdk.Mcp;

/// <summary>
/// Writes a tool's input schema from its <see cref="McpArgumentContract"/>. Create one per tool: the
/// <c>$defs</c> it collects belong to the one input schema it generates.
/// </summary>
/// <remarks>
/// An object type that lies on a cycle in the type graph (it embeds itself, directly, through other
/// types, or through collections) can't be inlined, so it is written once under the root's
/// <c>$defs</c> and every place it appears becomes a <c>$ref</c> to it. Every other type is inlined.
/// </remarks>
internal sealed class McpSchemaGenerator
{
    private const string DefinitionsKeyword = "$defs";

    private readonly Dictionary<ArgumentObject, bool> _onCycle = new Dictionary<ArgumentObject, bool>();
    private readonly Dictionary<Type, string> _definitionKeys = new Dictionary<Type, string>();
    private readonly Dictionary<string, Dictionary<string, object?>?> _definitions = new(StringComparer.Ordinal);

    public Dictionary<string, object?> Generate(McpArgumentContract contract)
    {
        // A reference can't stand in for the root of a tool input schema, so a cyclic object args type is
        // inlined there as well as defined for the references inside it. The copy keeps $defs from being
        // added to its own definition.
        Dictionary<string, object?> root = contract.Root.Shape is TypeShape.ObjectOf { Object: { Type: Type type } args } && IsOnCycle(args)
            ? new Dictionary<string, object?>(_definitions[Define(args, type)]!)
            : GenerateFor(contract.Root);

        if (_definitions.Count > 0)
            root[DefinitionsKeyword] = _definitions;

        return root;
    }

    private Dictionary<string, object?> GenerateFor(ArgumentValue value) => value.Shape switch
    {
        TypeShape.Scalar scalar => ScalarSchema(scalar.Type),
        TypeShape.ArrayOf array => new Dictionary<string, object?>
        {
            ["type"] = "array",
            ["items"] = GenerateFor(array.Items)
        },
        TypeShape.MapOf map => new Dictionary<string, object?>
        {
            ["type"] = "object",
            ["additionalProperties"] = GenerateFor(map.Values)
        },
        TypeShape.ObjectOf { Object: { Type: Type type } target } when IsOnCycle(target)
            => new Dictionary<string, object?> { ["$ref"] = $"#/{DefinitionsKeyword}/{Define(target, type)}" },
        TypeShape.ObjectOf shape => GenerateObjectSchema(shape.Object),
        TypeShape other => throw UnhandledShape(other)
    };

    private static Dictionary<string, object?> ScalarSchema(Type type)
    {
        if (type.IsEnum)
            return new Dictionary<string, object?> { ["type"] = "string", ["enum"] = EnumNames(type) };

        switch (Type.GetTypeCode(type))
        {
            case TypeCode.String or TypeCode.Char:
                return OfType("string");
            case TypeCode.Boolean:
                return OfType("boolean");
            case TypeCode.DateTime:
                return OfType("string", "date-time");
            case TypeCode.Byte or TypeCode.SByte or TypeCode.Int16 or TypeCode.UInt16
                or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64:
                return OfType("integer");
            case TypeCode.Single or TypeCode.Double or TypeCode.Decimal:
                return OfType("number");
        }

        if (type == typeof(Guid)) return OfType("string", "uuid");
        if (type == typeof(Uri)) return OfType("string", "uri");
        if (type == typeof(DateTimeOffset)) return OfType("string", "date-time");
        if (type == typeof(DateOnly)) return OfType("string", "date");
        if (type == typeof(TimeOnly) || type == typeof(TimeSpan) || type == typeof(Version)) return OfType("string");
        if (type == typeof(byte[])) return new Dictionary<string, object?> { ["type"] = "string", ["contentEncoding"] = "base64" };
        if (type == typeof(JsonObject)) return OfType("object");
        if (type == typeof(JsonArray)) return OfType("array");

        return new Dictionary<string, object?>();
    }

    private static Dictionary<string, object?> OfType(string type, string? format = null)
    {
        Dictionary<string, object?> schema = new Dictionary<string, object?> { ["type"] = type };
        if (format != null)
            schema["format"] = format;

        return schema;
    }

    /// <summary>
    /// The names an enum binds from. One with a converter of its own is asked how it writes each value, unless it
    /// can't write or writes something else than names.
    /// </summary>
    private static string[] EnumNames(Type type)
    {
        if (!McpArgumentContract.HasOwnConverter(type))
            return Enum.GetNames(type);

        try
        {
            JsonElement[] written = Enum.GetValues(type).Cast<object>()
                .Select(v => JsonSerializer.SerializeToElement(v, type, McpArgumentContract.BindingOptions))
                .ToArray();
            return written.All(w => w.ValueKind == JsonValueKind.String)
                ? written.Select(w => w.GetString()!).Distinct().ToArray()
                : Enum.GetNames(type);
        }
        catch (Exception ex) when (ex is NotSupportedException or NotImplementedException)
        {
            return Enum.GetNames(type);
        }
    }

    /// <summary>
    /// Writes <paramref name="target"/>'s schema under <c>$defs</c> the first time it is asked for, and returns its key.
    /// </summary>
    private string Define(ArgumentObject target, Type type)
    {
        if (_definitionKeys.TryGetValue(type, out string? key))
            return key;

        string baseKey = DefinitionKeyName(type);
        key = baseKey;
        for (int suffix = 2; _definitions.ContainsKey(key); suffix++)
            key = $"{baseKey}{suffix}";

        _definitionKeys[type] = key;

        // Reserve the slot before generating so a type is listed ahead of the cyclic types it reaches,
        // and so its own references inside the body find its key instead of defining it again.
        _definitions[key] = null;
        _definitions[key] = GenerateObjectSchema(target);
        return key;
    }

    /// <summary>
    /// A type's simple name, with a generic type's arguments written out (<c>Node&lt;int&gt;</c> is <c>NodeOfInt32</c>).
    /// </summary>
    private static string DefinitionKeyName(Type type)
    {
        if (type.IsArray)
            return $"ArrayOf{DefinitionKeyName(type.GetElementType()!)}";

        if (!type.IsGenericType)
            return type.Name;

        int arityMarker = type.Name.IndexOf('`');
        string name = arityMarker < 0 ? type.Name : type.Name[..arityMarker];
        return $"{name}Of{string.Join("And", type.GetGenericArguments().Select(DefinitionKeyName))}";
    }

    private bool IsOnCycle(ArgumentObject target)
    {
        if (!_onCycle.TryGetValue(target, out bool onCycle))
        {
            onCycle = target.Members.Any(m => Embeds(m.Value, target, new HashSet<ArgumentObject>()));
            _onCycle[target] = onCycle;
        }

        return onCycle;
    }

    /// <summary>
    /// Whether <paramref name="target"/>'s schema is embedded anywhere in <paramref name="value"/>'s.
    /// </summary>
    private static bool Embeds(ArgumentValue value, ArgumentObject target, HashSet<ArgumentObject> visited) => value.Shape switch
    {
        TypeShape.Scalar => false,
        TypeShape.ArrayOf array => Embeds(array.Items, target, visited),
        TypeShape.MapOf map => Embeds(map.Values, target, visited),
        TypeShape.ObjectOf shape => shape.Object == target
            || (visited.Add(shape.Object) && shape.Object.Members.Any(m => Embeds(m.Value, target, visited))),
        TypeShape other => throw UnhandledShape(other)
    };

    // The compiler can't see that TypeShape's cases are closed, so each walk over them ends with this.
    private static InvalidOperationException UnhandledShape(TypeShape shape)
        => new InvalidOperationException($"Schema generation has no case for {shape.GetType().Name}.");

    private Dictionary<string, object?> GenerateObjectSchema(ArgumentObject target)
    {
        Dictionary<string, object?> properties = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (ArgumentMember member in target.Members)
        {
            Dictionary<string, object?> property = GenerateFor(member.Value);

            // What the member says about itself is closer to its use than what its type says.
            if (member.Description != null)
                property["description"] = member.Description;

            properties[member.JsonName] = property;
        }

        Dictionary<string, object?> schema = new Dictionary<string, object?>
        {
            ["type"] = "object",
            ["properties"] = properties
        };

        List<string> required = target.Members.Where(m => m.IsRequired).Select(m => m.JsonName).ToList();
        if (required.Count > 0)
            schema["required"] = required;

        if (target.Description != null)
            schema["description"] = target.Description;

        return schema;
    }
}
