# Claude Agent SDK for .NET

[![Tests](https://github.com/AdamTovatt/easy-reasy-claude-agent-sdk/actions/workflows/build.yml/badge.svg)](https://github.com/AdamTovatt/easy-reasy-claude-agent-sdk/actions/workflows/build.yml)
[![NuGet](https://img.shields.io/badge/nuget-EasyReasy.Claude.AgentSdk-blue.svg)](https://www.nuget.org/packages/EasyReasy.Claude.AgentSdk)

A modern .NET library for interacting with the Claude Code CLI, providing both a simple one-shot `QueryAsync()` API and a full bidirectional client with control-protocol support.

## Overview

Build .NET applications that leverage the Claude Code CLI — from simple one-shot queries to full multi-turn conversations with tool control, hooks, MCP servers, and custom agents.

## Features

- Simple `Claude.QueryAsync()` API for one-shot requests
- `ClaudeSDKClient` for multi-turn, bidirectional conversations
- Control protocol support (interrupts, modes, dynamic model switching)
- Hook system (PreToolUse, PostToolUse, UserPromptSubmit)
- Tool permission callbacks with allow/deny control
- In-process MCP server support (tools, prompts, resources)
- Cross-platform: Windows, Linux, macOS
- Source-generated JSON models for message types
- Well-tested: a unit test suite plus integration tests (disabled by default)

## Prerequisites

- .NET 8.0 or later
- Claude Code CLI >= 2.0.0 (https://code.claude.com/docs/en/setup)

> The SDK discovers the Claude Code CLI in this order:
> 1. `ClaudeAgentOptions.CliPath` (explicit path)
> 2. `CLAUDE_CLI_PATH` environment variable
> 3. `PATH` search for `claude` (or `claude.cmd` on Windows)

## Quick Start

### One-Shot Query

```csharp
using EasyReasy.Claude.AgentSdk;

await foreach (Message message in Claude.QueryAsync("What is 2+2?"))
{
    if (message is AssistantMessage assistantMessage)
        foreach (ContentBlock block in assistantMessage.Content)
            if (block is TextBlock textBlock)
                Console.Write(textBlock.Text);
}
```

### Multi-Turn Conversation

```csharp
using EasyReasy.Claude.AgentSdk;

await using ClaudeSDKClient client = new ClaudeSDKClient();
await client.ConnectAsync();

await client.QueryAsync("Write a Python hello world");

await foreach (Message message in client.ReceiveResponseAsync())
{
    if (message is AssistantMessage assistantMessage)
        foreach (ContentBlock block in assistantMessage.Content)
            if (block is TextBlock textBlock)
                Console.Write(textBlock.Text);
}
```

### With Options

```csharp
ClaudeAgentOptions options = Claude.Options()
    .SystemPrompt("You are a helpful coding assistant.")
    .MaxTurns(5)
    .Model("claude-sonnet-4-20250514")
    .AcceptEdits()
    .Build();

await foreach (Message message in Claude.QueryAsync("Explain async/await", options))
{
    // handle messages
}
```

## Core Concepts

### Message Types

- `AssistantMessage` - Claude's response with `Content` blocks
- `UserMessage` - User input
- `SystemMessage` - System notifications
- `ResultMessage` - Query completion with cost/duration info

### Content Blocks

- `TextBlock` - Text content
- `ThinkingBlock` - Extended thinking (with signature)
- `ToolUseBlock` - Tool invocation
- `ToolResultBlock` - Tool output
- `FallbackBlock` - The requested model refused and another answered (`FromModel`, `ToModel`)
- `UnknownContentBlock` - A block type this SDK does not know yet, with its `Type` and `Raw` JSON (to serialize it, serialize `Raw`, not the block)

### Configuration

`ClaudeAgentOptions` mirrors the Python SDK's options:

| Property | Type | Description |
|----------|------|-------------|
| `SystemPrompt` | `string?` | Replace the default system prompt |
| `AppendSystemPrompt` | `string?` | Append to the default system prompt |
| `MaxTurns` | `int?` | Maximum conversation turns |
| `MaxBudgetUsd` | `decimal?` | Spending limit in USD |
| `Model` | `string?` | Model to use |
| `FallbackModel` | `string?` | Fallback model |
| `PermissionMode` | `PermissionMode?` | Default, AcceptEdits, Plan, BypassPermissions (cannot combine BypassPermissions with CanUseTool) |
| `McpServers` | `object?` | MCP server configurations |
| `CanUseTool` | `CanUseToolCallback?` | Tool permission callback (cannot combine with BypassPermissions) |
| `Hooks` | `IReadOnlyDictionary<...>?` | Event hooks |
| `AllowedTools` | `IReadOnlyList<string>` | Whitelist tools |
| `DisallowedTools` | `IReadOnlyList<string>` | Blacklist tools |
| `Cwd` | `string?` | Working directory |
| `CliPath` | `string?` | Explicit CLI path |

## Advanced Usage

### Tool Permission Callback

> **Warning:** `CanUseTool` cannot be combined with `BypassPermissions()`. Bypass mode causes the CLI to auto-allow all tools without consulting the callback, silently making it ineffective. The builder will throw `InvalidOperationException` if both are set.

```csharp
ClaudeAgentOptions options = Claude.Options()
    .CanUseTool(async (toolName, input, context, cancellationToken) =>
    {
        if (toolName == "Bash" && input.GetProperty("command").GetString()?.Contains("rm") == true)
            return new PermissionResultDeny("Destructive commands not allowed");
        return new PermissionResultAllow();
    })
    .Build();
```

### Hooks

```csharp
ClaudeAgentOptions options = Claude.Options()
    .AllowTools("Bash")
    .Hooks(hooks => hooks
        .PreToolUse("Bash", (input, toolUseId, context, cancellationToken) =>
        {
            Console.WriteLine($"[Hook] Bash: {input}");
            return Task.FromResult(new HookOutput { Continue = true });
        }))
    .Build();
```

### MCP Tools (In-Process)

```csharp
using EasyReasy.Claude.AgentSdk;
using EasyReasy.Claude.AgentSdk.Mcp;

ClaudeAgentOptions options = Claude.Options()
    .McpServers(servers => servers.AddSdk("calculator", sdk => sdk
        .Tool("add", (double left, double right) => left + right, "Add two numbers")))
    .AllowAllTools()
    .Build();
```

The input schema is inferred from the delegate, and every call is checked against the same rule before the tool runs. A tool takes separate parameters, or a single class, record or dictionary that the whole arguments object binds to:

```csharp
using System.ComponentModel;

enum Priority { Low, High }

record CreateTask(
    [Description("What to do")] string Title,
    [Description("Left out: nobody")] string? Assignee,
    List<string> Labels,
    Priority Priority = Priority.Low);

sdk.Tool("create_task", (CreateTask task) => $"Created {task.Title}", "Create a task");
```

The rule is the same for separate parameters, for the members of a class or record, and for whatever is nested in them, in lists and in dictionaries:

| Declared as | Left out | Explicit null |
|---|---|---|
| Non-nullable, no default (`string Title`, `int Count`) | Refused | Refused |
| Non-nullable with a default (`Priority Priority = Priority.Low`) | The default | The default |
| Nullable (`string? Assignee`) | The default, or null | Null |
| C# `required` or `[JsonRequired]` | Refused | Null if nullable, otherwise refused |
| `[Required]` | Refused | Refused |

- **Required:** what is refused when left out is what the schema lists as `required`.
- **Refusals:** the tool isn't run, and the result is an error naming every missing or null argument by its path, such as `Missing required argument 'items[1].name'. Argument 'title' must not be null.` Values of the wrong type are reported one at a time, once nothing is missing or null.
- **Defaults:** a default is a parameter's default value, or what a property of a new instance holds (`int Limit { get; set; } = 10`). To read those, each class, nested ones included, may be created once when the tool is registered, with nothing given to its constructor's parameters. An initializer that sets the type's own default (`bool Force { get; set; } = false`) can't be told from none: mark it `[DefaultValue(false)]`, or make it nullable, to make it optional. A constructor or getter that throws then doesn't stop the registration: the defaults it hides are not seen, so those properties are required unless marked the same way. A `record struct` is created without its constructor, so the defaults of its constructor parameters don't count.
- **Nullable annotations:** in code compiled without them, a reference type counts as non-nullable. A member typed as an unconstrained `T` (`Page<T>.First`) counts as nullable when `T` is a reference type, since `Page<string>` and `Page<string?>` are the same type at run time.
- **Members:** only those the serializer sets are arguments. A computed or `[JsonIgnore]` property is not. Neither is a privately set one, unless a constructor parameter fills it or it has `[JsonInclude]`.
- **Enums:** described by their names, and bound from a name in any casing or from a number. An enum with a `[JsonConverter]`, on the enum or on the member, is bound by it and described by the values it writes. If it can't write, the values are left open. In a tool's result, an enum returned directly is written as its name, one inside a returned object as its number.
- **Descriptions:** `[Description]` on a parameter or a member describes it in the schema, ahead of a `[Description]` on its type. On the single parameter that takes the whole arguments object, it describes the whole schema.
- **Converters:** what a type or member with its own `[JsonConverter]` accepts is up to the converter, so apart from an enum's values the schema leaves it open. Say what it takes in a `[Description]`. It is checked for being there, but not inside, and a converter with `HandleNull` is given an explicit null rather than having it refused. As a tool's only parameter, such a type, unless it is an enum, receives the whole arguments object, so its converter must read an object. Make one that reads a string a member of a record instead.

Nested types are written out inline, and a dictionary is an object whose values follow its value type. A type that refers back to itself, directly or through other types, collections or dictionaries, is described once under `$defs` and referenced with `$ref` wherever it appears.

### Serving SDK Tools Over Your Own Transport

`McpMessageRouter` answers MCP JSON-RPC messages for an `McpSdkServerConfig`, so the same tools can be served to another MCP client, for example over a loopback HTTP endpoint. The SDK serves its in-process servers to the Claude CLI through the same router.

```csharp
using System.Text.Json;
using EasyReasy.Claude.AgentSdk;
using EasyReasy.Claude.AgentSdk.Mcp;

McpSdkServerConfig config = McpServers.SdkServer("calculator", sdk => sdk
    .Tool("add", (double left, double right) => left + right, "Add two numbers"));

IMcpMessageRouter router = new McpMessageRouter(config);

// In your HTTP handler, once the body has parsed as JSON:
JsonElement? reply = await router.RouteAsync(message, cancellationToken);
// reply == null: nothing is owed (a notification, or a batch of them); answer 202 Accepted.
// Otherwise: answer 200 with reply.Value.GetRawText().
```

- **Messages:** a request, a notification or a batch. A batch is answered with an array of the replies it is owed, an invalid element getting its own -32600. An empty batch is answered with one -32600 error, not an array.
- **`initialize`:** echoes the client's `protocolVersion` when it is supported (2024-11-05, 2025-03-26, 2025-06-18), otherwise answers the latest. It advertises `tools`, `prompts` or `resources` only when that kind's list handler is set.
- **`ping`:** answers `{}`.
- **Notifications:** never answered, and never passed to a handler.
- **Errors:** a malformed message gets -32600, an unknown method gets -32601, as does `tools/call`, `prompts/get` or `resources/read` when its handler is missing (a list method without its handler answers an empty list), unusable params get -32602, and a handler that throws gets -32603 with the exception's message. A body that is not JSON is the transport's to answer with -32700, since the router takes parsed JSON.
- **Concurrency:** the router takes no lock. Concurrent calls, and the requests in a batch, run concurrently, so handlers must be safe to call in parallel, or the host must make its calls one at a time. The SDK does the latter for the Claude CLI: each in-process server gets the CLI's messages one at a time. A call the CLI cancels, as it does when a turn is interrupted, makes way for the next one at once, so its handler may still be finishing while the next runs.
- **Cancellation:** the token reaches the handlers. When it is cancelled, the `OperationCanceledException` propagates out of `RouteAsync`.

### Custom Agents

```csharp
ClaudeAgentOptions options = Claude.Options()
    .Agents(agents => agents
        .Add("reviewer", "Reviews code", "You are a code reviewer.", "Read", "Grep")
        .Add("writer", "Writes code", "You are a clean coder.", tools: ["Read", "Write"]))
    .Build();
```

### Sandbox Configuration

```csharp
ClaudeAgentOptions options = Claude.Options()
    .Sandbox(sandbox => sandbox
        .Enable()
        .AutoAllowBash()
        .ExcludeCommands("rm", "sudo")
        .Network(network => network.AllowLocalBinding()))
    .Build();
```

### Control Request Errors

Control methods (`InterruptAsync`, `SetPermissionModeAsync`, `SetModelAsync`, `RewindFilesAsync`, `BackgroundTasksAsync`) tell their failures apart by type. So does connecting (`ConnectAsync`, and `Claude.QueryAsync` when it uses the control protocol), which sends an `initialize` request. Both types derive from `ClaudeSDKException`.

```csharp
try
{
    await client.BackgroundTasksAsync();
}
catch (ControlRequestRefusedException ex)
{
    // The CLI answered with an error. ex.CliError is its reason (null if it gave none).
}
catch (ControlRequestTimeoutException ex)
{
    // The CLI never answered within ex.Timeout.
}
```

The control methods wait 60 seconds for an answer. `ConnectAsync` waits 60 seconds, or longer if `CLAUDE_CODE_STREAM_CLOSE_TIMEOUT` (milliseconds) is set higher; `Claude.QueryAsync` always waits 60 seconds.

Cancelling your own `CancellationToken` throws `OperationCanceledException`, not a timeout. If the CLI goes away while a request is pending, the request fails at once with the transport's exception or a `CliConnectionException`.

## Installation

### NuGet Package (Coming Soon)

```bash
dotnet add package EasyReasy.Claude.AgentSdk
```

### From Source

```bash
git clone https://github.com/anthropics/claude-agent-sdk-dotnet.git
cd claude-agent-sdk-dotnet
dotnet build
```

## Status & Parity

- **Version:** See the [NuGet package](https://www.nuget.org/packages/EasyReasy.Claude.AgentSdk)
- **Status:** Preview (API and behavior may change)
- **Parity:** Designed to match the Python Claude Agent SDK API, behavior, and ergonomics
- **Tests:** A unit test suite plus integration tests (disabled by default)

> **Canonical rule:** The Python `claude-agent-sdk` is the canonical reference. This .NET port tracks its behavior and API.

### Parity Notes

- `BackgroundTasksAsync` (the `background_tasks` control request, moving in-flight foreground tasks to the background — the Ctrl+B equivalent) has no counterpart in the canonical Python `claude-agent-sdk`. It is a .NET-side addition that extends beyond the reference surface.
- `McpMessageRouter` is a .NET-side addition: it makes public the routing the SDK uses for its in-process MCP servers, so a host can serve them over its own transport.

- When the CLI cancels an in-process tool call (MCP `notifications/cancelled`) or a hook or permission callback (`control_cancel_request`), for example because the turn was interrupted, the `CancellationToken` that call was given is cancelled. A tool or callback that can take long should honour it. The SDK stops waiting for a cancelled tool either way, so the calls after it are not held up.

### Known Limitations

- Teardown (`DisconnectAsync`/`DisposeAsync`) is time-bounded so a hung CLI can never wedge shutdown. If the CLI does not exit within a short grace period after stdin is closed, its process tree is force-killed, which may cut short a slow-persisting session.

### Running Integration Tests

Integration tests require a working Claude Code CLI and are disabled by default.

> Enable them with: `CLAUDE_AGENT_SDK_RUN_INTEGRATION_TESTS=1 dotnet test`

## Related Projects

| Project | Language | Description |
|---------|----------|-------------|
| [claude-agent-sdk-python](https://github.com/anthropics/claude-agent-sdk-python) | Python | Official Python SDK (canonical reference) |
| [claude-agent-sdk-cpp](https://github.com/0xeb/claude-agent-sdk-cpp) | C++ | C++ port with full feature parity |

## Disclaimer

This is an independent, unofficial port and is not affiliated with or endorsed by Anthropic, PBC.

This repository is originally based on the MIT licensed work by Elias Bachaalany.
See original repository here if interested:
https://github.com/0xeb/claude-agent-sdk-dotnet

This repository has now diverged quite a bit.

## License

Licensed under the MIT License. See `LICENSE` for details.

This is a .NET port of [claude-agent-sdk-python](https://github.com/anthropics/claude-agent-sdk-python) by Anthropic, PBC.
After porting this library from Python it has also slightly evolved so it might not be a 100% match.

Start building Claude-powered .NET applications today!
