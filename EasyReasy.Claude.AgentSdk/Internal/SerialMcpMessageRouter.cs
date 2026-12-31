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
/// <para>
/// A cancelled call gives up the gate at once, whether or not its handler has stopped. The CLI no longer waits for it,
/// and a handler that is slow to stop, or never does, would otherwise hold up every later call to the server. So a
/// cancelled handler may still be finishing while the next one runs.
/// </para>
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
            // The handler gets a token of its own, cancelled from here, so that its cancellation callbacks cannot
            // hold back the gate. Not disposed, since an abandoned handler may still be using the token.
            CancellationTokenSource handlerCancellation = new CancellationTokenSource();
            Task<JsonElement?> call = _inner.RouteAsync(message, handlerCancellation.Token);
            try
            {
                return await call.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _ = handlerCancellation.CancelAsync();
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
