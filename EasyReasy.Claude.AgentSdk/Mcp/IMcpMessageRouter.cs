using System.Text.Json;

namespace EasyReasy.Claude.AgentSdk.Mcp;

/// <summary>
/// Answers MCP JSON-RPC messages for one in-process server, whatever transport carries them.
/// </summary>
/// <remarks>
/// The router takes a message already parsed, so a body that is not JSON never reaches it: answering that with
/// a -32700 parse error is the transport's.
/// </remarks>
public interface IMcpMessageRouter
{
    /// <summary>
    /// Route one JSON-RPC message: a request, a notification or a batch of them.
    /// </summary>
    /// <param name="message">The parsed message.</param>
    /// <param name="cancellationToken">Passed to the server's handlers.</param>
    /// <returns>
    /// The reply owed to <paramref name="message"/>, or null when none is: a notification, or a batch holding
    /// only notifications. Over HTTP, null is answered with 202 Accepted.
    /// </returns>
    Task<JsonElement?> RouteAsync(JsonElement message, CancellationToken cancellationToken);
}
