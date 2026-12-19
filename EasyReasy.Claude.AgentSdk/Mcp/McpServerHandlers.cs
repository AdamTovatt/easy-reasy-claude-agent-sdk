using System.Text.Json;

namespace EasyReasy.Claude.AgentSdk.Mcp;

/// <summary>
/// Delegate for listing tools available in an MCP server.
/// </summary>
public delegate Task<IReadOnlyList<McpToolDefinition>> ListToolsDelegate(CancellationToken ct);

/// <summary>
/// Delegate for calling a tool in an MCP server.
/// </summary>
public delegate Task<McpToolResult> CallToolDelegate(string name, JsonElement arguments, CancellationToken ct);

/// <summary>
/// Delegate for listing prompts available in an MCP server.
/// </summary>
public delegate Task<IReadOnlyList<McpPromptDefinition>> ListPromptsDelegate(CancellationToken ct);

/// <summary>
/// Delegate for getting a prompt from an MCP server.
/// </summary>
public delegate Task<McpPromptResult> GetPromptDelegate(string name, Dictionary<string, string>? arguments, CancellationToken ct);

/// <summary>
/// Delegate for listing resources available in an MCP server.
/// </summary>
public delegate Task<IReadOnlyList<McpResourceDefinition>> ListResourcesDelegate(CancellationToken ct);

/// <summary>
/// Delegate for reading a resource from an MCP server.
/// </summary>
public delegate Task<McpResourceResult> ReadResourceDelegate(string uri, CancellationToken ct);

/// <summary>
/// Handlers for an in-process MCP server.
/// </summary>
public class McpServerHandlers
{
    /// <summary>Handler for tools/list requests.</summary>
    public ListToolsDelegate? ListTools { get; init; }

    /// <summary>Handler for tools/call requests.</summary>
    public CallToolDelegate? CallTool { get; init; }

    /// <summary>Handler for prompts/list requests.</summary>
    public ListPromptsDelegate? ListPrompts { get; init; }

    /// <summary>Handler for prompts/get requests.</summary>
    public GetPromptDelegate? GetPrompt { get; init; }

    /// <summary>Handler for resources/list requests.</summary>
    public ListResourcesDelegate? ListResources { get; init; }

    /// <summary>Handler for resources/read requests.</summary>
    public ReadResourceDelegate? ReadResource { get; init; }
}

/// <summary>
/// Definition of an MCP tool.
/// </summary>
public class McpToolDefinition
{
    /// <summary>Tool name.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary>Tool description.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("description")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    /// <summary>JSON Schema for the tool's input parameters.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("inputSchema")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? InputSchema { get; init; }
}

/// <summary>
/// Result of an MCP tool call.
/// </summary>
public class McpToolResult
{
    /// <summary>Content blocks returned by the tool.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("content")]
    public required IReadOnlyList<McpContent> Content { get; init; }

    /// <summary>Whether the tool execution resulted in an error.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("isError")]
    public bool IsError { get; init; }
}

/// <summary>
/// MCP content block (text or other types).
/// </summary>
public class McpContent
{
    /// <summary>Content type (e.g., "text", "image").</summary>
    [System.Text.Json.Serialization.JsonPropertyName("type")]
    public required string Type { get; init; }

    /// <summary>Text content (for type="text").</summary>
    [System.Text.Json.Serialization.JsonPropertyName("text")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; init; }

    /// <summary>Additional data (for other types).</summary>
    [System.Text.Json.Serialization.JsonPropertyName("data")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Data { get; init; }
}

/// <summary>
/// Definition of an MCP prompt.
/// </summary>
public class McpPromptDefinition
{
    /// <summary>Prompt name.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary>Prompt description.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("description")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    /// <summary>Arguments the prompt accepts.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("arguments")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<McpPromptArgument>? Arguments { get; init; }
}

/// <summary>
/// Argument definition for an MCP prompt.
/// </summary>
public class McpPromptArgument
{
    /// <summary>Argument name.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary>Argument description.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("description")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    /// <summary>Whether the argument is required.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("required")]
    public bool Required { get; init; }
}

/// <summary>
/// Result of getting an MCP prompt.
/// </summary>
public class McpPromptResult
{
    /// <summary>Description of the prompt.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("description")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    /// <summary>Messages that make up the prompt.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("messages")]
    public required IReadOnlyList<McpPromptMessage> Messages { get; init; }
}

/// <summary>
/// A message in an MCP prompt.
/// </summary>
public class McpPromptMessage
{
    /// <summary>Role of the message (e.g., "user", "assistant").</summary>
    [System.Text.Json.Serialization.JsonPropertyName("role")]
    public required string Role { get; init; }

    /// <summary>Content of the message.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("content")]
    public required McpContent Content { get; init; }
}

/// <summary>
/// Definition of an MCP resource.
/// </summary>
public class McpResourceDefinition
{
    /// <summary>Resource URI.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("uri")]
    public required string Uri { get; init; }

    /// <summary>Resource name.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary>Resource description.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("description")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    /// <summary>MIME type of the resource.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("mimeType")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? MimeType { get; init; }
}

/// <summary>
/// Result of reading an MCP resource.
/// </summary>
public class McpResourceResult
{
    /// <summary>Contents of the resource.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("contents")]
    public required IReadOnlyList<McpResourceContent> Contents { get; init; }
}

/// <summary>
/// Content of an MCP resource.
/// </summary>
public class McpResourceContent
{
    /// <summary>Resource URI.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("uri")]
    public required string Uri { get; init; }

    /// <summary>MIME type.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("mimeType")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? MimeType { get; init; }

    /// <summary>Text content.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("text")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; init; }

    /// <summary>Binary content (base64 encoded).</summary>
    [System.Text.Json.Serialization.JsonPropertyName("blob")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Blob { get; init; }
}
