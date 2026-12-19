using EasyReasy.Claude.AgentSdk.Mcp;
using System.Text.Json;

namespace EasyReasy.Claude.AgentSdk.Internal;

/// <summary>
/// Routes one message at a time to a server the Claude CLI calls.
/// </summary>
/// <remarks>
/// Taking one message at a time is the CLI host's choice, not the router's: the SDK hands an in-process server's
/// handlers one CLI message at a time, so handlers need not be safe to call in parallel even when the CLI makes
/// parallel tool calls. <see cref="McpMessageRouter"/> itself takes no lock, for hosts that want concurrency.
/// Each server has its own gate, so calls to different servers run concurrently.
/// </remarks>
internal sealed class SerialMcpMessageRouter : IMcpMessageRouter
{
    private readonly IMcpMessageRouter _inner;
    private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

    public SerialMcpMessageRouter(IMcpMessageRouter inner)
    {
        _inner = inner;
    }

    public async Task<JsonElement?> RouteAsync(JsonElement message, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await _inner.RouteAsync(message, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }
}
