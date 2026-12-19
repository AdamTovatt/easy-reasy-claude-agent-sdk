using System.Text.Json;

namespace EasyReasy.Claude.AgentSdk.Mcp;

/// <summary>
/// Routes MCP JSON-RPC messages to an <see cref="McpSdkServerConfig"/>'s handlers. The SDK serves its in-process
/// servers to the Claude CLI through it, and a host can serve the same server over its own transport.
/// </summary>
/// <remarks>
/// <para>
/// A malformed message is answered with -32600, a method the server lacks with -32601, unusable params with
/// -32602, and a handler that throws with -32603 carrying the exception's message. Notifications are never
/// answered and never reach a handler.
/// </para>
/// <para>
/// A batch is always accepted. MCP 2025-03-26 allows batches and 2025-06-18 removed them, but the router keeps
/// no state between messages, so it cannot know which version a client negotiated; answering a batch is harmless
/// to a 2025-06-18 client, which never sends one. An empty batch is answered with one -32600 error, and each
/// invalid element of a batch with its own.
/// </para>
/// <para>
/// The router takes no lock: concurrent calls run concurrently, and a batch's messages are routed concurrently.
/// A host whose handlers need one call at a time makes its calls to the router one at a time, as the SDK does
/// when it serves the Claude CLI. When the caller's token is cancelled, the
/// <see cref="OperationCanceledException"/> propagates.
/// </para>
/// </remarks>
public sealed class McpMessageRouter : IMcpMessageRouter
{
    // The protocol versions initialize agrees to, oldest first; the last is offered to a client asking for any other.
    private static readonly string[] SupportedProtocolVersions = ["2024-11-05", "2025-03-26", "2025-06-18"];

    private readonly McpServerHandlers _handlers;
    private readonly string _serverName;

    /// <summary>
    /// Create a router for <paramref name="config"/>'s handlers, named by its <see cref="McpSdkServerConfig.Name"/>.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="config"/> or its handlers are null.</exception>
    public McpMessageRouter(McpSdkServerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _handlers = config.Handlers ?? throw new ArgumentNullException(nameof(config), "The config's Handlers are null.");
        _serverName = config.Name;
    }

    /// <inheritdoc />
    public async Task<JsonElement?> RouteAsync(JsonElement message, CancellationToken cancellationToken)
    {
        if (message.ValueKind != JsonValueKind.Array)
            return await RouteOneAsync(message, cancellationToken);

        if (message.GetArrayLength() == 0)
            return JsonRpc.Error(null, JsonRpc.InvalidRequest, "Invalid Request: empty batch");

        // A batch's elements are each routed as one message, so a nested array is an invalid request.
        JsonElement?[] replies = await Task.WhenAll(
            message.EnumerateArray().Select(element => RouteOneAsync(element, cancellationToken)));

        List<JsonElement> owed = replies.OfType<JsonElement>().ToList();
        return owed.Count == 0 ? null : JsonSerializer.SerializeToElement(owed);
    }

    private async Task<JsonElement?> RouteOneAsync(JsonElement message, CancellationToken cancellationToken)
    {
        if (!TryReadRequest(message, out Request request, out JsonElement? errorId))
            return JsonRpc.Error(errorId, JsonRpc.InvalidRequest, "Invalid Request");

        if (request.Id is not JsonElement id)
            return null;

        try
        {
            object result = await DispatchAsync(request.Method, request.Params, cancellationToken);
            return JsonRpc.Result(id, result);
        }
        catch (JsonRpcErrorException ex)
        {
            return JsonRpc.Error(id, ex.Code, ex.Message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return JsonRpc.Error(id, JsonRpc.InternalError, ex.Message);
        }
    }

    private async Task<object> DispatchAsync(string method, JsonElement? parameters, CancellationToken ct)
    {
        switch (method)
        {
            case "initialize":
                return Initialize(parameters);

            case "ping":
                return new Dictionary<string, object>();

            case "tools/list":
                return new { tools = _handlers.ListTools == null ? [] : await _handlers.ListTools(ct) };

            case "tools/call" when _handlers.CallTool != null:
            {
                JsonElement callParams = ObjectParams(parameters);
                JsonElement arguments = OptionalArgument(callParams, "arguments") is JsonElement given
                    ? given
                    : JsonSerializer.SerializeToElement(new Dictionary<string, object>());
                return await _handlers.CallTool(RequiredString(callParams, "name"), arguments, ct);
            }

            case "prompts/list":
                return new { prompts = _handlers.ListPrompts == null ? [] : await _handlers.ListPrompts(ct) };

            case "prompts/get" when _handlers.GetPrompt != null:
            {
                JsonElement getParams = ObjectParams(parameters);
                Dictionary<string, string>? arguments = OptionalArgument(getParams, "arguments") is JsonElement given
                    ? StringArguments(given)
                    : null;
                return await _handlers.GetPrompt(RequiredString(getParams, "name"), arguments, ct);
            }

            case "resources/list":
                return new { resources = _handlers.ListResources == null ? [] : await _handlers.ListResources(ct) };

            case "resources/read" when _handlers.ReadResource != null:
                return await _handlers.ReadResource(RequiredString(ObjectParams(parameters), "uri"), ct);

            default:
                throw new JsonRpcErrorException(JsonRpc.MethodNotFound, $"Method not found: {method}");
        }
    }

    private object Initialize(JsonElement? parameters)
    {
        string? requested = parameters is { ValueKind: JsonValueKind.Object } p
            && p.TryGetProperty("protocolVersion", out JsonElement version)
            && version.ValueKind == JsonValueKind.String
                ? version.GetString()
                : null;

        // A kind is advertised when its list handler is set, the method a client starts that kind with.
        Dictionary<string, object> capabilities = new Dictionary<string, object>();
        if (_handlers.ListTools != null)
            capabilities["tools"] = new { };
        if (_handlers.ListPrompts != null)
            capabilities["prompts"] = new { };
        if (_handlers.ListResources != null)
            capabilities["resources"] = new { };

        return new
        {
            protocolVersion = requested != null && SupportedProtocolVersions.Contains(requested)
                ? requested
                : SupportedProtocolVersions[^1],
            capabilities,
            serverInfo = new { name = _serverName, version = "1.0.0" }
        };
    }

    /// <summary>
    /// Reads a JSON-RPC request object. On failure, <paramref name="errorId"/> is the id to answer with: the
    /// message's own when it was a valid one, otherwise null.
    /// </summary>
    private static bool TryReadRequest(JsonElement message, out Request request, out JsonElement? errorId)
    {
        request = default;
        errorId = null;

        if (message.ValueKind != JsonValueKind.Object)
            return false;

        JsonElement? id = null;
        if (message.TryGetProperty("id", out JsonElement idElement))
        {
            if (!JsonRpc.IsValidId(idElement))
                return false;
            id = idElement.Clone();
            errorId = id;
        }

        if (!message.TryGetProperty("jsonrpc", out JsonElement version)
            || version.ValueKind != JsonValueKind.String
            || version.GetString() != "2.0")
            return false;

        if (!message.TryGetProperty("method", out JsonElement method) || method.ValueKind != JsonValueKind.String)
            return false;

        JsonElement? parameters = null;
        if (message.TryGetProperty("params", out JsonElement paramsElement))
        {
            if (paramsElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                return false;
            parameters = paramsElement;
        }

        request = new Request(id, method.GetString()!, parameters);
        return true;
    }

    private static JsonElement ObjectParams(JsonElement? parameters)
    {
        if (parameters is not { ValueKind: JsonValueKind.Object } given)
            throw new JsonRpcErrorException(JsonRpc.InvalidParams, "Invalid params: params must be an object");
        return given;
    }

    private static string RequiredString(JsonElement parameters, string name)
    {
        if (!parameters.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.String)
            throw new JsonRpcErrorException(JsonRpc.InvalidParams, $"Invalid params: '{name}' must be a string");
        return value.GetString()!;
    }

    /// <summary>The object-valued <paramref name="name"/>, or null when it is absent or null.</summary>
    private static JsonElement? OptionalArgument(JsonElement parameters, string name)
    {
        if (!parameters.TryGetProperty(name, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.Object)
            throw new JsonRpcErrorException(JsonRpc.InvalidParams, $"Invalid params: '{name}' must be an object");
        return value;
    }

    private static Dictionary<string, string> StringArguments(JsonElement arguments)
    {
        Dictionary<string, string> values = new Dictionary<string, string>();
        foreach (JsonProperty property in arguments.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String)
                throw new JsonRpcErrorException(JsonRpc.InvalidParams, $"Invalid params: argument '{property.Name}' must be a string");
            values[property.Name] = property.Value.GetString()!;
        }
        return values;
    }

    /// <summary>A valid request; <see cref="Id"/> is null for a notification.</summary>
    private readonly record struct Request(JsonElement? Id, string Method, JsonElement? Params);

    /// <summary>A JSON-RPC error a request is answered with, thrown from where it is found.</summary>
    private sealed class JsonRpcErrorException : Exception
    {
        public JsonRpcErrorException(int code, string message)
            : base(message)
        {
            Code = code;
        }

        public int Code { get; }
    }
}
