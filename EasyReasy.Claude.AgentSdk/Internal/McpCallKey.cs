namespace EasyReasy.Claude.AgentSdk.Internal;

/// <summary>
/// An MCP request to an in-process server.
/// </summary>
/// <param name="ServerName">The server it was sent to.</param>
/// <param name="RequestId">Its JSON-RPC id as raw JSON, so that the number 2 and the string "2" stay apart.</param>
internal readonly record struct McpCallKey(string ServerName, string RequestId);
