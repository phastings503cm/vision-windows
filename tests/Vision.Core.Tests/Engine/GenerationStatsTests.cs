using System.Globalization;
using System.Text.Json.Nodes;

namespace Vision.Core.Tests;

/// <summary>A turn's footer (Vision for macOS's GenerationStats): output tokens, decode speed, time to first token and duration —
/// measured in the engine's stream, shown under the last reply, and kept with it in the chat's log.</summary>
public sealed class GenerationStatsTests : IDisposable
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly DateTimeOffset T0 = new(2026, 12, 15, 14, 41, 0, TimeSpan.Zero);
    private readonly TempDirectory _root = new("vision-genstats");

    public void Dispose() => _root.Dispose();

    private static DateTimeOffset At(double seconds) => T0.AddSeconds(seconds);

    [Fact]
    public void TheFooterLineReadsLikeTheMacs()
    {
        var stats = new GenerationStats(1234, true, 48.21, 0.84, 26.0);
        Assert.Equal("1,234 tokens · 48.2 tok/s · first token 0.8s · 26.0s", stats.Summary(Invariant));
        // Estimated counts are marked, one token is singular, and figures that weren't measured are left out.
        Assert.Equal("~1 token · 3.0s", new GenerationStats(1, false, null, null, 3).Summary(Invariant));
    }

    [Fact]
    public void TheTooltipSaysWhatEachFigureMeans()
    {
        var reported = new GenerationStats(412, true, 38.2, 0.8, 12.4).Explanation(Invariant);
        Assert.Equal("412 output tokens (reported by the server)\n" +
                     "38.2 tokens a second while generating (first streamed token to the end of each reply)\n" +
                     "0.8s until the first token arrived\n" +
                     "12.4s for the whole turn, tools included", reported);
        Assert.Contains("(estimated from the text — the server didn't report usage)",
            new GenerationStats(10, false, null, null, 1).Explanation(Invariant), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0.84, "0.8s")]
    [InlineData(12.44, "12.4s")]
    [InlineData(59.9, "59.9s")]
    [InlineData(125, "2m 05s")]
    [InlineData(-3, "0.0s")]
    public void SecondsReadShortThenInMinutes(double value, string expected) =>
        Assert.Equal(expected, GenerationStats.Seconds(value, Invariant));

    [Fact]
    public void TheMeterTimesDecodingOnlyNotTheToolsBetweenCalls()
    {
        var meter = new GenerationMeter(At(0));
        // Call 1: the first token after 0.5s, 101 reported tokens streamed over 2s.
        meter.CallStarted(At(0));
        meter.Streamed("Hel", At(0.5));
        meter.Streamed("lo", At(1.5));
        meter.CallFinished(new LlmUsage(500, 101), at: At(2.5));
        // Tools run for 10s; call 2: 51 reported tokens over 1s.
        meter.CallStarted(At(12.5));
        meter.Streamed("Done", At(13));
        meter.CallFinished(new LlmUsage(800, 51), at: At(14));

        var stats = meter.Stats(At(15))!;
        Assert.Equal(152, stats.OutputTokens);
        Assert.True(stats.TokensReported);
        // (100 + 50) tokens after each first one, over 2s + 1s of streaming: the 10s of tools don't count.
        Assert.Equal(50.0, stats.TokensPerSecond!.Value, 3);
        Assert.Equal(0.5, stats.TimeToFirstToken!.Value, 3);
        Assert.Equal(15.0, stats.Duration, 3);
    }

    [Fact]
    public void WithoutUsageTheCountIsEstimatedFromTheTextAndToolArguments()
    {
        var meter = new GenerationMeter(At(0));
        meter.CallStarted(At(0));
        meter.Streamed(new string('x', 40), At(1));
        meter.CallFinished(null, extraCharacters: 40, at: At(2));

        var stats = meter.Stats(At(2))!;
        Assert.Equal(20, stats.OutputTokens); // 80 characters, about four a token
        Assert.False(stats.TokensReported);
        Assert.Equal("~20 tokens", stats.Summary(Invariant).Split(" · ")[0]);
    }

    [Fact]
    public void AFailedAttemptDoesNotCountAndAnAnswerThatArrivedWholeHasNoRate()
    {
        var meter = new GenerationMeter(At(0));
        Assert.Null(meter.Stats(At(1))); // no call finished yet

        meter.CallStarted(At(0));
        meter.Streamed("partial reply that was cut off", At(0.2));
        meter.CallFailed();
        // The retry: everything at once (no stretch to measure a speed over).
        meter.CallStarted(At(5));
        meter.Streamed("whole answer", At(7));
        meter.CallFinished(new LlmUsage(10, 30), at: At(7));

        var stats = meter.Stats(At(8))!;
        Assert.Equal(30, stats.OutputTokens);
        Assert.Null(stats.TokensPerSecond);
        Assert.Equal(2.0, stats.TimeToFirstToken!.Value, 3); // the retry's own wait, not the failed attempt's
    }

    [Fact]
    public async Task TheEngineReturnsTheStatsAndSendsThemWithFinished()
    {
        var call = new ToolCall("c1", EchoTool.ToolName, """{"text":"ping"}""");
        var client = new ScriptedClient(new Turn("checking", [call], new LlmUsage(100, 12)), new Turn("all done", Usage: new LlmUsage(150, 7)));
        var engine = new Engine(client, new ToolRegistry([new EchoTool()]), "system",
            new EngineConfig("test") { MaxIterations = 5, ToolTimeout = TimeSpan.FromSeconds(5) },
            _root.Path, new PermissionPolicy(PermissionPreset.WorkspaceWrite, _root.Path), Gates.Allow);
        var events = new EventRecorder();

        var result = await engine.RunAsync([], "go", sink: events.Record);

        var stats = Assert.IsType<GenerationStats>(result.Generation);
        Assert.Equal(19, stats.OutputTokens);
        Assert.True(stats.TokensReported);
        Assert.NotNull(stats.TimeToFirstToken);
        Assert.True(stats.Duration >= 0);
        Assert.Equal(19, Assert.IsType<EngineEvent.Finished>(events.Events[^1]).Stats?.OutputTokens);
    }

    [Fact]
    public void TheStatsAreKeptWithTheReplyInTheLogAsTheMacWritesThem()
    {
        var log = new ConversationLog(_root.Path);
        log.Upsert("s1", null, "Chat", null);
        log.RecordItem("s1", "user", "hi");
        log.RecordItem("s1", "assistant", "first");
        log.RecordItem("s1", "assistant", "second");
        log.SetLastStats("s1", new GenerationStats(412, false, 38.25, 0.8, 12.4));

        var rows = new ConversationLog(_root.Path).LoadItems("s1");
        Assert.Null(rows[1].Stats);
        Assert.Equal(new GenerationStats(412, false, 38.25, 0.8, 12.4), rows[2].Stats);
        var stored = JsonNode.Parse(File.ReadAllText(Path.Combine(_root.Path, "s1.json")))!["items"]![2]!["stats"]!;
        Assert.Equal(412, (int)stored["outputTokens"]!);
        Assert.False((bool)stored["tokensReported"]!);
        Assert.Equal(38.25, (double)stored["tokensPerSecond"]!);
        Assert.Equal(0.8, (double)stored["timeToFirstToken"]!);
        Assert.Equal(12.4, (double)stored["duration"]!);
    }

    [Fact]
    public void ARowFromAMacLogWithoutAMeasuredSpeedReads()
    {
        File.WriteAllText(Path.Combine(_root.Path, "mac.json"), """
            {"session":{"id":"mac","title":"From the Mac","updatedAt":"2026-12-15T14:41:00Z"},
             "items":[{"seq":0,"kind":"assistant","text":"hi","isError":false,"at":"2026-12-15T14:41:00Z",
                       "stats":{"outputTokens":3,"tokensReported":true,"duration":1.5}}]}
            """);
        var stats = new ConversationLog(_root.Path).LoadItems("mac").Single().Stats;
        Assert.Equal(new GenerationStats(3, true, null, null, 1.5), stats);
    }
}
