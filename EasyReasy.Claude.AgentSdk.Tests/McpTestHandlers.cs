using EasyReasy.Claude.AgentSdk.Mcp;

namespace EasyReasy.Claude.AgentSdk.Tests;

/// <summary>
/// Server handlers shared by the tests that check how MCP calls are scheduled.
/// </summary>
internal static class McpTestHandlers
{
    /// <summary>
    /// Tools where "first" finishes only once "second" has started, and "second" announces that it has. Calls run
    /// one at a time deadlock on them.
    /// </summary>
    public static McpServerHandlers WaitingTools(TaskCompletionSource secondStarted) => new McpServerHandlers
    {
        CallTool = async (name, _, _) =>
        {
            if (name == "second")
                secondStarted.TrySetResult();
            else
                await secondStarted.Task;
            return McpToolResults.Text(name);
        }
    };
}
