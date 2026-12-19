using EasyReasy.Claude.AgentSdk.Mcp;
using System.Text.Json;
using Xunit;

namespace EasyReasy.Claude.AgentSdk.Tests;

/// <summary>
/// Tests for <see cref="McpMessageRouter"/>: what each JSON-RPC message is answered with, and that nothing
/// serializes calls.
/// </summary>
public class McpMessageRouterTests
{
    // Bounds the waits in the concurrency tests: a router that serializes calls deadlocks them, and this turns
    // the deadlock into a failure.
    private static readonly TimeSpan DeadlockTimeout = TimeSpan.FromSeconds(10);

    // JSON-RPC 2.0's error codes, and the newest protocol version the router agrees to.
    private const int InvalidRequest = -32600;
    private const int MethodNotFound = -32601;
    private const int InvalidParams = -32602;
    private const int InternalError = -32603;
    private const string LatestProtocolVersion = "2025-06-18";

    #region Construction

    [Fact]
    public void Constructor_NullConfig_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new McpMessageRouter(null!));
    }

    [Fact]
    public void Constructor_ConfigWithoutHandlers_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new McpMessageRouter(new McpSdkServerConfig { Name = "s" }));
    }

    #endregion

    #region initialize

    [Theory]
    [InlineData("2024-11-05")]
    [InlineData("2025-03-26")]
    [InlineData("2025-06-18")]
    public async Task Initialize_SupportedVersion_IsEchoed(string version)
    {
        JsonElement result = await ResultOfAsync(
            Router(new McpServerHandlers()),
            Request(1, "initialize", new { protocolVersion = version, capabilities = new { } }));

        Assert.Equal(version, result.GetProperty("protocolVersion").GetString());
    }

    [Theory]
    [InlineData("2099-01-01")]
    [InlineData("2024-10-07")]
    public async Task Initialize_UnsupportedVersion_AnswersTheLatest(string version)
    {
        JsonElement result = await ResultOfAsync(
            Router(new McpServerHandlers()),
            Request(1, "initialize", new { protocolVersion = version }));

        Assert.Equal(LatestProtocolVersion, result.GetProperty("protocolVersion").GetString());
    }

    [Theory]
    [InlineData("""{"protocolVersion":20250326}""")]
    [InlineData("""{"protocolVersion":null}""")]
    [InlineData("""{"protocolVersion":["2025-03-26"]}""")]
    public async Task Initialize_NonStringVersion_AnswersTheLatest(string parameters)
    {
        JsonElement result = await ResultOfAsync(Router(new McpServerHandlers()), RequestWithJsonParams(1, "initialize", parameters));

        Assert.Equal(LatestProtocolVersion, result.GetProperty("protocolVersion").GetString());
    }

    [Fact]
    public async Task Initialize_WithoutParams_AnswersTheLatest()
    {
        JsonElement result = await ResultOfAsync(Router(new McpServerHandlers()), Request(1, "initialize"));

        Assert.Equal(LatestProtocolVersion, result.GetProperty("protocolVersion").GetString());
    }

    [Fact]
    public async Task Initialize_NamesTheServerByTheConfigsName()
    {
        McpMessageRouter router = new McpMessageRouter(new McpSdkServerConfig
        {
            Name = "calculator",
            Handlers = new McpServerHandlers()
        });

        JsonElement result = await ResultOfAsync(router, Request(1, "initialize"));

        Assert.Equal("calculator", result.GetProperty("serverInfo").GetProperty("name").GetString());
    }

    [Fact]
    public async Task Initialize_ToolsOnly_AdvertisesOnlyTools()
    {
        McpServerHandlers handlers = new McpServerHandlers
        {
            ListTools = _ => Task.FromResult<IReadOnlyList<McpToolDefinition>>([]),
            CallTool = (_, _, _) => Task.FromResult(McpToolResults.Text("x"))
        };

        JsonElement capabilities = (await ResultOfAsync(Router(handlers), Request(1, "initialize")))
            .GetProperty("capabilities");

        Assert.Equal(["tools"], capabilities.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task Initialize_PromptsAndResources_AdvertisesThemAndNotTools()
    {
        McpServerHandlers handlers = new McpServerHandlers
        {
            ListPrompts = _ => Task.FromResult<IReadOnlyList<McpPromptDefinition>>([]),
            ListResources = _ => Task.FromResult<IReadOnlyList<McpResourceDefinition>>([])
        };

        JsonElement capabilities = (await ResultOfAsync(Router(handlers), Request(1, "initialize")))
            .GetProperty("capabilities");

        Assert.Equal(["prompts", "resources"], capabilities.EnumerateObject().Select(p => p.Name).Order());
    }

    #endregion

    #region ping, ids and unknown methods

    [Fact]
    public async Task Ping_AnswersAnEmptyObject()
    {
        JsonElement reply = await ReplyToAsync(Router(new McpServerHandlers()), Request(7, "ping"));

        Assert.Equal("2.0", reply.GetProperty("jsonrpc").GetString());
        Assert.Equal(7, reply.GetProperty("id").GetInt32());
        JsonElement result = reply.GetProperty("result");
        Assert.Equal(JsonValueKind.Object, result.ValueKind);
        Assert.Empty(result.EnumerateObject());
    }

    [Fact]
    public async Task Request_StringId_IsEchoed()
    {
        JsonElement reply = await ReplyToAsync(Router(new McpServerHandlers()), Request("abc", "ping"));

        Assert.Equal("abc", reply.GetProperty("id").GetString());
    }

    [Fact]
    public async Task Request_NullId_IsAnsweredWithNullId()
    {
        JsonElement reply = await ReplyToAsync(
            Router(new McpServerHandlers()),
            Parse("""{"jsonrpc":"2.0","id":null,"method":"ping"}"""));

        Assert.Equal(JsonValueKind.Null, reply.GetProperty("id").ValueKind);
        Assert.True(reply.TryGetProperty("result", out _));
    }

    [Fact]
    public async Task UnknownMethod_IsMethodNotFound()
    {
        JsonElement reply = await ReplyToAsync(Router(new McpServerHandlers()), Request(4, "unsupported/method"));

        Assert.Equal(MethodNotFound, ErrorCode(reply));
        Assert.Equal(4, reply.GetProperty("id").GetInt32());
    }

    [Theory]
    [InlineData("tools/call", """{"name":"x"}""")]
    [InlineData("prompts/get", """{"name":"x"}""")]
    [InlineData("resources/read", """{"uri":"x"}""")]
    public async Task CallWithoutItsHandler_IsMethodNotFound(string method, string parameters)
    {
        JsonElement reply = await ReplyToAsync(Router(new McpServerHandlers()), Request(1, method, Parse(parameters)));

        Assert.Equal(MethodNotFound, ErrorCode(reply));
    }

    [Fact]
    public async Task ToolsList_AnswersTheHandlersTools()
    {
        McpServerHandlers handlers = new McpServerHandlers
        {
            ListTools = _ => Task.FromResult<IReadOnlyList<McpToolDefinition>>([
                new McpToolDefinition { Name = "add", Description = "Add numbers" },
                new McpToolDefinition { Name = "sub", Description = "Subtract numbers" }
            ])
        };

        JsonElement tools = (await ResultOfAsync(Router(handlers), Request(2, "tools/list"))).GetProperty("tools");

        Assert.Equal(["add", "sub"], tools.EnumerateArray().Select(t => t.GetProperty("name").GetString()));
    }

    [Theory]
    [InlineData("tools/list", "tools")]
    [InlineData("prompts/list", "prompts")]
    [InlineData("resources/list", "resources")]
    public async Task ListWithoutItsHandler_IsEmpty(string method, string property)
    {
        JsonElement result = await ResultOfAsync(Router(new McpServerHandlers()), Request(1, method));

        Assert.Equal(0, result.GetProperty(property).GetArrayLength());
    }

    #endregion

    #region Notifications

    [Theory]
    [InlineData("notifications/initialized")]
    [InlineData("ping")]
    [InlineData("unknown/method")]
    public async Task Notification_IsNotAnswered(string method)
    {
        JsonElement? reply = await Router(new McpServerHandlers())
            .RouteAsync(Parse($$"""{"jsonrpc":"2.0","method":"{{method}}"}"""), CancellationToken.None);

        Assert.Null(reply);
    }

    [Fact]
    public async Task Notification_DoesNotReachAHandler()
    {
        int calls = 0;
        McpServerHandlers handlers = new McpServerHandlers
        {
            CallTool = (_, _, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(McpToolResults.Text("x"));
            }
        };

        JsonElement? reply = await Router(handlers).RouteAsync(
            Parse("""{"jsonrpc":"2.0","method":"tools/call","params":{"name":"x"}}"""),
            CancellationToken.None);

        Assert.Null(reply);
        Assert.Equal(0, calls);
    }

    #endregion

    #region Malformed messages

    [Theory]
    [InlineData("42")]
    [InlineData("\"ping\"")]
    [InlineData("null")]
    [InlineData("""{"id":1,"method":"ping"}""")]
    [InlineData("""{"jsonrpc":"1.0","id":1,"method":"ping"}""")]
    [InlineData("""{"jsonrpc":2.0,"id":1,"method":"ping"}""")]
    [InlineData("""{"jsonrpc":"2.0","id":1}""")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":5}""")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"ping","params":"x"}""")]
    [InlineData("""{"jsonrpc":"2.0","id":{"a":1},"method":"ping"}""")]
    [InlineData("""{"jsonrpc":"2.0","id":true,"method":"ping"}""")]
    [InlineData("""{"jsonrpc":"2.0","method":5}""")]
    public async Task Malformed_IsInvalidRequest(string message)
    {
        JsonElement reply = await ReplyToAsync(Router(new McpServerHandlers()), Parse(message));

        Assert.Equal(InvalidRequest, ErrorCode(reply));
    }

    [Fact]
    public async Task Malformed_WithAValidId_IsAnsweredWithThatId()
    {
        JsonElement reply = await ReplyToAsync(
            Router(new McpServerHandlers()),
            Parse("""{"jsonrpc":"2.0","id":9,"method":5}"""));

        Assert.Equal(9, reply.GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task Malformed_WithAnInvalidId_IsAnsweredWithNullId()
    {
        JsonElement reply = await ReplyToAsync(
            Router(new McpServerHandlers()),
            Parse("""{"jsonrpc":"2.0","id":[1],"method":"ping"}"""));

        Assert.Equal(JsonValueKind.Null, reply.GetProperty("id").ValueKind);
    }

    #endregion

    #region Params

    [Theory]
    [InlineData("tools/call", null)]
    [InlineData("tools/call", """[]""")]
    [InlineData("tools/call", """{}""")]
    [InlineData("tools/call", """{"name":3}""")]
    [InlineData("tools/call", """{"name":"x","arguments":[1]}""")]
    [InlineData("tools/call", """{"name":"x","arguments":"a"}""")]
    [InlineData("prompts/get", """{}""")]
    [InlineData("prompts/get", """{"name":"x","arguments":{"a":1}}""")]
    [InlineData("prompts/get", """{"name":"x","arguments":[]}""")]
    [InlineData("resources/read", """{}""")]
    [InlineData("resources/read", """{"uri":null}""")]
    public async Task UnusableParams_AreInvalidParams(string method, string? parameters)
    {
        JsonElement reply = await ReplyToAsync(Router(AllHandlers()), RequestWithJsonParams(1, method, parameters));

        Assert.Equal(InvalidParams, ErrorCode(reply));
    }

    [Theory]
    [InlineData("""{"name":"echo"}""")]
    [InlineData("""{"name":"echo","arguments":null}""")]
    public async Task ToolsCall_WithoutArguments_PassesAnEmptyObject(string parameters)
    {
        JsonElement? received = null;
        McpServerHandlers handlers = new McpServerHandlers
        {
            CallTool = (_, args, _) =>
            {
                received = args.Clone();
                return Task.FromResult(McpToolResults.Text("x"));
            }
        };

        await ResultOfAsync(Router(handlers), Request(1, "tools/call", Parse(parameters)));

        Assert.Equal(JsonValueKind.Object, received!.Value.ValueKind);
        Assert.Empty(received.Value.EnumerateObject());
    }

    [Fact]
    public async Task ToolsCall_PassesNameAndArgumentsAndAnswersTheResult()
    {
        McpServerHandlers handlers = new McpServerHandlers
        {
            CallTool = (name, args, _) =>
            {
                int a = args.GetProperty("a").GetInt32();
                int b = args.GetProperty("b").GetInt32();
                return Task.FromResult(McpToolResults.Text((name == "add" ? a + b : a - b).ToString()));
            }
        };

        JsonElement result = await ResultOfAsync(
            Router(handlers),
            Request(3, "tools/call", new { name = "add", arguments = new { a = 10, b = 5 } }));

        Assert.Equal("15", result.GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task PromptsGet_PassesStringArguments()
    {
        Dictionary<string, string>? received = null;
        McpServerHandlers handlers = new McpServerHandlers
        {
            GetPrompt = (_, args, _) =>
            {
                received = args;
                return Task.FromResult(new McpPromptResult { Messages = [] });
            }
        };

        await ResultOfAsync(Router(handlers), Request(1, "prompts/get", new { name = "p", arguments = new { topic = "x" } }));

        Assert.Equal("x", received!["topic"]);
    }

    [Theory]
    [InlineData("""{"name":"p"}""")]
    [InlineData("""{"name":"p","arguments":null}""")]
    public async Task PromptsGet_WithoutArguments_PassesNull(string parameters)
    {
        bool called = false;
        Dictionary<string, string>? received = new Dictionary<string, string>();
        McpServerHandlers handlers = new McpServerHandlers
        {
            GetPrompt = (_, args, _) =>
            {
                called = true;
                received = args;
                return Task.FromResult(new McpPromptResult { Messages = [] });
            }
        };

        await ResultOfAsync(Router(handlers), RequestWithJsonParams(1, "prompts/get", parameters));

        Assert.True(called);
        Assert.Null(received);
    }

    #endregion

    #region Handler failures and cancellation

    [Fact]
    public async Task HandlerThrows_IsInternalErrorWithItsMessage()
    {
        McpServerHandlers handlers = new McpServerHandlers
        {
            CallTool = (_, _, _) => throw new InvalidOperationException("boom")
        };

        JsonElement reply = await ReplyToAsync(Router(handlers), Request(5, "tools/call", new { name = "x" }));

        Assert.Equal(InternalError, ErrorCode(reply));
        Assert.Equal("boom", reply.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal(5, reply.GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task HandlerCancelledWhileTheCallersTokenIsLive_IsInternalError()
    {
        McpServerHandlers handlers = new McpServerHandlers
        {
            CallTool = (_, _, _) => throw new OperationCanceledException("handler gave up")
        };

        JsonElement reply = await ReplyToAsync(Router(handlers), Request(1, "tools/call", new { name = "x" }));

        Assert.Equal(InternalError, ErrorCode(reply));
    }

    [Fact]
    public async Task CallersTokenCancelled_Propagates()
    {
        using CancellationTokenSource cts = new CancellationTokenSource();
        McpServerHandlers handlers = new McpServerHandlers
        {
            CallTool = async (_, _, ct) =>
            {
                cts.Cancel();
                await Task.Delay(Timeout.Infinite, ct);
                return McpToolResults.Text("unreachable");
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Router(handlers).RouteAsync(Request(1, "tools/call", new { name = "x" }), cts.Token));
    }

    [Theory]
    [InlineData("tools/list", null)]
    [InlineData("tools/call", """{"name":"x"}""")]
    [InlineData("prompts/list", null)]
    [InlineData("prompts/get", """{"name":"x"}""")]
    [InlineData("resources/list", null)]
    [InlineData("resources/read", """{"uri":"x"}""")]
    public async Task CallersToken_ReachesTheHandler(string method, string? parameters)
    {
        using CancellationTokenSource cts = new CancellationTokenSource();
        CancellationToken received = default;
        McpServerHandlers handlers = AllHandlers(ct => received = ct);
        JsonElement? reply = await Router(handlers).RouteAsync(RequestWithJsonParams(1, method, parameters), cts.Token);

        Assert.True(reply!.Value.TryGetProperty("result", out _), reply.Value.GetRawText());
        Assert.Equal(cts.Token, received);
    }

    #endregion

    #region Concurrency

    [Fact]
    public async Task ConcurrentCalls_RunConcurrently()
    {
        // The first call can only finish once the second has started, so calls run one at a time deadlock.
        TaskCompletionSource secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        McpMessageRouter router = Router(McpTestHandlers.WaitingTools(secondStarted));

        Task<JsonElement?> first = router.RouteAsync(Request(1, "tools/call", new { name = "first" }), CancellationToken.None);
        Task<JsonElement?> second = router.RouteAsync(Request(2, "tools/call", new { name = "second" }), CancellationToken.None);

        JsonElement?[] replies = await Task.WhenAll(first, second).WaitAsync(DeadlockTimeout);

        Assert.All(replies, reply => Assert.True(reply!.Value.TryGetProperty("result", out _)));
    }

    #endregion

    #region Batches

    [Fact]
    public async Task Batch_AnswersItsRequestsInOrderAndNotItsNotifications()
    {
        JsonElement batch = Parse("""
            [
              {"jsonrpc":"2.0","id":1,"method":"ping"},
              {"jsonrpc":"2.0","method":"notifications/initialized"},
              {"jsonrpc":"2.0","id":2,"method":"unknown"}
            ]
            """);

        JsonElement reply = await ReplyToAsync(Router(new McpServerHandlers()), batch);

        Assert.Equal(JsonValueKind.Array, reply.ValueKind);
        Assert.Equal(2, reply.GetArrayLength());
        Assert.Equal(1, reply[0].GetProperty("id").GetInt32());
        Assert.True(reply[0].TryGetProperty("result", out _));
        Assert.Equal(2, reply[1].GetProperty("id").GetInt32());
        Assert.Equal(MethodNotFound, ErrorCode(reply[1]));
    }

    [Fact]
    public async Task Batch_OfNotificationsOnly_IsNotAnswered()
    {
        JsonElement batch = Parse("""
            [
              {"jsonrpc":"2.0","method":"notifications/initialized"},
              {"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":1}}
            ]
            """);

        JsonElement? reply = await Router(new McpServerHandlers()).RouteAsync(batch, CancellationToken.None);

        Assert.Null(reply);
    }

    [Fact]
    public async Task Batch_Empty_IsOneInvalidRequest()
    {
        JsonElement reply = await ReplyToAsync(Router(new McpServerHandlers()), Parse("[]"));

        Assert.Equal(JsonValueKind.Object, reply.ValueKind);
        Assert.Equal(InvalidRequest, ErrorCode(reply));
    }

    [Fact]
    public async Task Batch_InvalidElements_AreEachInvalidRequest()
    {
        JsonElement reply = await ReplyToAsync(
            Router(new McpServerHandlers()),
            Parse("""[1, [{"jsonrpc":"2.0","id":1,"method":"ping"}]]"""));

        Assert.Equal(2, reply.GetArrayLength());
        Assert.All(reply.EnumerateArray(), element => Assert.Equal(InvalidRequest, ErrorCode(element)));
    }

    [Fact]
    public async Task Batch_RoutesItsRequestsConcurrently()
    {
        TaskCompletionSource secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        JsonElement batch = JsonSerializer.SerializeToElement(new[]
        {
            Request(1, "tools/call", new { name = "first" }),
            Request(2, "tools/call", new { name = "second" })
        });

        JsonElement? reply = await Router(McpTestHandlers.WaitingTools(secondStarted))
            .RouteAsync(batch, CancellationToken.None)
            .WaitAsync(DeadlockTimeout);

        Assert.NotNull(reply);
        Assert.Equal(
            ["first", "second"],
            reply.Value.EnumerateArray().Select(r => r.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()));
    }

    [Fact]
    public async Task Batch_HandlerThrows_IsInternalErrorAtItsPosition()
    {
        McpServerHandlers handlers = new McpServerHandlers
        {
            CallTool = (name, _, _) => name == "bad"
                ? throw new InvalidOperationException("boom")
                : Task.FromResult(McpToolResults.Text(name))
        };
        JsonElement batch = JsonSerializer.SerializeToElement(new[]
        {
            Request(1, "tools/call", new { name = "good" }),
            Request(2, "tools/call", new { name = "bad" })
        });

        JsonElement reply = await ReplyToAsync(Router(handlers), batch);

        Assert.True(reply[0].TryGetProperty("result", out _));
        Assert.Equal(2, reply[1].GetProperty("id").GetInt32());
        Assert.Equal(InternalError, ErrorCode(reply[1]));
    }

    #endregion

    #region Wire shape

    [Fact]
    public async Task ToolsList_UsesMcpFieldNamesAndLeavesOutUnsetOnes()
    {
        McpServerHandlers handlers = new McpServerHandlers
        {
            ListTools = _ => Task.FromResult<IReadOnlyList<McpToolDefinition>>([
                new McpToolDefinition { Name = "described", Description = "Adds", InputSchema = Parse("""{"type":"object"}""") },
                new McpToolDefinition { Name = "bare" }
            ])
        };

        JsonElement tools = (await ResultOfAsync(Router(handlers), Request(1, "tools/list"))).GetProperty("tools");

        Assert.Equal("Adds", tools[0].GetProperty("description").GetString());
        Assert.Equal("object", tools[0].GetProperty("inputSchema").GetProperty("type").GetString());
        Assert.Equal(["name"], tools[1].EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task ToolsCall_UsesMcpFieldNamesAndLeavesOutUnsetOnes()
    {
        McpServerHandlers handlers = new McpServerHandlers
        {
            CallTool = (_, _, _) => Task.FromResult(McpToolResults.Text("done", isError: true))
        };

        JsonElement result = await ResultOfAsync(Router(handlers), Request(1, "tools/call", new { name = "x" }));

        Assert.True(result.GetProperty("isError").GetBoolean());
        JsonElement content = result.GetProperty("content")[0];
        Assert.Equal(["type", "text"], content.EnumerateObject().Select(p => p.Name));
        Assert.Equal("done", content.GetProperty("text").GetString());
    }

    [Fact]
    public async Task PromptsList_UsesMcpFieldNames()
    {
        McpServerHandlers handlers = new McpServerHandlers
        {
            ListPrompts = _ => Task.FromResult<IReadOnlyList<McpPromptDefinition>>([
                new McpPromptDefinition
                {
                    Name = "review",
                    Arguments = [new McpPromptArgument { Name = "file", Required = true }]
                }
            ])
        };

        JsonElement prompt = (await ResultOfAsync(Router(handlers), Request(1, "prompts/list")))
            .GetProperty("prompts")[0];

        Assert.Equal("review", prompt.GetProperty("name").GetString());
        Assert.False(prompt.TryGetProperty("description", out _));
        JsonElement argument = prompt.GetProperty("arguments")[0];
        Assert.Equal("file", argument.GetProperty("name").GetString());
        Assert.True(argument.GetProperty("required").GetBoolean());
    }

    [Fact]
    public async Task ResourcesRead_UsesMcpFieldNames()
    {
        McpServerHandlers handlers = new McpServerHandlers
        {
            ReadResource = (uri, _) => Task.FromResult(new McpResourceResult
            {
                Contents = [new McpResourceContent { Uri = uri, MimeType = "text/plain", Text = "hello" }]
            })
        };

        JsonElement content = (await ResultOfAsync(Router(handlers), Request(1, "resources/read", new { uri = "file:///a.txt" })))
            .GetProperty("contents")[0];

        Assert.Equal("file:///a.txt", content.GetProperty("uri").GetString());
        Assert.Equal("text/plain", content.GetProperty("mimeType").GetString());
        Assert.Equal("hello", content.GetProperty("text").GetString());
        Assert.False(content.TryGetProperty("blob", out _));
    }

    #endregion

    #region Helpers

    private static McpMessageRouter Router(McpServerHandlers handlers) =>
        new McpMessageRouter(new McpSdkServerConfig { Name = "test-server", Handlers = handlers });

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static JsonElement Request(object id, string method) =>
        JsonSerializer.SerializeToElement(new { jsonrpc = "2.0", id, method });

    private static JsonElement Request(object id, string method, object parameters) =>
        JsonSerializer.SerializeToElement(new { jsonrpc = "2.0", id, method, @params = parameters });

    /// <summary>A request whose params are <paramref name="parametersJson"/>, or that has none when it is null.</summary>
    private static JsonElement RequestWithJsonParams(object id, string method, string? parametersJson) =>
        parametersJson == null ? Request(id, method) : Request(id, method, Parse(parametersJson));

    private static async Task<JsonElement> ReplyToAsync(McpMessageRouter router, JsonElement message)
    {
        JsonElement? reply = await router.RouteAsync(message, CancellationToken.None);
        Assert.NotNull(reply);
        return reply.Value;
    }

    private static async Task<JsonElement> ResultOfAsync(McpMessageRouter router, JsonElement message)
    {
        JsonElement reply = await ReplyToAsync(router, message);
        Assert.True(reply.TryGetProperty("result", out JsonElement result), reply.GetRawText());
        return result;
    }

    private static int ErrorCode(JsonElement reply) => reply.GetProperty("error").GetProperty("code").GetInt32();

    /// <summary>A handler of every kind, each reporting the token it was given to <paramref name="onToken"/>.</summary>
    private static McpServerHandlers AllHandlers(Action<CancellationToken>? onToken = null)
    {
        void Seen(CancellationToken ct) => onToken?.Invoke(ct);

        return new McpServerHandlers
        {
            ListTools = ct => { Seen(ct); return Task.FromResult<IReadOnlyList<McpToolDefinition>>([]); },
            CallTool = (_, _, ct) => { Seen(ct); return Task.FromResult(McpToolResults.Text("x")); },
            ListPrompts = ct => { Seen(ct); return Task.FromResult<IReadOnlyList<McpPromptDefinition>>([]); },
            GetPrompt = (_, _, ct) => { Seen(ct); return Task.FromResult(new McpPromptResult { Messages = [] }); },
            ListResources = ct => { Seen(ct); return Task.FromResult<IReadOnlyList<McpResourceDefinition>>([]); },
            ReadResource = (_, ct) => { Seen(ct); return Task.FromResult(new McpResourceResult { Contents = [] }); }
        };
    }

    #endregion
}
