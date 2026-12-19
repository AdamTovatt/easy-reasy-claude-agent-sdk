using System.Text.Json;

namespace EasyReasy.Claude.AgentSdk.Mcp;

/// <summary>
/// The JSON-RPC 2.0 replies and error codes MCP messages are answered with.
/// </summary>
internal static class JsonRpc
{
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;

    /// <summary>Whether <paramref name="id"/> is of a kind a request id may be: a string, a number or null.</summary>
    public static bool IsValidId(JsonElement id) =>
        id.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null;

    /// <summary>The id to answer <paramref name="message"/> with: its own when it carries a valid one, otherwise null.</summary>
    public static JsonElement? IdOf(JsonElement message) =>
        message.ValueKind == JsonValueKind.Object && message.TryGetProperty("id", out JsonElement id) && IsValidId(id)
            ? id.Clone()
            : null;

    public static JsonElement Result(JsonElement? id, object result) =>
        JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = result
        });

    public static JsonElement Error(JsonElement? id, int code, string message) =>
        JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new { code, message }
        });
}
