using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EasyReasy.Claude.AgentSdk.Mcp;

/// <summary>
/// Builds an in-process ("sdk") MCP server configuration with strongly-typed tool registration.
/// </summary>
public sealed class McpSdkServerBuilder
{
    private readonly string _serverName;
    private readonly Dictionary<string, ToolRegistration> _tools = new(StringComparer.Ordinal);

    internal McpSdkServerBuilder(string serverName)
    {
        if (string.IsNullOrWhiteSpace(serverName))
            throw new ArgumentException("Server name must be non-empty.", nameof(serverName));
        _serverName = serverName;
    }

    /// <summary>
    /// Register a tool by delegate; input schema and argument binding are inferred from the delegate signature.
    /// </summary>
    /// <remarks>
    /// Supported signatures include:
    /// <list type="bullet">
    /// <item><description><c>(T1 a, T2 b, CancellationToken ct) => TResult</c></description></item>
    /// <item><description><c>(T1 a, T2 b) => Task&lt;TResult&gt;</c></description></item>
    /// <item><description><c>(TArgs args) => TResult</c> (a single class, record, dictionary or <c>object</c> binds from the whole JSON args object)</description></item>
    /// </list>
    /// <para>
    /// Every call is checked before the handler runs: an argument that is missing though it is required, or null though it
    /// can't be, is answered with an error naming it. An argument is required unless it is nullable or has a default.
    /// </para>
    /// <para>
    /// To read the defaults that property initializers set, each class or record among the arguments, nested ones
    /// included, may be created once here. <c>[Description]</c> on a parameter, a member or a type reaches the schema.
    /// </para>
    /// </remarks>
    public McpSdkServerBuilder Tool(string name, Delegate handler, string? description = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Tool name must be non-empty.", nameof(name));

        if (_tools.ContainsKey(name))
            throw new ArgumentException($"Tool '{name}' is already registered.", nameof(name));

        _tools[name] = ToolRegistration.Create(name, description, handler);
        return this;
    }

    internal McpSdkServerConfig Build()
    {
        McpServerHandlers handlers = new McpServerHandlers
        {
            ListTools = ct => Task.FromResult<IReadOnlyList<McpToolDefinition>>(
                _tools.Values
                    .Select(t => t.Definition)
                    .ToList()
            ),
            CallTool = async (toolName, args, ct) =>
            {
                if (!_tools.TryGetValue(toolName, out ToolRegistration? tool))
                    return McpToolResults.Text($"Unknown tool: '{toolName}'", isError: true);

                try
                {
                    return await tool.InvokeAsync(args, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    return McpToolResults.Text(ex.Message, isError: true);
                }
            }
        };

        return new McpSdkServerConfig
        {
            Name = _serverName,
            Handlers = handlers
        };
    }

    private sealed class ToolRegistration
    {
        /// <summary>
        /// How a tool's result is written. Arguments are read with <see cref="McpArgumentContract.BindingOptions"/>.
        /// </summary>
        private static readonly JsonSerializerOptions ResultJsonOptions = new()
        {
            // No enum converter: an enum inside a returned object has always been written as its number, and naming it
            // would change the results of existing tools.
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
        };

        private readonly Delegate _handler;
        private readonly McpArgumentContract _arguments;
        private readonly bool _takesCancellationToken;

        public McpToolDefinition Definition { get; }

        private ToolRegistration(string name, string? description, JsonElement inputSchema, Delegate handler, McpArgumentContract arguments, bool takesCancellationToken)
        {
            _handler = handler;
            _arguments = arguments;
            _takesCancellationToken = takesCancellationToken;
            Definition = new McpToolDefinition
            {
                Name = name,
                Description = description,
                InputSchema = inputSchema
            };
        }

        public static ToolRegistration Create(string name, string? description, Delegate handler)
        {
            ParameterInfo[] parameters = handler.Method.GetParameters();
            bool takesCancellationToken = parameters.Length > 0 && parameters[^1].ParameterType == typeof(CancellationToken);

            McpArgumentContract arguments = McpArgumentContract.Create(takesCancellationToken ? parameters[..^1] : parameters);
            JsonElement schema = JsonSerializer.SerializeToElement(new McpSchemaGenerator().Generate(arguments));
            return new ToolRegistration(name, description, schema, handler, arguments, takesCancellationToken);
        }

        public async Task<McpToolResult> InvokeAsync(JsonElement args, CancellationToken ct)
        {
            object?[] invokeArgs = _arguments.Bind(args);
            if (_takesCancellationToken)
                invokeArgs = [.. invokeArgs, ct];

            object? result = _handler.DynamicInvoke(invokeArgs);
            object? value = await AwaitIfNeededAsync(result).ConfigureAwait(false);
            return ConvertToToolResult(value);
        }

        private static McpToolResult ConvertToToolResult(object? value)
        {
            switch (value)
            {
                case McpToolResult toolResult:
                    return toolResult;
                case McpContent content:
                    return new McpToolResult { Content = [content] };
                case IEnumerable<McpContent> contents:
                    return new McpToolResult { Content = contents.ToList() };
                case null:
                    return McpToolResults.Text("");
                case string s:
                    return McpToolResults.Text(s);
                case JsonElement je:
                    return McpToolResults.Text(je.GetRawText());
                default:
                    if (IsSimpleScalar(value.GetType()))
                        return McpToolResults.Text(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "");
                    return McpToolResults.Text(JsonSerializer.Serialize(value, ResultJsonOptions));
            }
        }

        private static bool IsSimpleScalar(Type type)
        {
            if (type.IsEnum) return true;
            return Type.GetTypeCode(type) switch
            {
                TypeCode.Boolean => true,
                TypeCode.Byte => true,
                TypeCode.SByte => true,
                TypeCode.Int16 => true,
                TypeCode.UInt16 => true,
                TypeCode.Int32 => true,
                TypeCode.UInt32 => true,
                TypeCode.Int64 => true,
                TypeCode.UInt64 => true,
                TypeCode.Single => true,
                TypeCode.Double => true,
                TypeCode.Decimal => true,
                TypeCode.String => true,
                _ => false
            };
        }

        private static async Task<object?> AwaitIfNeededAsync(object? result)
        {
            if (result is null) return null;

            if (result is Task task)
            {
                await task.ConfigureAwait(false);
                Type taskType = task.GetType();
                if (taskType.IsGenericType)
                    return taskType.GetProperty("Result")?.GetValue(task);
                return null;
            }

            Type type = result.GetType();
            if (type.FullName is { } fullName && fullName.StartsWith("System.Threading.Tasks.ValueTask", StringComparison.Ordinal))
            {
                MethodInfo? asTask = type.GetMethod("AsTask", BindingFlags.Public | BindingFlags.Instance);
                if (asTask != null && asTask.Invoke(result, null) is Task vtTask)
                {
                    await vtTask.ConfigureAwait(false);
                    Type vtTaskType = vtTask.GetType();
                    if (vtTaskType.IsGenericType)
                        return vtTaskType.GetProperty("Result")?.GetValue(vtTask);
                    return null;
                }
            }

            return result;
        }
    }
}
