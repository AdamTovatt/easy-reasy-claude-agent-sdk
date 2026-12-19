namespace EasyReasy.Claude.AgentSdk.Mcp;

/// <summary>
/// A dictionary of MCP server configs suitable for <see cref="ClaudeAgentOptions.McpServers"/>.
/// </summary>
public sealed class McpServerRegistry : Dictionary<string, object>
{
    /// <summary>
    /// Add an in-process ("sdk") MCP server.
    /// </summary>
    public McpServerRegistry AddSdk(string serverName, Action<McpSdkServerBuilder> configure)
    {
        this[serverName] = McpServers.SdkServer(serverName, configure);
        return this;
    }
}

