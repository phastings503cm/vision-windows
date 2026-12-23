using System.Globalization;
using System.Text.Json.Nodes;
using Vision.Core;

namespace Vision.Core.Tests;

/// <summary>A turn answered by Claude Code has the footer other turns have (tokens, speed, first token, duration), worked out
/// from its stream: only figures Claude Code gives or that its streamed replies show, never the cached prompt or the time its
/// tools took.</summary>
public sealed class ClaudeCodeMeterTests
{
    /// <summary>A turn read line by line on a clock the test moves.</summary>
    private sealed class Turn
    {
        private DateTimeOffset _now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        private readonly ClaudeCodeStream _stream;

        public Turn() => _stream = new ClaudeCodeStream(_ => { }) { Meter = new ClaudeCodeMeter(() => _now) };

        public GenerationStats? Stats => _stream.Meter.Stats;

        /// <summary><paramref name="after"/> seconds later, this line comes.</summary>
        public Turn Line(double after, string line)
        {
            _now += TimeSpan.FromSeconds(after);
            _stream.Feed(line);
            return this;
        }

        /// <summary>A streamed reply of <paramref name="tokens"/> tokens that takes <paramref name="seconds"/> to write.</summary>
        public Turn Reply(double after, double seconds, int tokens, string parent = "null")
        {
            string Event(string body) => """{"type":"stream_event","event":EVENT,"parent_tool_use_id":PARENT,"ttft_ms":700}"""
                .Replace("EVENT", body).Replace("PARENT", parent);
            return Line(after, Event("""{"type":"message_start","message":{"usage":{"input_tokens":3,"output_tokens":1}}}"""))
                .Line(0, Event("""{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Hi"}}"""))
                .Line(seconds, Event("""{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":COUNT}}"""
                    .Replace("COUNT", tokens.ToString(CultureInfo.InvariantCulture))))
                .Line(0, Event("""{"type":"message_stop"}"""));
        }

        public Turn Said(string text, string model = "claude-sonnet-5-5") => Line(0,
            """{"type":"assistant","message":{"model":"MODEL","content":[{"type":"text","text":"TEXT"}]},"parent_tool_use_id":null}"""
                .Replace("MODEL", model).Replace("TEXT", text));

        /// <summary>The turn's result, with <paramref name="figures"/> among its fields.</summary>
        public Turn Result(double after, string figures = "\"num_turns\":1") => Line(after,
            """{"type":"result","subtype":"success","is_error":false,"result":"Hi",FIGURES}""".Replace("FIGURES", figures));
    }

    private static GenerationStats? Replay(string fixture)
    {
        var stream = new ClaudeCodeStream(_ => { }) { Meter = new ClaudeCodeMeter(() => DateTimeOffset.UnixEpoch) };
        foreach (var line in ClaudeFixtures.Lines(fixture)) stream.Feed(line);
        return stream.Meter.Stats;
    }

    /// <summary>As the real CLI wrote it: 42 + 42 tokens (11,000 more were read, 8,000 of them cached), 49 ms to the first, 90 ms
    /// in all. Replayed in no time at all, its replies show no speed, so none is claimed.</summary>
    [Fact]
    public void ACapturedTurnHasClaudeCodesOwnFigures()
    {
        Assert.Equal(new GenerationStats(84, true, null, 0.049, 0.09), Replay("write-partial.jsonl"));
        Assert.Equal(new GenerationStats(42, true, null, 0.037, 0.041), Replay("resume.jsonl")); // no streamed replies at all
    }

    [Fact]
    public void ACommandClaudeCodeRanItselfHasNoFooter() => Assert.Null(Replay("compact.jsonl"));

    [Fact]
    public void ATurnThatNeverGotAResultHasNoFooter() => Assert.Null(new Turn().Reply(1, 2, 40).Said("Hi").Stats);

    /// <summary>Two replies of 2 s and 1 s with a minute of tools and waiting for a permission between them: 101 + 51 tokens, the
    /// first of each there when it began, over 3 s of writing.</summary>
    [Fact]
    public void TheSpeedCoversOnlyTheTimeTheModelWrote()
    {
        var stats = new Turn().Reply(1, 2, 101).Reply(60, 1, 51)
            .Result(0.5, """ "ttft_ms":1200,"duration_ms":64500,"usage":{"input_tokens":9,"cache_read_input_tokens":90000,"output_tokens":152} """).Stats!;
        Assert.Equal(152, stats.OutputTokens);
        Assert.Equal(50, stats.TokensPerSecond!.Value, 6);
        Assert.Equal("152 tokens · 50.0 tok/s · first token 1.2s · 1m 05s", stats.Summary);
    }

    /// <summary>What a subagent streams isn't the chat's reply, and a reply that was cut off and tried again counts from the
    /// second try.</summary>
    [Fact]
    public void ASubagentsRepliesAndOneTriedAgainDontSlowTheSpeed()
    {
        var stats = new Turn().Reply(1, 10, 1000, parent: "\"toolu_1\"")
            .Line(1, """{"type":"stream_event","event":{"type":"message_start","message":{}},"parent_tool_use_id":null}""")
            .Reply(30, 2, 101)
            .Result(0, """ "ttft_ms":1200,"duration_ms":45000,"usage":{"output_tokens":101} """).Stats!;
        Assert.Equal(50, stats.TokensPerSecond!.Value, 6);
    }

    /// <summary>A result without a count: the text's length stands in, marked as an estimate. What Claude Code says about a call
    /// that failed isn't the model's text.</summary>
    [Fact]
    public void WithoutACountTheTokensAreAnEstimateAndSaySo()
    {
        var turn = new Turn().Line(1, """{"type":"system","subtype":"init"}""")
            .Said("API Error: 529 overloaded, trying again in a moment", model: "<synthetic>")
            .Said(new string('x', 400)).Result(1);
        // No times given either: the whole turn is measured, and the first token's time is left out.
        Assert.Equal(new GenerationStats(100, false, null, null, 2), turn.Stats);
        Assert.Equal("~100 tokens · 2.0s", turn.Stats!.Summary);
        Assert.Null(new Turn().Result(1).Stats); // nothing written: nothing to say
    }

    /// <summary>A line of a shape Claude Code doesn't write today costs the footer a figure, never the turn.</summary>
    [Fact]
    public void LinesOfAnotherShapeAreLeftOut()
    {
        var meter = new ClaudeCodeMeter(() => DateTimeOffset.UnixEpoch);
        foreach (var line in new[]
                 {
                     """{"type":"stream_event","event":"message_start"}""",
                     """{"type":"stream_event","event":{"type":"message_delta","usage":7}}""",
                     """{"type":"assistant","message":"Hi"}""",
                     """{"type":"assistant","message":{"content":["Hi",{"type":"text","text":12},{"type":"tool_use"}]}}""",
                     """{"type":"assistant","message":{"content":[{"type":"text","text":"Eight ch"}]}}""",
                     """{"type":"result","usage":"none","ttft_ms":-5,"duration_ms":"soon"}""",
                 })
            meter.Read(JsonNode.Parse(line)!.AsObject());
        Assert.Equal(new GenerationStats(2, false, null, null, 0), meter.Stats);
    }

    /// <summary>A CLI whose result doesn't give the first token's time gives it with the reply it streams.</summary>
    [Fact]
    public void TheFirstTokensTimeCanComeFromTheStreamedReply()
    {
        var stats = new Turn().Reply(1, 2, 101).Reply(1, 2, 101).Result(0, """ "usage":{"output_tokens":202} """).Stats!;
        Assert.Equal(0.7, stats.TimeToFirstToken!.Value, 6);
        Assert.Equal(6, stats.Duration, 6);
    }

    /// <summary>Work left running in the background brings a second turn, with a result of its own: one footer for both, up to the
    /// last.</summary>
    [Fact]
    public void ATurnThatWentOnInTheBackgroundAddsUp()
    {
        var stats = new Turn()
            .Reply(1, 2, 101).Result(0, """ "ttft_ms":900,"duration_ms":3000,"usage":{"output_tokens":101} """)
            .Reply(20, 2, 101).Result(0, """ "ttft_ms":400,"duration_ms":2000,"usage":{"output_tokens":101} """).Stats!;
        Assert.Equal(202, stats.OutputTokens);
        Assert.Equal(50, stats.TokensPerSecond!.Value, 6);
        Assert.Equal(0.9, stats.TimeToFirstToken);
        Assert.Equal(25, stats.Duration, 6);
    }
}
