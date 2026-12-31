using EasyReasy.Claude.AgentSdk.Internal;
using EasyReasy.Claude.AgentSdk.Mcp;
using System.Text.Json;
using Xunit;

namespace EasyReasy.Claude.AgentSdk.Tests;

/// <summary>
/// Tests for the CLI calling off what it asked for, as it does when a turn is interrupted: an in-process tool call by
/// MCP's <c>notifications/cancelled</c>, a hook or permission callback by <c>control_cancel_request</c>.
/// </summary>
public class ControlRequestCancellationTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task CancelledToolCall_CancelsTheToolsToken_AndIsAnswered()
    {
        HangingTools tools = new HangingTools();
        await using CliTransport transport = new CliTransport();
        await using QueryHandler handler = await transport.StartAsync(("calc", tools.Handlers));
        transport.SendToolCall("call", "calc", 1, "hang");
        CancellationToken token = await tools.HangStarted();
        Assert.False(token.IsCancellationRequested);

        SendCancelled(transport, "cancel", "calc", 1);

        await CancelledAsync(token);
        JsonElement acknowledgement = await transport.McpResponseAsync("cancel").WaitAsync(Timeout);
        Assert.Empty(acknowledgement.GetProperty("result").EnumerateObject());
        JsonElement reply = await transport.McpResponseAsync("call").WaitAsync(Timeout);
        Assert.Equal(1, reply.GetProperty("id").GetInt32());
        Assert.Equal(-32603, reply.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task CancelledToolCall_ThatNeverStops_DoesNotHoldUpTheNextCall()
    {
        HangingTools tools = new HangingTools();
        await using CliTransport transport = new CliTransport();
        await using QueryHandler handler = await transport.StartAsync(("calc", tools.Handlers));
        transport.SendToolCall("call", "calc", 1, "hang");
        await tools.HangStarted();

        SendCancelled(transport, "cancel", "calc", 1);
        transport.SendToolCall("next", "calc", 2, "quick");

        JsonElement reply = await transport.McpResponseAsync("next").WaitAsync(Timeout);
        Assert.Equal("quick", reply.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task ToolCallCancelledWhileQueued_NeverRuns()
    {
        HangingTools tools = new HangingTools();
        await using CliTransport transport = new CliTransport();
        await using QueryHandler handler = await transport.StartAsync(("calc", tools.Handlers));
        transport.SendToolCall("call", "calc", 1, "hang");
        await tools.HangStarted();
        transport.SendToolCall("queued", "calc", 2, "queued");

        SendCancelled(transport, "cancel-queued", "calc", 2);
        await transport.McpResponseAsync("queued").WaitAsync(Timeout);
        SendCancelled(transport, "cancel", "calc", 1);
        transport.SendToolCall("next", "calc", 3, "quick");
        await transport.McpResponseAsync("next").WaitAsync(Timeout);

        Assert.Equal(["hang", "quick"], tools.Names);
    }

    [Theory]
    [InlineData("b", 1)]
    [InlineData("a", 2)]
    [InlineData("a", "1")]
    public async Task Cancellation_OfAnotherCall_LeavesThisOneRunning(string serverName, object id)
    {
        HangingTools tools = new HangingTools();
        await using CliTransport transport = new CliTransport();
        await using QueryHandler handler = await transport.StartAsync(("a", tools.Handlers), ("b", new HangingTools().Handlers));
        transport.SendToolCall("call", "a", 1, "hang");
        CancellationToken token = await tools.HangStarted();

        SendCancelled(transport, "cancel", serverName, id);

        // The token is cancelled before the cancellation is acknowledged, so by now it would show.
        await transport.McpResponseAsync("cancel").WaitAsync(Timeout);
        Assert.False(token.IsCancellationRequested);
        Assert.False(transport.HasAnswered("call"));
    }

    [Theory]
    [InlineData("hook")]
    [InlineData("permission")]
    public async Task CancelledCallback_HasItsTokenCancelled_AndIsNotAnswered(string kind)
    {
        TaskCompletionSource<CancellationToken> started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task WaitForCancellationAsync(CancellationToken token)
        {
            started.TrySetResult(token);
            try { await Task.Delay(System.Threading.Timeout.Infinite, token); }
            finally { stopped.TrySetResult(); }
        }
        ClaudeAgentOptions options = Claude.Options()
            .Hooks(hooks => hooks.PreToolUse("Bash", async (_, _, _, token) =>
            {
                await WaitForCancellationAsync(token);
                return new HookOutput();
            }))
            .CanUseTool(async (_, _, _, token) =>
            {
                await WaitForCancellationAsync(token);
                return new PermissionResultAllow();
            })
            .Build();
        await using CliTransport transport = new CliTransport();
        await using QueryHandler handler = new QueryHandler(transport, options);
        await handler.StartAsync();
        // Sends the hooks' callback ids; nothing answers it here, and nothing needs to.
        _ = handler.InitializeAsync();
        transport.SendControlRequest("callback", kind == "hook"
            ? new { subtype = "hook_callback", callback_id = "hook_0" }
            : new { subtype = "can_use_tool", tool_name = "Bash", input = new { } });
        CancellationToken token = await started.Task.WaitAsync(Timeout);

        transport.Send(new { type = "control_cancel_request", request_id = "another" });
        transport.Send(new { type = "control_cancel_request", request_id = 1 });
        await AnswersPingAsync(transport, "ping-1");
        Assert.False(token.IsCancellationRequested);

        transport.Send(new { type = "control_cancel_request", request_id = "callback" });
        await stopped.Task.WaitAsync(Timeout);
        await AnswersPingAsync(transport, "ping-2");
        // The callback's continuation has nothing left to wait for; give an answer it should not send time to show.
        await Task.Delay(100);
        Assert.False(transport.HasAnswered("callback"));
    }

    [Fact]
    public async Task CancellationCallbackThatBlocks_DoesNotStopTheReadLoop()
    {
        using ManualResetEventSlim release = new ManualResetEventSlim();
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ClaudeAgentOptions options = Claude.Options()
            .CanUseTool(async (_, _, _, token) =>
            {
                token.Register(() => release.Wait(Timeout * 2));
                started.TrySetResult();
                await Task.Delay(System.Threading.Timeout.Infinite, token);
                return new PermissionResultAllow();
            })
            .Build();
        await using CliTransport transport = new CliTransport();
        await using QueryHandler handler = new QueryHandler(transport, options);
        await handler.StartAsync();
        transport.SendControlRequest("callback", new { subtype = "can_use_tool", tool_name = "Bash", input = new { } });
        await started.Task.WaitAsync(Timeout);

        transport.Send(new { type = "control_cancel_request", request_id = "callback" });

        await AnswersPingAsync(transport, "ping");
        release.Set();
    }

    private static void SendCancelled(CliTransport transport, string requestId, string serverName, object id) =>
        transport.SendMcpMessage(requestId, serverName, new
        {
            jsonrpc = "2.0",
            method = "notifications/cancelled",
            @params = new { requestId = id, reason = "AbortError: remote-cancel" }
        });

    /// <summary>Waits until the SDK answers a message it reads after everything sent so far.</summary>
    private static Task AnswersPingAsync(CliTransport transport, string requestId)
    {
        transport.SendMcpMessage(requestId, "no-such-server", new { jsonrpc = "2.0", id = 1, method = "ping" });
        return transport.McpResponseAsync(requestId).WaitAsync(Timeout);
    }

    private static async Task CancelledAsync(CancellationToken token)
    {
        TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration registration = token.Register(() => cancelled.TrySetResult());
        await cancelled.Task.WaitAsync(Timeout);
    }

    /// <summary>
    /// Tools that record the calls that reach them: "hang" never finishes, not even when its token is cancelled, and any
    /// other answers its own name at once.
    /// </summary>
    private sealed class HangingTools
    {
        private readonly TaskCompletionSource<CancellationToken> _hangStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<string> _names = new();

        public McpServerHandlers Handlers => new McpServerHandlers
        {
            CallTool = async (name, _, token) =>
            {
                lock (_names) _names.Add(name);
                if (name == "hang")
                {
                    _hangStarted.TrySetResult(token);
                    await new TaskCompletionSource().Task;
                }
                return McpToolResults.Text(name);
            }
        };

        public IReadOnlyList<string> Names
        {
            get { lock (_names) return _names.ToList(); }
        }

        public Task<CancellationToken> HangStarted() => _hangStarted.Task.WaitAsync(Timeout);
    }
}
