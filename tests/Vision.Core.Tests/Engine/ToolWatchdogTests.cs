using System.Diagnostics;

namespace Vision.Core.Tests;

/// <summary>Ported from ToolWatchdogTests.swift: the deadline and Stop answer a tool call even when the tool ignores
/// cancellation. In the timing-sensitive collection (which runs on its own), because the abandoned count is shared by the
/// whole process.</summary>
[Collection(TimingSensitive.Name)]
public sealed class ToolWatchdogTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-watchdog");

    public void Dispose() => _root.Dispose();

    private static async Task<bool> WaitUntil(Func<bool> condition, double seconds = 5)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(10);
        }
        return condition();
    }

    /// <summary>Blocks until <see cref="Release"/>, ignoring cancellation: the shape of a tool stuck in a blocking read or
    /// a helper that never answers.</summary>
    private sealed class Gate
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _started;

        public bool HasStarted => Volatile.Read(ref _started) != 0;

        public async Task<ToolResult> Block()
        {
            Volatile.Write(ref _started, 1);
            await _released.Task;
            return "finished late";
        }

        public void Release() => _released.TrySetResult();
    }

    private sealed class StuckTool(Gate gate) : IToolExecutor
    {
        public string Name => "stuck";
        public ToolSpec Spec { get; } = new("stuck", "never returns on its own", """{"type":"object","properties":{}}""");

        public Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken) => gate.Block();
    }

    [Fact]
    public async Task PassesTheToolsResultThrough()
    {
        var result = await ToolWatchdog.RunAsync(_ => Task.FromResult<ToolResult>("done"), TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Equal("done", result.Output);
    }

    [Fact]
    public async Task AnUnboundedLimitDoesNotThrow()
    {
        foreach (var limit in new[] { TimeSpan.MaxValue, Timeout.InfiniteTimeSpan, TimeSpan.FromDays(100) })
        {
            var result = await ToolWatchdog.RunAsync(async token =>
            {
                await Task.Delay(50, token);
                return "done";
            }, limit, CancellationToken.None);
            Assert.Equal("done", result.Output);
        }
    }

    [Fact]
    public void TheTimedOutWordingSurvivesAnyLimit()
    {
        Assert.StartsWith("Error: tool timed out after 300s. It may still be running in the background;",
            ToolWatchdog.TimedOutMessage(TimeSpan.FromSeconds(300)));
        Assert.StartsWith($"Error: tool timed out after {int.MaxValue}s.", ToolWatchdog.TimedOutMessage(TimeSpan.MaxValue));
    }

    [Fact]
    public async Task TimesOutEvenWhenTheToolIgnoresCancellation()
    {
        var gate = new Gate();
        try
        {
            var before = ToolWatchdog.AbandonedCount;
            var clock = Stopwatch.StartNew();
            var result = await ToolWatchdog.RunAsync(_ => gate.Block(), TimeSpan.FromMilliseconds(300), CancellationToken.None);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"the deadline answers without waiting for the tool ({clock.Elapsed})");
            Assert.StartsWith("Error: tool timed out after 0s.", result.Output);
            Assert.Contains("may still be running", result.Output);
            Assert.Equal(before + 1, ToolWatchdog.AbandonedCount);
            gate.Release();
            Assert.True(await WaitUntil(() => ToolWatchdog.AbandonedCount == before), "and uncounted once it finally finishes");
        }
        finally
        {
            gate.Release();
        }
    }

    [Fact]
    public async Task CancellationAnswersAtOnceEvenWhenTheToolIgnoresIt()
    {
        var gate = new Gate();
        try
        {
            var before = ToolWatchdog.AbandonedCount;
            using var cts = new CancellationTokenSource();
            var call = ToolWatchdog.RunAsync(_ => gate.Block(), TimeSpan.FromSeconds(300), cts.Token);
            Assert.True(await WaitUntil(() => gate.HasStarted));
            var clock = Stopwatch.StartNew();
            cts.Cancel();
            var result = await call;
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"Stop doesn't wait for the tool ({clock.Elapsed})");
            Assert.Equal("Error: cancelled by user.", result.Output);
            // Leave the count as it was for the tests after this one.
            gate.Release();
            Assert.True(await WaitUntil(() => ToolWatchdog.AbandonedCount == before));
        }
        finally
        {
            gate.Release();
        }
    }

    [Fact]
    public async Task AWellBehavedToolSeesTheCancellation()
    {
        var tool = new BlockingTool("polite");
        using var cts = new CancellationTokenSource();
        var context = new ToolContext
        {
            Workspace = _root.Path,
            Policy = new PermissionPolicy(PermissionPreset.FullAccess, _root.Path),
            Client = new ScriptedClient(),
            Registry = new ToolRegistry([]),
        };
        var call = ToolWatchdog.RunAsync(token => tool.ExecuteAsync("{}", context, token), TimeSpan.FromSeconds(300), cts.Token);
        await tool.Started.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        Assert.Equal("Error: cancelled by user.", (await call).Output);
        await tool.Cancelled.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AnAlreadyCancelledCallDoesNotStartTheTool()
    {
        var ran = new Gate();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var result = await ToolWatchdog.RunAsync(_ => ran.Block(), TimeSpan.FromSeconds(5), cts.Token);
        Assert.Equal("Error: cancelled by user.", result.Output);
        await Task.Delay(100);
        Assert.False(ran.HasStarted);
    }

    [Fact]
    public async Task AFailingToolIsAnErrorResult()
    {
        var result = await ToolWatchdog.RunAsync(_ => throw new InvalidOperationException("kaput"), TimeSpan.FromSeconds(5),
            CancellationToken.None);
        Assert.Equal("Error: tool failed: kaput", result.Output);
    }

    [Fact]
    public async Task TheEngineReturnsWhenAToolNeverDoes()
    {
        var gate = new Gate();
        try
        {
            var before = ToolWatchdog.AbandonedCount;
            var client = new ScriptedClient(Turn.Calling(new ToolCall("c", "stuck", "{}")), new Turn("done"));
            var engine = new Engine(client, new ToolRegistry([new StuckTool(gate)]), "s",
                new EngineConfig("m") { MaxIterations = 3, ToolTimeout = TimeSpan.FromSeconds(1) },
                _root.Path, new PermissionPolicy(PermissionPreset.FullAccess, _root.Path), Gates.Allow);
            var clock = Stopwatch.StartNew();
            var result = await engine.RunAsync([], "go");
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
            var outputs = result.Messages.Where(m => m.Role == MessageRole.Tool).Select(m => m.Content ?? "").ToList();
            var only = Assert.Single(outputs);
            Assert.StartsWith("Error: tool timed out after 1s.", only);
            gate.Release();
            Assert.True(await WaitUntil(() => ToolWatchdog.AbandonedCount == before));
        }
        finally
        {
            gate.Release();
        }
    }
}
