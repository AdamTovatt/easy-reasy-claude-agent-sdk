namespace EasyReasy.Claude.AgentSdk.Mcp;

/// <summary>
/// Helpers for building MCP server configurations.
/// </summary>
public static class McpServers
{
    /// <summary>
    /// Create an empty MCP server registry.
    /// </summary>
    public static McpServerRegistry Create() => new();

    /// <summary>
    /// Create a registry with a single in-process ("sdk") MCP server.
    /// </summary>
    public static McpServerRegistry Sdk(string serverName, Action<McpSdkServerBuilder> configure)
        => new McpServerRegistry().AddSdk(serverName, configure);

    /// <summary>
    /// Build an in-process ("sdk") MCP server's configuration on its own, for instance to serve it with an
    /// <see cref="McpMessageRouter"/> over a transport of your own.
    /// </summary>
    public static McpSdkServerConfig SdkServer(string serverName, Action<McpSdkServerBuilder> configure)
    {
        McpSdkServerBuilder builder = new McpSdkServerBuilder(serverName);
        configure(builder);
        return builder.Build();
    }

    /// <summary>
    /// The in-process ("sdk") servers among <paramref name="mcpServers"/>, the value of
    /// <see cref="ClaudeAgentOptions.McpServers"/>, under the names the CLI addresses them by.
    /// </summary>
    internal static IEnumerable<KeyValuePair<string, McpSdkServerConfig>> SdkServersIn(object? mcpServers)
    {
        if (mcpServers is not Dictionary<string, object> servers)
            yield break;

        foreach ((string name, object config) in servers)
        {
            if (config is McpSdkServerConfig sdkConfig)
                yield return new KeyValuePair<string, McpSdkServerConfig>(name, sdkConfig);
        }
    }
}

