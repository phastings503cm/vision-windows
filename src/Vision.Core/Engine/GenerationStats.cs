using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Vision.Core;

// MARK: - A turn's footer: tokens, speed, time to the first token, and the whole turn
//
// The same figures and words as Vision for macOS (GenerationStats.swift), and the same JSON, so a chat's log, its JSON
// export and Guardian carry them between the two harnesses.

/// <summary>How a turn's answer came out of the model: how many tokens it wrote, how fast it wrote them, how long the first
/// one took, and how long the whole turn ran. Shown in a small line under the turn's last answer and kept with it in the
/// chat's log. Times are in seconds.</summary>
/// <param name="OutputTokens">Every token the model wrote over the turn's model calls (reasoning and tool-call arguments included).</param>
/// <param name="TokensReported">True when every call's count came from the server (<c>usage.completion_tokens</c>); false when at
/// least one was estimated from the text (about four characters a token).</param>
/// <param name="TokensPerSecond">Decode speed: tokens written per second between each call's first streamed token and the end of its
/// stream. Null when nothing streamed over a measurable stretch (a server that sends the whole answer at once).</param>
/// <param name="TimeToFirstToken">From the request going out to the first streamed token, on the first call that streamed anything.
/// (On a Claude Code turn, the time Claude Code gives, which starts when it takes the message: <see cref="ClaudeCodeMeter"/>.)</param>
/// <param name="Duration">The whole turn, tools and all.</param>
[JsonConverter(typeof(GenerationStatsJsonConverter))]
public sealed record GenerationStats(int OutputTokens, bool TokensReported, double? TokensPerSecond, double? TimeToFirstToken, double Duration)
{
    /// <summary>"412 tokens · 38.2 tok/s · first token 0.8s · 12.4s" — the footer's one line. An estimated count reads "~412".</summary>
    public string Summary
    {
        get
        {
            var parts = new List<string> { $"{(TokensReported ? "" : "~")}{Fmt.N(OutputTokens)} token{(OutputTokens == 1 ? "" : "s")}" };
            if (TokensPerSecond is { } rate) parts.Add(rate.ToString("0.0", CultureInfo.InvariantCulture) + " tok/s");
            if (TimeToFirstToken is { } first) parts.Add("first token " + Seconds(first));
            parts.Add(Seconds(Duration));
            return string.Join(" · ", parts);
        }
    }

    /// <summary>The footer's tooltip: what each figure means, one line each.</summary>
    public string Explanation
    {
        get
        {
            var lines = new List<string>
            {
                $"{Fmt.N(OutputTokens)} output tokens"
                + (TokensReported ? " (reported by the server)" : " (estimated from the text — the server didn't report usage)"),
            };
            if (TokensPerSecond is { } rate)
                lines.Add(rate.ToString("0.0", CultureInfo.InvariantCulture) + " tokens a second while generating (first streamed token to the end of each reply)");
            if (TimeToFirstToken is { } first) lines.Add($"{Seconds(first)} until the first token arrived");
            lines.Add($"{Seconds(Duration)} for the whole turn, tools included");
            return string.Join("\n", lines);
        }
    }

    /// <summary>"0.8s", "12.4s", "2m 05s".</summary>
    public static string Seconds(double value)
    {
        value = Math.Max(0, value);
        if (value < 60) return value.ToString("0.0", CultureInfo.InvariantCulture) + "s";
        var whole = (int)Math.Round(value, MidpointRounding.AwayFromZero);
        return $"{whole / 60}m {(whole % 60).ToString("00", CultureInfo.InvariantCulture)}s";
    }

    // MARK: JSON (the Mac's shape: {outputTokens, tokensReported, tokensPerSecond?, timeToFirstToken?, duration})

    /// <summary>The stats as JSON, absent figures left out.</summary>
    public JsonObject ToJson()
    {
        var json = new JsonObject { ["outputTokens"] = OutputTokens, ["tokensReported"] = TokensReported };
        if (TokensPerSecond is { } rate) json["tokensPerSecond"] = rate;
        if (TimeToFirstToken is { } first) json["timeToFirstToken"] = first;
        json["duration"] = Duration;
        return json;
    }

    /// <summary>Stats read back, or null when the value isn't stats this build can read (a key it needs is missing or the wrong
    /// type) — one unreadable footer never costs a chat.</summary>
    public static GenerationStats? FromJson(JsonNode? node)
    {
        if (node is not JsonObject json) return null;
        if (!TryInt(json["outputTokens"], out var tokens) || json["tokensReported"] is not JsonValue reportedValue
            || !reportedValue.TryGetValue<bool>(out var reported) || TryDouble(json["duration"]) is not { } duration)
            return null;
        double? rate = null, first = null;
        if (json["tokensPerSecond"] is { } rateNode && (rate = TryDouble(rateNode)) is null) return null;
        if (json["timeToFirstToken"] is { } firstNode && (first = TryDouble(firstNode)) is null) return null;
        return new GenerationStats(tokens, reported, rate, first, duration);
    }

    private static bool TryInt(JsonNode? node, out int value)
    {
        value = 0;
        if (TryDouble(node) is not { } number || number != Math.Floor(number) || number is < int.MinValue or > int.MaxValue) return false;
        value = (int)number;
        return true;
    }

    private static double? TryDouble(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue<double>(out var number)
            && double.IsFinite(number) ? number : null;
}

/// <summary>Reads <see cref="GenerationStats"/> leniently (null for a value this build can't read) and writes the Mac's shape.</summary>
public sealed class GenerationStatsJsonConverter : JsonConverter<GenerationStats>
{
    public override GenerationStats? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        return GenerationStats.FromJson(JsonNode.Parse(document.RootElement.GetRawText()));
    }

    public override void Write(Utf8JsonWriter writer, GenerationStats value, JsonSerializerOptions options) =>
        value.ToJson().WriteTo(writer);
}

// MARK: - Timing a run's model calls

/// <summary>
/// Times a run's model calls as they stream, to produce <see cref="GenerationStats"/> (a port of Vision for macOS's
/// GenerationMeter).
///
/// A run is one or more model calls with tool work between them. Each call is timed from its first streamed token to the
/// end of its stream — the stream ends once the model has written its last token, tool-call arguments included — and only
/// those stretches count toward the decode speed, so the time tools take never drags the rate down. A call that streamed
/// nothing (the answer arrived in one piece, or held only tool calls) still adds its tokens to the total, but not to the
/// rate, since there is no stretch to divide by. Used from one run's flow at a time (not thread-safe).
/// </summary>
public sealed class GenerationMeter(DateTimeOffset start)
{
    /// <summary>Stretches shorter than this (seconds) are a burst, not a measurement.</summary>
    public const double ShortestStretch = 0.05;

    private DateTimeOffset? _callStart;
    private DateTimeOffset? _callFirstToken;
    private int _callCharacters;
    private double? _callTimeToFirstToken;

    private double? _timeToFirstToken;
    private int _outputTokens;
    private bool _allReported = true;
    private int _calls;
    private int _timedTokens;
    private double _timedSeconds;

    /// <summary>A request is going out.</summary>
    public void CallStarted(DateTimeOffset at)
    {
        _callStart = at;
        _callFirstToken = null;
        _callCharacters = 0;
        _callTimeToFirstToken = null;
    }

    /// <summary>A chunk of text or reasoning streamed in.</summary>
    public void Streamed(string chunk, DateTimeOffset at)
    {
        if (string.IsNullOrEmpty(chunk)) return;
        if (_callFirstToken is null)
        {
            _callFirstToken = at;
            if (_callStart is { } started) _callTimeToFirstToken = Math.Max(0, (at - started).TotalSeconds);
        }
        _callCharacters += chunk.Length;
    }

    /// <summary>The call failed and will be tried again: what it streamed doesn't count.</summary>
    public void CallFailed()
    {
        _callStart = null;
        _callFirstToken = null;
        _callCharacters = 0;
        _callTimeToFirstToken = null;
    }

    /// <summary>The call's stream ended. <paramref name="usage"/> is what the server reported for this call, if anything;
    /// <paramref name="extraCharacters"/> is text the model wrote that didn't stream (tool-call arguments), for the estimate.</summary>
    public void CallFinished(LlmUsage? usage, int extraCharacters, DateTimeOffset at)
    {
        int tokens;
        if (usage is { CompletionTokens: > 0 } reported) tokens = reported.CompletionTokens;
        else
        {
            tokens = Math.Max(0, (_callCharacters + extraCharacters) / 4);
            if (tokens > 0 || usage is null) _allReported = false;
        }
        _outputTokens += tokens;
        _calls++;
        _timeToFirstToken ??= _callTimeToFirstToken;
        if (_callFirstToken is { } first)
        {
            var stretch = (at - first).TotalSeconds;
            if (stretch >= ShortestStretch && tokens > 1)
            {
                // The first token arrived at `first`: the stretch covers the ones after it.
                _timedTokens += tokens - 1;
                _timedSeconds += stretch;
            }
        }
        _callStart = null;
        _callFirstToken = null;
        _callCharacters = 0;
        _callTimeToFirstToken = null;
    }

    /// <summary>What the run came to, as of <paramref name="end"/>. Null when no call finished.</summary>
    public GenerationStats? Stats(DateTimeOffset end)
    {
        if (_calls == 0) return null;
        double? rate = _timedSeconds > 0 && _timedTokens > 0 ? _timedTokens / _timedSeconds : null;
        return new GenerationStats(_outputTokens, _allReported, rate, _timeToFirstToken, Math.Max(0, (end - start).TotalSeconds));
    }
}
