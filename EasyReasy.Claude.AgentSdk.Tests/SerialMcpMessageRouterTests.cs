using EasyReasy.Claude.AgentSdk.Internal;
using EasyReasy.Claude.AgentSdk.Mcp;
using System.Text.Json;
using Xunit;

namespace EasyReasy.Claude.AgentSdk.Tests;

/// <summary>
/// Tests for <see cref="SerialMcpMessageRouter"/>, the gate that hands a server the CLI's messages one at a time.
/// A call still waiting for the gate has not reached the router, and nothing here depends on timing.
/// </summary>
public class SerialMcpMessageRouterTests
{
    private static readonly JsonElement Message = JsonSerializer.SerializeToElement(new { jsonrpc = "2.0", id = 1, method = "ping" });

    [Fact]
    public async Task SecondCall_ReachesTheRouterOnlyOnceTheFirstHasFinished()
    {
        ScriptedRouter inner = new ScriptedRouter();
        SerialMcpMessageRouter gate = new SerialMcpMessageRouter(inner);

        Task<JsonElement?> first = gate.RouteAsync(Message, CancellationToken.None);
        Task<JsonElement?> second = gate.RouteAsync(Message, CancellationToken.None);

        Assert.Equal(1, inner.Calls);
        inner.Finish(0);
        await first;
        await inner.Started(1);
        inner.Finish(1);
        await second;
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task CallThatThrows_ReleasesTheGate()
    {
        ScriptedRouter inner = new ScriptedRouter();
        SerialMcpMessageRouter gate = new SerialMcpMessageRouter(inner);

        Task<JsonElement?> first = gate.RouteAsync(Message, CancellationToken.None);
        inner.Fail(0, new InvalidOperationException("boom"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => first);

        Task<JsonElement?> second = gate.RouteAsync(Message, CancellationToken.None);
        Assert.Equal(2, inner.Calls);
        inner.Finish(1);
        await second;
    }

    [Fact]
    public async Task CallCancelledWhileWaiting_ThrowsAndLeavesTheGateToTheOthers()
    {
        ScriptedRouter inner = new ScriptedRouter();
        SerialMcpMessageRouter gate = new SerialMcpMessageRouter(inner);
        using CancellationTokenSource cts = new CancellationTokenSource();

        Task<JsonElement?> first = gate.RouteAsync(Message, CancellationToken.None);
        Task<JsonElement?> waiting = gate.RouteAsync(Message, cts.Token);
        cts.Cancel();
        // Bounded, so a wait that ignores the token fails with a TimeoutException instead of hanging.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(10)));

        inner.Finish(0);
        await first;
        Task<JsonElement?> third = gate.RouteAsync(Message, CancellationToken.None);
        Assert.Equal(2, inner.Calls);
        inner.Finish(1);
        await third;
    }

    [Fact]
    public async Task CancelledCall_ReleasesTheGate_WhateverItsHandlerDoes()
    {
        ScriptedRouter inner = new ScriptedRouter();
        SerialMcpMessageRouter gate = new SerialMcpMessageRouter(inner);
        using CancellationTokenSource cts = new CancellationTokenSource();
        using ManualResetEventSlim release = new ManualResetEventSlim();

        // The first call never finishes, and blocks whoever runs its cancellation callback.
        Task<JsonElement?> first = gate.RouteAsync(Message, cts.Token);
        inner.Token(0).Register(() => release.Wait(TimeSpan.FromSeconds(20)));
        await cts.CancelAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(inner.Token(0).IsCancellationRequested);

        Task<JsonElement?> second = gate.RouteAsync(Message, CancellationToken.None);
        await inner.Started(1);
        Assert.False(inner.Token(1).IsCancellationRequested);
        inner.Finish(1);
        await second;
        release.Set();
    }

    /// <summary>
    /// A router whose calls each wait until the test finishes or fails them, counting how many have begun.
    /// </summary>
    private sealed class ScriptedRouter : IMcpMessageRouter
    {
        private readonly List<TaskCompletionSource<JsonElement?>> _calls = new();
        private readonly List<CancellationToken> _tokens = new();
        private readonly List<TaskCompletionSource> _started = Enumerable.Range(0, 4)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToList();

        public int Calls
        {
            get { lock (_calls) return _calls.Count; }
        }

        public Task<JsonElement?> RouteAsync(JsonElement message, CancellationToken cancellationToken)
        {
            TaskCompletionSource<JsonElement?> call = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
            int index;
            lock (_calls)
            {
                index = _calls.Count;
                _calls.Add(call);
                _tokens.Add(cancellationToken);
            }
            _started[index].TrySetResult();
            return call.Task;
        }

        public CancellationToken Token(int index)
        {
            lock (_calls) return _tokens[index];
        }

        public Task Started(int index) => _started[index].Task.WaitAsync(TimeSpan.FromSeconds(10));

        public void Finish(int index) => Call(index).TrySetResult(null);

        public void Fail(int index, Exception exception) => Call(index).TrySetException(exception);

        private TaskCompletionSource<JsonElement?> Call(int index)
        {
            lock (_calls) return _calls[index];
        }
    }
}
