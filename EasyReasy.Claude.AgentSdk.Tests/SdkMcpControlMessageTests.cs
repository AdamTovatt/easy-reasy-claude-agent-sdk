using EasyReasy.Claude.AgentSdk.Internal;
using EasyReasy.Claude.AgentSdk.Mcp;
using EasyReasy.Claude.AgentSdk.Transport;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Xunit;

namespace EasyReasy.Claude.AgentSdk.Tests;

/// <summary>
/// Tests for how the CLI's <c>mcp_message</c> control requests reach an in-process server: every one is
/// answered, a notification's included, and each server takes the CLI's calls one at a time.
/// </summary>
public class SdkMcpControlMessageTests
{
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Notification_IsAnsweredWithTheEmptyAcknowledgement()
    {
        await using CliTransport transport = new CliTransport();
        await using QueryHandler handler = await StartAsync(transport, new McpServerHandlers());

        transport.SendMcpMessage("req-1", "calc", new { jsonrpc = "2.0", method = "notifications/initialized" });

        JsonElement mcpResponse = await transport.McpResponseAsync("req-1").WaitAsync(ReplyTimeout);
        Assert.Equal("2.0", mcpResponse.GetProperty("jsonrpc").GetString());
        Assert.Equal(JsonValueKind.Null, mcpResponse.GetProperty("id").ValueKind);
        Assert.Empty(mcpResponse.GetProperty("result").EnumerateObject());
    }

    [Fact]
    public async Task Request_IsAnsweredWithTheRoutersReply()
    {
        McpServerHandlers handlers = new McpServerHandlers
        {
            CallTool = (name, _, _) => Task.FromResult(McpToolResults.Text($"called {name}"))
        };
        await using CliTransport transport = new CliTransport();
        await using QueryHandler handler = await StartAsync(transport, handlers);

        transport.SendMcpMessage("req-1", "calc", new { jsonrpc = "2.0", id = 3, method = "tools/call", @params = new { name = "add" } });

        JsonElement mcpResponse = await transport.McpResponseAsync("req-1").WaitAsync(ReplyTimeout);
        Assert.Equal(3, mcpResponse.GetProperty("id").GetInt32());
        Assert.Equal("called add", mcpResponse.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Initialize_ReportsTheKeyTheCliAddressesTheServerBy()
    {
        await using CliTransport transport = new CliTransport();
        await using QueryHandler handler = new QueryHandler(transport, new ClaudeAgentOptions
        {
            McpServers = new Dictionary<string, object>
            {
                ["calc"] = new McpSdkServerConfig { Name = "calculator", Handlers = new McpServerHandlers() }
            }
        });
        await handler.StartAsync();

        transport.SendMcpMessage("req-1", "calc", new { jsonrpc = "2.0", id = 1, method = "initialize" });

        JsonElement mcpResponse = await transport.McpResponseAsync("req-1").WaitAsync(ReplyTimeout);
        Assert.Equal("calc", mcpResponse.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());
    }

    [Fact]
    public async Task RouterThrowsAsTheSdkShutsDown_IsAnsweredWithInternalError()
    {
        // Closing the handler cancels the read loop's token while the call is in its handler, which is the one way
        // the router throws.
        TaskCompletionSource started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        McpServerHandlers handlers = new McpServerHandlers
        {
            CallTool = async (_, _, ct) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return McpToolResults.Text("unreachable");
            }
        };
        await using CliTransport transport = new CliTransport();
        await using QueryHandler handler = await StartAsync(transport, handlers);

        transport.SendMcpMessage("req-1", "calc", new { jsonrpc = "2.0", id = 4, method = "tools/call", @params = new { name = "x" } });
        await started.Task.WaitAsync(ReplyTimeout);
        await handler.CloseAsync();

        JsonElement mcpResponse = await transport.McpResponseAsync("req-1").WaitAsync(ReplyTimeout);
        Assert.Equal(4, mcpResponse.GetProperty("id").GetInt32());
        Assert.Equal(-32603, mcpResponse.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task UnknownServer_IsMethodNotFound()
    {
        await using CliTransport transport = new CliTransport();
        await using QueryHandler handler = await StartAsync(transport, new McpServerHandlers());

        transport.SendMcpMessage("req-1", "other", new { jsonrpc = "2.0", id = 1, method = "ping" });

        JsonElement mcpResponse = await transport.McpResponseAsync("req-1").WaitAsync(ReplyTimeout);
        Assert.Equal(-32601, mcpResponse.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task ToolCallsToOneServer_RunOneAtATime()
    {
        // Proves the CLI path puts SerialMcpMessageRouter in front of the router; SerialMcpMessageRouterTests
        // proves the gate itself without a timing window. The first call gives the second a while to start. Run one
        // at a time, the second cannot start until the first has finished, so the first always sees it missing;
        // run concurrently, it starts at once.
        TaskCompletionSource firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool? secondStartedDuringFirst = null;
        McpServerHandlers handlers = new McpServerHandlers
        {
            CallTool = async (name, _, _) =>
            {
                if (name == "second")
                {
                    secondStarted.TrySetResult();
                }
                else
                {
                    firstStarted.TrySetResult();
                    Task finished = await Task.WhenAny(secondStarted.Task, Task.Delay(TimeSpan.FromMilliseconds(500)));
                    secondStartedDuringFirst = finished == secondStarted.Task;
                }
                return McpToolResults.Text(name);
            }
        };
        await using CliTransport transport = new CliTransport();
        await using QueryHandler handler = await StartAsync(transport, ("calc", handlers));

        transport.SendMcpMessage("req-1", "calc", new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "first" } });
        await firstStarted.Task.WaitAsync(ReplyTimeout);
        transport.SendMcpMessage("req-2", "calc", new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name = "second" } });

        await transport.McpResponseAsync("req-1").WaitAsync(ReplyTimeout);
        await transport.McpResponseAsync("req-2").WaitAsync(ReplyTimeout);
        Assert.False(secondStartedDuringFirst);
    }

    [Fact]
    public async Task ToolCallsToDifferentServers_RunConcurrently()
    {
        // The call to "a" can only finish once the call to "b" has started, so serialising across servers deadlocks.
        TaskCompletionSource secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        McpServerHandlers handlers = McpTestHandlers.WaitingTools(secondStarted);
        await using CliTransport transport = new CliTransport();
        await using QueryHandler handler = await StartAsync(transport, ("a", handlers), ("b", handlers));

        transport.SendMcpMessage("req-1", "a", new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "first" } });
        transport.SendMcpMessage("req-2", "b", new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name = "second" } });

        JsonElement first = await transport.McpResponseAsync("req-1").WaitAsync(ReplyTimeout);
        Assert.Equal("first", first.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
    }

    private static Task<QueryHandler> StartAsync(CliTransport transport, McpServerHandlers handlers) =>
        StartAsync(transport, ("calc", handlers));

    private static async Task<QueryHandler> StartAsync(CliTransport transport, params (string Name, McpServerHandlers Handlers)[] servers)
    {
        ClaudeAgentOptions options = new ClaudeAgentOptions
        {
            McpServers = servers.ToDictionary(
                server => server.Name,
                server => (object)new McpSdkServerConfig { Name = server.Name, Handlers = server.Handlers })
        };
        QueryHandler handler = new QueryHandler(transport, options);
        await handler.StartAsync();
        return handler;
    }

    /// <summary>
    /// A transport that plays the CLI's side of <c>mcp_message</c>: it sends control requests on its output and
    /// collects the control responses written back, by request id.
    /// </summary>
    private sealed class CliTransport : ITransport
    {
        private readonly Channel<JsonElement> _output = Channel.CreateUnbounded<JsonElement>();
        private readonly Dictionary<string, TaskCompletionSource<JsonElement>> _responses = new();

        public bool IsReady => true;

        public void SendMcpMessage(string requestId, string serverName, object message)
        {
            _output.Writer.TryWrite(JsonSerializer.SerializeToElement(new
            {
                type = "control_request",
                request_id = requestId,
                request = new { subtype = "mcp_message", server_name = serverName, message }
            }));
        }

        /// <summary>The <c>mcp_response</c> the SDK answered <paramref name="requestId"/> with.</summary>
        public async Task<JsonElement> McpResponseAsync(string requestId)
        {
            JsonElement response = await Response(requestId).Task;
            Assert.Equal("success", response.GetProperty("subtype").GetString());
            return response.GetProperty("response").GetProperty("mcp_response");
        }

        private TaskCompletionSource<JsonElement> Response(string requestId)
        {
            lock (_responses)
            {
                if (!_responses.TryGetValue(requestId, out TaskCompletionSource<JsonElement>? completion))
                {
                    completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _responses[requestId] = completion;
                }
                return completion;
            }
        }

        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task WriteAsync(string data, CancellationToken cancellationToken = default)
        {
            JsonElement written = JsonDocument.Parse(data).RootElement.Clone();
            if (written.GetProperty("type").GetString() == "control_response")
            {
                JsonElement response = written.GetProperty("response");
                Response(response.GetProperty("request_id").GetString()!).TrySetResult(response);
            }
            return Task.CompletedTask;
        }

        public Task EndInputAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async IAsyncEnumerable<JsonElement> ReadMessagesAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (JsonElement message in _output.Reader.ReadAllAsync(cancellationToken))
                yield return message;
        }

        public Task CloseAsync()
        {
            _output.Writer.TryComplete();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => new ValueTask(CloseAsync());
    }
}
