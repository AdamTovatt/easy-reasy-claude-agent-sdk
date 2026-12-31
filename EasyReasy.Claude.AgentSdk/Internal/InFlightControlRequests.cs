using EasyReasy.Claude.AgentSdk.Mcp;
using System.Text.Json;

namespace EasyReasy.Claude.AgentSdk.Internal;

/// <summary>
/// The control requests from the CLI that are being handled, so the CLI can call one off.
/// </summary>
/// <remarks>
/// The CLI calls a request off in two ways: a <c>control_cancel_request</c> naming the control request, for hook and
/// permission callbacks, and an MCP <c>notifications/cancelled</c> naming the JSON-RPC request an <c>mcp_message</c>
/// carried, for in-process tool calls. JSON-RPC ids are only unique within a server, so those are found by both.
/// </remarks>
internal sealed class InFlightControlRequests
{
    private readonly object _lock = new();
    private readonly List<InFlightControlRequest> _requests = new();

    /// <summary>
    /// Record a request as being handled. The result's token is cancelled when the CLI calls the request off or when
    /// <paramref name="cancellationToken"/> is cancelled. Pass the result to <see cref="End"/> once it is handled.
    /// </summary>
    public InFlightControlRequest Begin(string requestId, JsonElement request, CancellationToken cancellationToken)
    {
        InFlightControlRequest inFlight = new InFlightControlRequest(requestId, McpCallOf(request), cancellationToken);
        lock (_lock)
            _requests.Add(inFlight);
        return inFlight;
    }

    public void End(InFlightControlRequest request)
    {
        lock (_lock)
            _requests.Remove(request);
        request.Dispose();
    }

    /// <summary>Call off the control request <paramref name="requestId"/>, if it is still being handled.</summary>
    public void CancelRequest(string requestId)
    {
        lock (_lock)
            _requests.Find(request => request.RequestId == requestId)?.Withdraw();
    }

    /// <summary>
    /// Call off the MCP request <paramref name="mcpRequestId"/> to <paramref name="serverName"/>, if it is still
    /// being handled.
    /// </summary>
    public void CancelMcpCall(string serverName, JsonElement mcpRequestId)
    {
        McpCallKey call = new McpCallKey(serverName, mcpRequestId.GetRawText());
        lock (_lock)
            _requests.Find(request => request.McpCall == call)?.Cancel();
    }

    /// <summary>What an MCP cancellation names <paramref name="request"/> by, or null when it carries no MCP request.</summary>
    private static McpCallKey? McpCallOf(JsonElement request)
    {
        if (!request.TryGetProperty("server_name", out JsonElement serverName)
            || serverName.ValueKind != JsonValueKind.String
            || !request.TryGetProperty("message", out JsonElement message)
            || JsonRpc.IdOf(message) is not { ValueKind: not JsonValueKind.Null } id)
            return null;

        return new McpCallKey(serverName.GetString()!, id.GetRawText());
    }
}
