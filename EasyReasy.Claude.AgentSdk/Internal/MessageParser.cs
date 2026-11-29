using System.Text.Json;

namespace EasyReasy.Claude.AgentSdk.Internal;

/// <summary>
/// Parser for CLI output messages into typed Message objects.
/// </summary>
internal static class MessageParser
{
    /// <summary>
    /// Parse message from CLI output into typed Message objects.
    /// </summary>
    /// <param name="data">Raw message JSON from CLI output.</param>
    /// <returns>Parsed Message object.</returns>
    /// <exception cref="MessageParseException">If parsing fails or message type is unrecognized.</exception>
    public static Message? Parse(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            throw new MessageParseException(
                $"Invalid message data type (expected object, got {data.ValueKind})",
                data
            );
        }

        if (!data.TryGetProperty("type", out JsonElement typeElement) ||
            typeElement.ValueKind != JsonValueKind.String)
        {
            throw new MessageParseException("Message missing 'type' field", data);
        }

        string? messageType = typeElement.GetString();

        return messageType switch
        {
            "user" => ParseUserMessage(data),
            "assistant" => ParseAssistantMessage(data),
            "system" => ParseSystemMessage(data),
            "result" => ParseResultMessage(data),
            "stream_event" => ParseStreamEvent(data),
            "rate_limit_event" => ParseRateLimitEvent(data),
            _ => null
        };
    }

    /// <summary>
    /// Reads the record-level <c>uuid</c>, or <c>null</c> when it is missing or not a string. The
    /// field is optional metadata, so the ValueKind check keeps a malformed value from throwing out
    /// of GetString and failing the whole message.
    /// </summary>
    private static string? ReadUuid(JsonElement data)
    {
        return data.TryGetProperty("uuid", out JsonElement uuid) && uuid.ValueKind == JsonValueKind.String
            ? uuid.GetString()
            : null;
    }

    /// <summary>
    /// Reads the record's <c>thinking_display</c>. Absent, null or not a string is no display,
    /// rather than a failed message; a string with no case here is
    /// <see cref="ThinkingDisplay.Unknown"/>, so a value the CLI adds later is still seen as a
    /// display that was set.
    /// </summary>
    private static ThinkingDisplay? ReadThinkingDisplay(JsonElement data)
    {
        if (!data.TryGetProperty("thinking_display", out JsonElement display) ||
            display.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return display.GetString() switch
        {
            "omitted" => ThinkingDisplay.Omitted,
            "summarized" => ThinkingDisplay.Summarized,
            "highlights" => ThinkingDisplay.Highlights,
            "updates" => ThinkingDisplay.Updates,
            _ => ThinkingDisplay.Unknown
        };
    }

    /// <summary>
    /// Parses one content block. A type this SDK does not know becomes an
    /// <see cref="UnknownContentBlock"/> rather than an exception, because the CLI adds block types
    /// over time and one new block must not fail the message, and with it the session, it came in.
    /// A block without a string <c>type</c>, or of a known type with a missing field, still throws.
    /// </summary>
    /// <exception cref="MessageParseException">
    /// If the block has no string <c>type</c>, or a known block type lacks a required field or has
    /// one of the wrong JSON kind.
    /// </exception>
    internal static ContentBlock ParseContentBlock(JsonElement block)
    {
        if (!block.TryGetProperty("type", out JsonElement typeElement) ||
            typeElement.ValueKind != JsonValueKind.String)
        {
            throw new MessageParseException("Content block missing string 'type' field", block);
        }

        try
        {
            return ParseContentBlockOfType(typeElement.GetString()!, block);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException)
        {
            throw new MessageParseException($"Missing required field in content block: {ex.Message}", block);
        }
    }

    private static ContentBlock ParseContentBlockOfType(string blockType, JsonElement block)
    {
        return blockType switch
        {
            "text" => new TextBlock(block.GetProperty("text").GetString()!),
            "thinking" => new ThinkingBlock(
                block.GetProperty("thinking").GetString()!,
                block.GetProperty("signature").GetString()!
            ),
            "tool_use" => new ToolUseBlock(
                block.GetProperty("id").GetString()!,
                block.GetProperty("name").GetString()!,
                block.GetProperty("input").Clone()
            ),
            "tool_result" => new ToolResultBlock(
                block.GetProperty("tool_use_id").GetString()!,
                block.TryGetProperty("content", out JsonElement c) ? c.Clone() : null,
                block.TryGetProperty("is_error", out JsonElement e) ? e.GetBoolean() : null
            ),
            "fallback" => new FallbackBlock(
                block.GetProperty("from").GetProperty("model").GetString()!,
                block.GetProperty("to").GetProperty("model").GetString()!
            ),
            _ => new UnknownContentBlock(blockType, block.Clone())
        };
    }

    private static UserMessage ParseUserMessage(JsonElement data)
    {
        try
        {
            JsonElement message = data.GetProperty("message");
            JsonElement content = message.GetProperty("content");

            return new UserMessage
            {
                Content = content.Clone(),
                Uuid = ReadUuid(data),
                ParentToolUseId = data.TryGetProperty("parent_tool_use_id", out JsonElement pid)
                    ? pid.GetString()
                    : null
            };
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException)
        {
            throw new MessageParseException($"Missing required field in user message: {ex.Message}", data);
        }
    }

    private static AssistantMessage ParseAssistantMessage(JsonElement data)
    {
        try
        {
            JsonElement message = data.GetProperty("message");
            JsonElement contentArray = message.GetProperty("content");
            string model = message.GetProperty("model").GetString()
                ?? throw new MessageParseException("Missing model in assistant message", data);

            List<ContentBlock> contentBlocks = new List<ContentBlock>();

            foreach (JsonElement block in contentArray.EnumerateArray())
            {
                contentBlocks.Add(ParseContentBlock(block));
            }

            // The CLI emits error at the record level, as a sibling of message rather than inside
            // it, so this reads data and not message. The ValueKind check earns its place twice: a
            // number or object would throw out of GetString and fail the whole message, and an
            // explicit null would not throw at all but fall through to Unknown below, reporting an
            // error on a message that said it had none.
            AssistantMessageError? error = null;
            if (data.TryGetProperty("error", out JsonElement errorElement) &&
                errorElement.ValueKind == JsonValueKind.String)
            {
                string? errorStr = errorElement.GetString();
                error = errorStr switch
                {
                    "authentication_failed" => AssistantMessageError.AuthenticationFailed,
                    "billing_error" => AssistantMessageError.BillingError,
                    "rate_limit" => AssistantMessageError.RateLimit,
                    "invalid_request" => AssistantMessageError.InvalidRequest,
                    "server_error" => AssistantMessageError.ServerError,
                    _ => AssistantMessageError.Unknown
                };
            }

            return new AssistantMessage
            {
                Content = contentBlocks,
                Model = model,
                ParentToolUseId = data.TryGetProperty("parent_tool_use_id", out JsonElement pid)
                    ? pid.GetString()
                    : null,
                Uuid = ReadUuid(data),
                Error = error,
                ThinkingDisplay = ReadThinkingDisplay(data),
                Usage = message.TryGetProperty("usage", out JsonElement usage) ? usage.Clone() : null
            };
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException)
        {
            throw new MessageParseException($"Missing required field in assistant message: {ex.Message}", data);
        }
    }

    private static SystemMessage ParseSystemMessage(JsonElement data)
    {
        try
        {
            return new SystemMessage
            {
                Subtype = data.GetProperty("subtype").GetString()!,
                Data = data.Clone()
            };
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException)
        {
            throw new MessageParseException($"Missing required field in system message: {ex.Message}", data);
        }
    }

    private static ResultMessage ParseResultMessage(JsonElement data)
    {
        try
        {
            return new ResultMessage
            {
                Subtype = data.GetProperty("subtype").GetString()!,
                DurationMs = data.GetProperty("duration_ms").GetInt32(),
                DurationApiMs = data.GetProperty("duration_api_ms").GetInt32(),
                IsError = data.GetProperty("is_error").GetBoolean(),
                NumTurns = data.GetProperty("num_turns").GetInt32(),
                SessionId = data.GetProperty("session_id").GetString()!,
                TotalCostUsd = data.TryGetProperty("total_cost_usd", out JsonElement cost) && cost.ValueKind == JsonValueKind.Number
                    ? cost.GetDecimal()
                    : null,
                Usage = data.TryGetProperty("usage", out JsonElement usage) ? usage.Clone() : null,
                Result = data.TryGetProperty("result", out JsonElement result) ? result.GetString() : null,
                StructuredOutput = data.TryGetProperty("structured_output", out JsonElement so) ? so.Clone() : null,
                Uuid = ReadUuid(data)
            };
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException)
        {
            throw new MessageParseException($"Missing required field in result message: {ex.Message}", data);
        }
    }

    private static StreamEvent ParseStreamEvent(JsonElement data)
    {
        try
        {
            return new StreamEvent
            {
                Uuid = data.GetProperty("uuid").GetString()!,
                SessionId = data.GetProperty("session_id").GetString()!,
                Event = data.GetProperty("event").Clone(),
                ParentToolUseId = data.TryGetProperty("parent_tool_use_id", out JsonElement pid)
                    ? pid.GetString()
                    : null,
                ThinkingDisplay = ReadThinkingDisplay(data)
            };
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException)
        {
            throw new MessageParseException($"Missing required field in stream_event message: {ex.Message}", data);
        }
    }

    private static RateLimitEvent ParseRateLimitEvent(JsonElement data)
    {
        try
        {
            JsonElement rateLimitInfo = data.GetProperty("rate_limit_info");

            return new RateLimitEvent
            {
                RateLimitInfo = new RateLimitInfo
                {
                    Status = rateLimitInfo.GetProperty("status").GetString()!,
                    ResetsAt = rateLimitInfo.TryGetProperty("resetsAt", out JsonElement resetsAt) && resetsAt.ValueKind == JsonValueKind.Number
                        ? resetsAt.GetInt64()
                        : null,
                    Utilization = rateLimitInfo.TryGetProperty("utilization", out JsonElement utilization) && utilization.ValueKind == JsonValueKind.Number
                        ? utilization.GetDouble()
                        : null
                },
                Uuid = ReadUuid(data),
                SessionId = data.TryGetProperty("session_id", out JsonElement sessionId) ? sessionId.GetString() : null
            };
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException)
        {
            throw new MessageParseException($"Missing required field in rate_limit_event message: {ex.Message}", data);
        }
    }
}
