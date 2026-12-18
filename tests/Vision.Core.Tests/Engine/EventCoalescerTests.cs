namespace Vision.Core.Tests;

/// <summary>Streamed text reaches the screen about 30 times a second in one ordered batch (ported from the Mac's
/// ResponsivenessTests: EventCoalescer).</summary>
public sealed class EventCoalescerTests
{
    private sealed class Clock
    {
        public DateTimeOffset Now { get; private set; } = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        public void Advance(TimeSpan by) => Now += by;
    }

    private static List<string> Texts(IEnumerable<EngineEvent> events) => events.Select(e => e switch
    {
        EngineEvent.TextDelta t => "text:" + t.Text,
        EngineEvent.ReasoningDelta r => "reasoning:" + r.Text,
        EngineEvent.ToolStarted s => "tool:" + s.Id,
        _ => "other",
    }).ToList();

    [Fact]
    public void AdjacentChunksOfTheSameKindAreGluedAndOrderIsKept()
    {
        var events = EngineEventCoalescing.Create();
        events.Push(new EngineEvent.ReasoningDelta("thinking "));
        events.Push(new EngineEvent.ReasoningDelta("hard"));
        events.Push(new EngineEvent.TextDelta("Hel"));
        events.Push(new EngineEvent.TextDelta("lo"));
        events.Push(new EngineEvent.ToolStarted("t1", "read_file", "a.cs"));
        events.Push(new EngineEvent.TextDelta("after"));
        Assert.Equal(["reasoning:thinking hard", "text:Hello", "tool:t1", "text:after"], Texts(events.Drain()));
        Assert.True(events.IsEmpty);
    }

    [Fact]
    public void OnlyOneDeliveryIsScheduledAtATime()
    {
        var events = EngineEventCoalescing.Create();
        Assert.NotNull(events.Push(new EngineEvent.TextDelta("a")));
        Assert.Null(events.Push(new EngineEvent.TextDelta("b")));
        Assert.Null(events.Push(new EngineEvent.ToolStarted("t", "n", "")));
        events.Drain();
        Assert.NotNull(events.Push(new EngineEvent.TextDelta("c"))); // after a delivery the next event schedules one again
    }

    [Fact]
    public void StreamedChunksWaitOutTheIntervalAndOtherEventsDoNot()
    {
        var clock = new Clock();
        var events = EngineEventCoalescing.Create(TimeSpan.FromMilliseconds(100), () => clock.Now);
        // Nothing delivered yet: the first chunk goes out at once.
        Assert.Equal(TimeSpan.Zero, events.Push(new EngineEvent.TextDelta("a")));
        events.Drain();
        clock.Advance(TimeSpan.FromMilliseconds(30));
        var wait = events.Push(new EngineEvent.TextDelta("b"));
        Assert.NotNull(wait);
        // A chunk right after a delivery waits out the interval.
        Assert.Equal(70, wait!.Value.TotalMilliseconds, 3);
        events.Drain();
        clock.Advance(TimeSpan.FromMilliseconds(10));
        // A tool starting is shown without waiting.
        Assert.Equal(TimeSpan.Zero, events.Push(new EngineEvent.ToolStarted("t", "n", "")));
    }

    [Fact]
    public void TwoChunkDeliveriesAreAtLeastTheIntervalApart()
    {
        var clock = new Clock();
        var events = EngineEventCoalescing.Create(TimeSpan.FromMilliseconds(100), () => clock.Now);
        var delivered = new List<DateTimeOffset>();
        for (var i = 0; i < 40; i++)
        {
            if (events.Push(new EngineEvent.TextDelta("x")) is { } wait)
            {
                clock.Advance(wait);
                events.Drain();
                delivered.Add(clock.Now);
            }
            clock.Advance(TimeSpan.FromMilliseconds(7));
        }
        Assert.True(delivered.Count >= 2);
        for (var i = 1; i < delivered.Count; i++)
            Assert.True(delivered[i] - delivered[i - 1] >= TimeSpan.FromMilliseconds(100), $"delivery {i} came {(delivered[i] - delivered[i - 1]).TotalMilliseconds} ms after the one before");
    }

    [Fact]
    public void OnlyChunksMerge()
    {
        Assert.Null(EngineEventCoalescing.Merged(new EngineEvent.TextDelta("a"), new EngineEvent.ReasoningDelta("b")));
        Assert.Null(EngineEventCoalescing.Merged(new EngineEvent.Finished(null), new EngineEvent.TextDelta("b")));
        Assert.True(EngineEventCoalescing.IsStreamedChunk(new EngineEvent.TextDelta("x")));
        Assert.True(EngineEventCoalescing.IsStreamedChunk(new EngineEvent.ReasoningDelta("x")));
        Assert.False(EngineEventCoalescing.IsStreamedChunk(new EngineEvent.Finished(null)));
        Assert.Equal(TimeSpan.FromSeconds(1.0 / 30), EngineEventCoalescing.StreamInterval);
    }

    [Fact]
    public async Task ChunksPushedFromAnotherThreadAllArriveInOrder()
    {
        var events = EngineEventCoalescing.Create(TimeSpan.Zero);
        var received = new System.Text.StringBuilder();
        var writer = Task.Run(() =>
        {
            for (var i = 0; i < 2_000; i++) events.Push(new EngineEvent.TextDelta((i % 10).ToString()));
        });
        while (!writer.IsCompleted || !events.IsEmpty)
            foreach (var e in events.Drain()) received.Append(((EngineEvent.TextDelta)e).Text);
        await writer;
        foreach (var e in events.Drain()) received.Append(((EngineEvent.TextDelta)e).Text);
        Assert.Equal(string.Concat(Enumerable.Range(0, 2_000).Select(i => (i % 10).ToString())), received.ToString());
    }
}
