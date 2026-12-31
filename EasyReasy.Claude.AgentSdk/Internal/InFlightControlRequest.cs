namespace EasyReasy.Claude.AgentSdk.Internal;

/// <summary>
/// A control request from the CLI that is being handled. See <see cref="InFlightControlRequests"/>.
/// </summary>
internal sealed class InFlightControlRequest : IDisposable
{
    private readonly CancellationTokenSource _cancellation;
    private volatile bool _isWithdrawn;

    public InFlightControlRequest(string requestId, McpCallKey? mcpCall, CancellationToken cancellationToken)
    {
        RequestId = requestId;
        McpCall = mcpCall;
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    }

    public string RequestId { get; }

    /// <summary>The MCP request it carries, or null when it carries none.</summary>
    public McpCallKey? McpCall { get; }

    public CancellationToken CancellationToken => _cancellation.Token;

    /// <summary>Whether the CLI took back the control request itself, and so expects no answer to it.</summary>
    public bool IsWithdrawn => _isWithdrawn;

    /// <summary>
    /// Cancel the token, leaving the control request still owed an answer.
    /// </summary>
    /// <remarks>
    /// The token's callbacks are the handlers' own code, so they run elsewhere: the caller is the read loop, which
    /// must go on reading whatever they do.
    /// </remarks>
    public void Cancel() => _ = _cancellation.CancelAsync();

    /// <summary>Cancel the token and take back the control request.</summary>
    public void Withdraw()
    {
        _isWithdrawn = true;
        Cancel();
    }

    public void Dispose() => _cancellation.Dispose();
}
