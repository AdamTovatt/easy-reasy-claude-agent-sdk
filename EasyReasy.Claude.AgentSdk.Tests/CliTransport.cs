using EasyReasy.Claude.AgentSdk.Internal;
using EasyReasy.Claude.AgentSdk.Mcp;
using EasyReasy.Claude.AgentSdk.Transport;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Xunit;

namespace EasyReasy.Claude.AgentSdk.Tests;

/// <summary>
/// A transport that plays the CLI's side of the control protocol: it sends control requests on its output and
/// collects the control responses written back, by request id.
/// </summary>
internal sealed class CliTransport : ITransport
{
    private readonly Channel<JsonElement> _output = Channel.CreateUnbounded<JsonElement>();
    private readonly Dictionary<string, TaskCompletionSource<JsonElement>> _responses = new();

    public bool IsReady => true;

    /// <summary>A started handler on this transport, serving <paramref name="servers"/> in process.</summary>
    public async Task<QueryHandler> StartAsync(params (string Name, McpServerHandlers Handlers)[] servers)
    {
        ClaudeAgentOptions options = new ClaudeAgentOptions
        {
            McpServers = servers.ToDictionary(
                server => server.Name,
                server => (object)new McpSdkServerConfig { Name = server.Name, Handlers = server.Handlers })
        };
        QueryHandler handler = new QueryHandler(this, options);
        await handler.StartAsync();
        return handler;
    }

    public void SendMcpMessage(string requestId, string serverName, object message) =>
        SendControlRequest(requestId, new { subtype = "mcp_message", server_name = serverName, message });

    public void SendToolCall(string requestId, string serverName, object id, string tool) =>
        SendMcpMessage(requestId, serverName, new { jsonrpc = "2.0", id, method = "tools/call", @params = new { name = tool } });

    public void SendControlRequest(string requestId, object request) =>
        Send(new { type = "control_request", request_id = requestId, request });

    public void Send(object message) => _output.Writer.TryWrite(JsonSerializer.SerializeToElement(message));

    /// <summary>Whether the SDK has answered <paramref name="requestId"/>.</summary>
    public bool HasAnswered(string requestId) => Response(requestId).Task.IsCompleted;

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
