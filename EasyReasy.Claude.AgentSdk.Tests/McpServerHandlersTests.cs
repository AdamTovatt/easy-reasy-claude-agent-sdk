using EasyReasy.Claude.AgentSdk.Mcp;
using System.Text.Json;
using Xunit;

namespace EasyReasy.Claude.AgentSdk.Tests;

/// <summary>
/// Tests for the MCP handler and definition types an in-process server is made of.
/// </summary>
public class McpServerHandlersTests
{
    #region McpToolDefinition Tests

    [Fact]
    public void McpToolDefinition_CreatesWithRequiredProperties()
    {
        McpToolDefinition tool = new McpToolDefinition
        {
            Name = "test_tool",
            Description = "A test tool"
        };

        Assert.Equal("test_tool", tool.Name);
        Assert.Equal("A test tool", tool.Description);
        Assert.Null(tool.InputSchema);
    }

    [Fact]
    public void McpToolDefinition_SupportsInputSchema()
    {
        JsonElement schema = JsonSerializer.SerializeToElement(new { type = "object" });

        McpToolDefinition tool = new McpToolDefinition
        {
            Name = "typed_tool",
            Description = "A typed tool",
            InputSchema = schema
        };

        Assert.NotNull(tool.InputSchema);
        Assert.Equal(JsonValueKind.Object, tool.InputSchema.Value.ValueKind);
    }

    #endregion

    #region McpToolResult Tests

    [Fact]
    public void McpToolResult_CreatesSuccessResult()
    {
        McpToolResult result = new McpToolResult
        {
            Content = [new McpContent { Type = "text", Text = "Success!" }],
            IsError = false
        };

        Assert.Single(result.Content);
        Assert.Equal("text", result.Content[0].Type);
        Assert.Equal("Success!", result.Content[0].Text);
        Assert.False(result.IsError);
    }

    [Fact]
    public void McpToolResult_CreatesErrorResult()
    {
        McpToolResult result = new McpToolResult
        {
            Content = [new McpContent { Type = "text", Text = "Error occurred" }],
            IsError = true
        };

        Assert.True(result.IsError);
    }

    #endregion

    #region McpPromptDefinition Tests

    [Fact]
    public void McpPromptDefinition_CreatesWithArguments()
    {
        McpPromptDefinition prompt = new McpPromptDefinition
        {
            Name = "code_review",
            Description = "Review code",
            Arguments =
            [
                new McpPromptArgument
                {
                    Name = "code",
                    Description = "Code to review",
                    Required = true
                }
            ]
        };

        Assert.Equal("code_review", prompt.Name);
        Assert.Single(prompt.Arguments!);
        Assert.True(prompt.Arguments![0].Required);
    }

    #endregion

    #region McpResourceDefinition Tests

    [Fact]
    public void McpResourceDefinition_CreatesWithAllProperties()
    {
        McpResourceDefinition resource = new McpResourceDefinition
        {
            Uri = "file:///test.txt",
            Name = "Test File",
            Description = "A test file",
            MimeType = "text/plain"
        };

        Assert.Equal("file:///test.txt", resource.Uri);
        Assert.Equal("Test File", resource.Name);
        Assert.Equal("text/plain", resource.MimeType);
    }

    #endregion

    #region McpServerHandlers Tests

    [Fact]
    public async Task McpServerHandlers_InvokesListToolsHandler()
    {
        McpServerHandlers handlers = new McpServerHandlers
        {
            ListTools = ct => Task.FromResult<IReadOnlyList<McpToolDefinition>>([
                new McpToolDefinition { Name = "add", Description = "Add numbers" }
            ])
        };

        IReadOnlyList<McpToolDefinition> tools = await handlers.ListTools!(CancellationToken.None);

        Assert.Single(tools);
        Assert.Equal("add", tools[0].Name);
    }

    [Fact]
    public async Task McpServerHandlers_InvokesCallToolHandler()
    {
        McpServerHandlers handlers = new McpServerHandlers
        {
            CallTool = (name, args, ct) =>
            {
                int a = args.GetProperty("a").GetInt32();
                int b = args.GetProperty("b").GetInt32();
                return Task.FromResult(new McpToolResult
                {
                    Content = [new McpContent { Type = "text", Text = (a + b).ToString() }]
                });
            }
        };

        JsonElement args = JsonSerializer.SerializeToElement(new { a = 5, b = 3 });
        McpToolResult result = await handlers.CallTool!("add", args, CancellationToken.None);

        Assert.Equal("8", result.Content[0].Text);
    }

    [Fact]
    public async Task McpServerHandlers_InvokesListPromptsHandler()
    {
        McpServerHandlers handlers = new McpServerHandlers
        {
            ListPrompts = ct => Task.FromResult<IReadOnlyList<McpPromptDefinition>>([
                new McpPromptDefinition { Name = "summarize", Description = "Summarize text" }
            ])
        };

        IReadOnlyList<McpPromptDefinition> prompts = await handlers.ListPrompts!(CancellationToken.None);

        Assert.Single(prompts);
        Assert.Equal("summarize", prompts[0].Name);
    }

    [Fact]
    public async Task McpServerHandlers_InvokesGetPromptHandler()
    {
        McpServerHandlers handlers = new McpServerHandlers
        {
            GetPrompt = (name, args, ct) => Task.FromResult(new McpPromptResult
            {
                Description = $"Prompt: {name}",
                Messages =
                [
                    new McpPromptMessage
                    {
                        Role = "user",
                        Content = new McpContent { Type = "text", Text = "Test message" }
                    }
                ]
            })
        };

        McpPromptResult result = await handlers.GetPrompt!("test", null, CancellationToken.None);

        Assert.Equal("Prompt: test", result.Description);
        Assert.Single(result.Messages);
    }

    [Fact]
    public async Task McpServerHandlers_InvokesListResourcesHandler()
    {
        McpServerHandlers handlers = new McpServerHandlers
        {
            ListResources = ct => Task.FromResult<IReadOnlyList<McpResourceDefinition>>([
                new McpResourceDefinition { Uri = "file:///a.txt", Name = "File A" }
            ])
        };

        IReadOnlyList<McpResourceDefinition> resources = await handlers.ListResources!(CancellationToken.None);

        Assert.Single(resources);
        Assert.Equal("file:///a.txt", resources[0].Uri);
    }

    [Fact]
    public async Task McpServerHandlers_InvokesReadResourceHandler()
    {
        McpServerHandlers handlers = new McpServerHandlers
        {
            ReadResource = (uri, ct) => Task.FromResult(new McpResourceResult
            {
                Contents =
                [
                    new McpResourceContent
                    {
                        Uri = uri,
                        MimeType = "text/plain",
                        Text = "File content"
                    }
                ]
            })
        };

        McpResourceResult result = await handlers.ReadResource!("file:///a.txt", CancellationToken.None);

        Assert.Single(result.Contents);
        Assert.Equal("File content", result.Contents[0].Text);
    }

    #endregion

    #region McpSdkServerConfig Tests

    [Fact]
    public void McpSdkServerConfig_HasCorrectType()
    {
        McpServerHandlers handlers = new McpServerHandlers();
        McpSdkServerConfig config = new McpSdkServerConfig
        {
            Name = "test",
            Handlers = handlers
        };

        Assert.Equal("sdk", config.Type);
        Assert.Equal("test", config.Name);
        Assert.Same(handlers, config.Handlers);
    }

    #endregion
}
