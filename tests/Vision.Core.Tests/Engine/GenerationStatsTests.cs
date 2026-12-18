using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vision.Core.Tests;

/// <summary>Ported from ChatMetaTests.swift: the footer under a turn's last answer — the meter that times a run's model calls,
/// the stats' words, and the engine reporting them on its result.</summary>
public sealed class GenerationStatsTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-meta-engine");

    public void Dispose() => _root.Dispose();

    /// <summary>Run <paramref name="body"/> with <paramref name="name"/> as the current culture (the token count is grouped the
    /// user's way).</summary>
    private static void InCulture(string name, Action body)
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo(name);
        try
        {
            body();
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1_000);

    private static DateTimeOffset At(double seconds) => T0.AddSeconds(seconds);

    [Fact]
    public void RateUsesReportedTokensOverTheStreamedStretch()
    {
        var meter = new GenerationMeter(T0);
        meter.CallStarted(At(0.5));
        meter.Streamed("Hello", At(1.5)); // first token 1s after the request
        meter.Streamed(" world", At(2.5));
        meter.CallFinished(new LlmUsage(100, 41), 0, At(3.5));
        var stats = meter.Stats(At(4))!;
        Assert.Equal(41, stats.OutputTokens);
        Assert.True(stats.TokensReported);
        Assert.Equal(1, stats.TimeToFirstToken!.Value, 3);
        // 40 tokens after the first, over the 2 seconds from first token to the end of the stream.
        Assert.Equal(20, stats.TokensPerSecond!.Value, 3);
        Assert.Equal(4, stats.Duration, 3);
    }

    [Fact]
    public void ToolTimeBetweenCallsDoesNotCountAndUnstreamedCallsSkipTheRate()
    {
        var t0 = DateTimeOffset.FromUnixTimeSeconds(0);
        var meter = new GenerationMeter(t0);
        // A call that only asked for a tool: nothing streamed.
        meter.CallStarted(t0);
        meter.CallFinished(new LlmUsage(10, 30), 0, t0.AddSeconds(1));
        // Ten seconds of tool work, then the answer.
        meter.CallStarted(t0.AddSeconds(11));
        meter.Streamed("a", t0.AddSeconds(12));
        meter.CallFinished(new LlmUsage(10, 11), 0, t0.AddSeconds(13));
        var stats = meter.Stats(t0.AddSeconds(13))!;
        Assert.Equal(41, stats.OutputTokens);
        Assert.Equal(10, stats.TokensPerSecond!.Value, 3);
        Assert.Equal(1, stats.TimeToFirstToken!.Value, 3); // the call that streamed
        Assert.Equal(13, stats.Duration, 3);
    }

    [Fact]
    public void WithoutUsageTheCountIsEstimatedAndSaysSo() => InCulture("en-US", () =>
    {
        var t0 = DateTimeOffset.FromUnixTimeSeconds(0);
        var meter = new GenerationMeter(t0);
        meter.CallStarted(t0);
        meter.Streamed(new string('x', 400), t0.AddSeconds(0.2));
        meter.CallFinished(null, 40, t0.AddSeconds(1.2));
        var stats = meter.Stats(t0.AddSeconds(1.2))!;
        Assert.Equal(110, stats.OutputTokens);
        Assert.False(stats.TokensReported);
        Assert.StartsWith("~110 tokens", stats.Summary);
        Assert.StartsWith("110 output tokens (estimated from the text — the server didn't report usage)", stats.Explanation);
    });

    [Fact]
    public void AFailedAttemptIsForgottenAndABurstHasNoRate()
    {
        var t0 = DateTimeOffset.FromUnixTimeSeconds(0);
        var meter = new GenerationMeter(t0);
        meter.CallStarted(t0);
        meter.Streamed("partial", t0.AddSeconds(5));
        meter.CallFailed();
        Assert.Null(meter.Stats(t0));
        // The retry arrives all at once.
        meter.CallStarted(t0.AddSeconds(6));
        meter.Streamed("whole answer", t0.AddSeconds(7));
        meter.CallFinished(new LlmUsage(1, 3), 0, t0.AddSeconds(7.01));
        var stats = meter.Stats(t0.AddSeconds(8))!;
        Assert.Null(stats.TokensPerSecond);
        Assert.Equal(1, stats.TimeToFirstToken!.Value, 3);
    }

    [Fact]
    public void SummaryReadsLikeTheFooter() => InCulture("en-US", () =>
    {
        var stats = new GenerationStats(412, true, 38.24, 0.81, 125);
        Assert.Equal("412 tokens · 38.2 tok/s · first token 0.8s · 2m 05s", stats.Summary);
        Assert.Equal("1 token · 0.5s", new GenerationStats(1, true, null, null, 0.5).Summary);
        Assert.Equal("1,234 tokens · 3.0s", new GenerationStats(1234, true, null, null, 3).Summary);
        Assert.Equal(
            "412 output tokens (reported by the server)\n" +
            "38.2 tokens a second while generating (first streamed token to the end of each reply)\n" +
            "0.8s until the first token arrived\n" +
            "2m 05s for the whole turn, tools included",
            stats.Explanation);
    });

    [Fact]
    public void SecondsReadLikeTheMacs()
    {
        Assert.Equal("0.8s", GenerationStats.Seconds(0.8));
        Assert.Equal("12.4s", GenerationStats.Seconds(12.4));
        Assert.Equal("2m 05s", GenerationStats.Seconds(125));
        Assert.Equal("60.0s", GenerationStats.Seconds(59.96)); // (under a minute: one decimal, as the Mac rounds it)
        Assert.Equal("1m 00s", GenerationStats.Seconds(60.2));
        Assert.Equal("0.0s", GenerationStats.Seconds(-3));
    }

    [Fact]
    public void TheDecimalPointIsAPointInEveryCulture() => InCulture("de-DE", () =>
    {
        var stats = new GenerationStats(1500, true, 38.24, 0.81, 12.4);
        // The count is grouped the user's way; the rate and the seconds are written as the Mac writes them.
        Assert.Equal("1.500 tokens · 38.2 tok/s · first token 0.8s · 12.4s", stats.Summary);
    });

    [Fact]
    public void StatsSurviveARoundTripThroughJson()
    {
        var stats = new GenerationStats(5, false, null, 0.3, 2);
        var json = JsonSerializer.Serialize(stats);
        Assert.Equal("""{"outputTokens":5,"tokensReported":false,"timeToFirstToken":0.3,"duration":2}""", json);
        Assert.Equal(stats, JsonSerializer.Deserialize<GenerationStats>(json));
        var full = new GenerationStats(412, true, 38.24, 0.81, 125);
        Assert.Equal(full, GenerationStats.FromJson(JsonNode.Parse(JsonSerializer.Serialize(full))));
    }

    [Fact]
    public void AFooterThisBuildCannotReadIsNone()
    {
        Assert.Null(GenerationStats.FromJson(JsonNode.Parse("""{"outputTokens":5}""")));
        Assert.Null(GenerationStats.FromJson(JsonNode.Parse("""{"outputTokens":"5","tokensReported":true,"duration":1}""")));
        Assert.Null(GenerationStats.FromJson(JsonNode.Parse("""{"outputTokens":5,"tokensReported":true,"duration":1,"tokensPerSecond":"fast"}""")));
        Assert.Null(GenerationStats.FromJson(JsonNode.Parse("[1,2]")));
        Assert.Null(JsonSerializer.Deserialize<GenerationStats>("""{"outputTokens":5}"""));
        // Extra keys a later build adds are fine.
        Assert.Equal(new GenerationStats(5, true, null, null, 1),
            GenerationStats.FromJson(JsonNode.Parse("""{"outputTokens":5,"tokensReported":true,"duration":1,"model":"x"}""")));
    }

    [Fact]
    public async Task TheEngineReportsGenerationStatsOnItsResult()
    {
        var client = new ScriptedClient(
            Turn.Calling(new ToolCall("c1", "missing_tool", "{}")) with { Usage = new LlmUsage(5, 9) },
            new Turn("All done here.", Usage: new LlmUsage(5, 14)));
        var engine = new Engine(client, new ToolRegistry([]), "system",
            new EngineConfig("test") { MaxIterations = 5, ToolTimeout = TimeSpan.FromSeconds(5) },
            _root.Path, new PermissionPolicy(PermissionPreset.WorkspaceWrite, _root.Path), Gates.Allow);
        var result = await engine.RunAsync([], "go");
        var stats = Assert.IsType<GenerationStats>(result.Generation);
        Assert.Equal(23, stats.OutputTokens);
        Assert.True(stats.TokensReported);
        Assert.NotNull(stats.TimeToFirstToken);
        Assert.True(stats.Duration >= 0);
    }

    [Fact]
    public async Task ARunThatStopsAtItsStepLimitStillReportsItsStats()
    {
        var call = new ToolCall("c1", "missing_tool", "{}");
        var client = new ScriptedClient(Enumerable.Range(0, 5).Select(i => Turn.Calling(call with { Id = $"c{i}" }) with { Usage = new LlmUsage(5, 2) }));
        var engine = new Engine(client, new ToolRegistry([]), "system",
            new EngineConfig("test") { MaxIterations = 2, ToolTimeout = TimeSpan.FromSeconds(5), StallStopAt = 0, StallNudgeAt = 0 },
            _root.Path, new PermissionPolicy(PermissionPreset.WorkspaceWrite, _root.Path), Gates.Allow);
        var result = await engine.RunAsync([], "go");
        Assert.True(result.HitIterationLimit);
        Assert.Equal(4, result.Generation!.OutputTokens);
    }
}
