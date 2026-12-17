namespace Vision.Core.Tests;

/// <summary>Ported from CompactionBudgetTests in ModelRequestsTests.swift: a long run keeps compacting for as long as each
/// compaction makes room (back under the trigger, or a tenth of the window freed), stops after two in a row that don't, and on
/// a small window one tool result keeps only its share.</summary>
public sealed class CompactionBudgetTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-budget");

    public void Dispose() => _root.Dispose();

    [Fact]
    public void TheBudgetStopsOnlyAfterTwoCompactionsInARowThatDidntMakeRoom()
    {
        var budget = new CompactionBudget(20);
        for (var i = 0; i < 10; i++)
        {
            Assert.True(budget.Allowed);
            budget.Record(madeRoom: true);
            budget.Answered();
        }
        Assert.Equal(10, budget.Done); // well past the old fixed four, while each one makes room
        budget.Record(madeRoom: false);
        Assert.True(budget.Allowed); // one that didn't make room is forgiven
        budget.Record(madeRoom: true);
        budget.Record(madeRoom: false);
        budget.Record(madeRoom: false);
        Assert.False(budget.Allowed); // two in a row that didn't: stop
        // The ceiling still holds.
        var capped = new CompactionBudget(1);
        capped.Record(madeRoom: true);
        Assert.False(capped.Allowed);
        Assert.False(new CompactionBudget(0).Allowed);
        Assert.Equal(20, CompactionBudget.CeilingFor(100));
        Assert.Equal(4, CompactionBudget.CeilingFor(10));
    }

    [Fact]
    public void FreeingATenthOfTheWindowCountsAsMakingRoom()
    {
        Assert.True(CompactionBudget.MadeRoom(8_000, 9_000, 5_999)); // back under the trigger (6,000)
        Assert.True(CompactionBudget.MadeRoom(8_000, 7_600, 6_800)); // above it, but a tenth of the window freed
        Assert.False(CompactionBudget.MadeRoom(8_000, 7_000, 6_500)); // too little freed
        Assert.False(CompactionBudget.MadeRoom(8_000, 12_000, 9_000)); // still over the window
        Assert.True(CompactionBudget.MadeRoom(null, 1, 1)); // no window: always
    }

    [Fact]
    public void ToolResultsTakeOnlyTheirShareOfASmallWindow()
    {
        var none = ToolResultBudget.For(null);
        Assert.Equal(40_000, none.Head + none.Tail);
        var big = ToolResultBudget.For(1_000_000);
        Assert.Equal(40_000, big.Head + big.Tail);
        var small = ToolResultBudget.For(32_768);
        Assert.Equal((int)(32_768 * 4 * 0.12), small.Head + small.Tail);
        Assert.Equal(15_728, small.Head + small.Tail);
        Assert.True(small.Head > small.Tail, "more of the start than the end");
        var tiny = ToolResultBudget.For(2_000);
        Assert.Equal(6_000, tiny.Head + tiny.Tail);
    }

    [Fact]
    public void MiddleOutKeepsTheStartAndTheEnd()
    {
        Assert.Equal("short", TextUtil.MiddleOut("short", 3, 3));
        Assert.Equal("ab\n… [6 characters omitted here — ask for a narrower range to see it] …\nyz", TextUtil.MiddleOut("abcdefghyz", 2, 2));
        // A surrogate pair is never split.
        var cut = TextUtil.MiddleOut("a😀bcdefgh😀z", 2, 2);
        Assert.StartsWith("a\n", cut);
        Assert.EndsWith("\nz", cut);
    }

    /// <summary>A run of <paramref name="steps"/> calls to echo, each with <paramref name="size"/> characters, then "all done",
    /// on an 8,000-token window. Returns the result and how many times the compaction hook was asked.</summary>
    private async Task<(RunResult Result, int Compactions)> RunAsync(int steps, Func<IReadOnlyList<LlmMessage>, IReadOnlyList<LlmMessage>> hook,
                                                                    int size = 6_000, string systemPrompt = "system")
    {
        var args = $$"""{"text":"{{new string('x', size)}}"}""";
        var turns = Enumerable.Range(1, steps).Select(n => Turn.Calling(new ToolCall($"c{n}", EchoTool.ToolName, args))).Append(new Turn("all done"));
        var asked = 0;
        var engine = new Engine(new ScriptedClient(turns), new ToolRegistry([new EchoTool()]), systemPrompt,
            new EngineConfig("m")
            {
                MaxIterations = steps + 2, ToolTimeout = TimeSpan.FromSeconds(5), ContextWindow = 8_000,
                // The same call over and over is the point here, not a stall.
                StallNudgeAt = 0, StallStopAt = 0,
            },
            _root.Path, new PermissionPolicy(PermissionPreset.WorkspaceWrite, _root.Path), Gates.Allow)
        {
            Compactor = (_, messages, _) =>
            {
                Interlocked.Increment(ref asked);
                return Task.FromResult(hook(messages));
            },
        };
        var result = await engine.RunAsync([], "go");
        return (result, asked);
    }

    [Fact]
    public async Task ALongRunOnASmallWindowKeepsCompactingWhileItHelps()
    {
        // Each compaction folds everything but the last step into a short summary: it makes room every time.
        var (result, compactions) = await RunAsync(40, messages => [LlmMessage.SystemText("SUMMARY"), .. messages.TakeLast(2)]);
        Assert.Equal("all done", result.FinalText);
        Assert.True(compactions > 4, $"the old fixed limit of four would have run out mid-task ({compactions})");
        Assert.True(compactions <= CompactionBudget.CeilingFor(42), $"{compactions}");
    }

    [Fact]
    public async Task CompactionThatCantMakeRoomStopsAfterTwoTries()
    {
        // A "summary" as big as what it replaced: it shortens the list but never gets under the trigger.
        var (result, compactions) = await RunAsync(20, messages =>
            [LlmMessage.SystemText("SUMMARY " + new string('s', 30_000)), .. messages.TakeLast(2)]);
        Assert.Equal("all done", result.FinalText);
        Assert.Equal(2, compactions); // two fruitless compactions, then no more summariser calls
    }

    [Fact]
    public async Task CompactionThatFreesALotKeepsGoingEvenAboveTheTrigger()
    {
        // A system prompt that alone sits near the trigger (a big tool list on a small window): no compaction gets back under
        // it, but each one frees a good share of the window and buys more steps.
        var (result, compactions) = await RunAsync(30, messages => [LlmMessage.SystemText("SUMMARY"), .. messages.TakeLast(2)],
            size: 2_000, systemPrompt: new string('p', 22_000));
        Assert.Equal("all done", result.FinalText);
        Assert.True(compactions >= CompactionBudget.CeilingFor(32), $"compactions that free room are not fruitless: only the ceiling stops them ({compactions})");
    }
}
