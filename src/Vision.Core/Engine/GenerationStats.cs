using System.Globalization;

namespace Vision.Core;

// MARK: - A turn's footer: tokens, speed and timing
//
// How a turn's answer came out of the model, shown in a small footer under its last reply and kept with that reply in the
// chat's log, so a reopened chat shows it too. The fields and their JSON are Vision for macOS's (GenerationStats.swift):
// outputTokens, tokensReported, tokensPerSecond, timeToFirstToken and duration, the times in seconds.

/// <summary>How a turn's answer came out of the model: how many tokens it wrote, how fast, how long the first one took, and how
/// long the whole turn ran.</summary>
/// <param name="OutputTokens">Every token the model wrote over the turn's model calls (reasoning and tool-call arguments included).</param>
/// <param name="TokensReported">True when every call's count came from the server (its usage); false when at least one was
/// estimated from the text (about four characters a token).</param>
/// <param name="TokensPerSecond">Decode speed: tokens written per second between each call's first streamed token and the end of
/// its stream. Null when nothing streamed over a measurable stretch (a server that sends the whole answer at once).</param>
/// <param name="TimeToFirstToken">Seconds from the request going out to the first streamed token, on the first call that streamed
/// anything.</param>
/// <param name="Duration">Seconds for the whole turn, tools and all.</param>
public sealed record GenerationStats(int OutputTokens, bool TokensReported, double? TokensPerSecond, double? TimeToFirstToken, double Duration)
{
    /// <summary>"412 tokens · 38.2 tok/s · first token 0.8s · 12.4s" — the footer's one line. An estimated count reads "~412".</summary>
    public string Summary(CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        var parts = new List<string> { $"{(TokensReported ? "" : "~")}{OutputTokens.ToString("N0", culture)} token{(OutputTokens == 1 ? "" : "s")}" };
        if (TokensPerSecond is { } rate) parts.Add($"{rate.ToString("0.0", culture)} tok/s");
        if (TimeToFirstToken is { } first) parts.Add($"first token {Seconds(first, culture)}");
        parts.Add(Seconds(Duration, culture));
        return string.Join(" · ", parts);
    }

    /// <summary>The footer's tooltip: what each figure means.</summary>
    public string Explanation(CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        var lines = new List<string>
        {
            $"{OutputTokens.ToString("N0", culture)} output tokens" +
            (TokensReported ? " (reported by the server)" : " (estimated from the text — the server didn't report usage)"),
        };
        if (TokensPerSecond is { } rate)
            lines.Add($"{rate.ToString("0.0", culture)} tokens a second while generating (first streamed token to the end of each reply)");
        if (TimeToFirstToken is { } first) lines.Add($"{Seconds(first, culture)} until the first token arrived");
        lines.Add($"{Seconds(Duration, culture)} for the whole turn, tools included");
        return string.Join("\n", lines);
    }

    /// <summary>"0.8s", "12.4s", "2m 05s".</summary>
    public static string Seconds(double value, CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        value = Math.Max(0, value);
        if (value < 60) return value.ToString("0.0", culture) + "s";
        var whole = (int)Math.Round(value, MidpointRounding.AwayFromZero);
        return $"{whole / 60}m {whole % 60:00}s";
    }
}

/// <summary>Times a run's model calls as they stream, to produce <see cref="GenerationStats"/>.</summary>
/// <remarks>A run is one or more model calls with tool work between them. Each call is timed from its first streamed token to the
/// end of its stream (the stream ends once the model has written its last token, tool-call arguments included), and only those
/// stretches count toward the decode speed, so the time tools take never drags the rate down. A call that streamed nothing (the
/// answer arrived in one piece, or held only tool calls) still adds its tokens to the total, but not to the rate, since there is
/// no stretch to divide by. Not thread-safe: one run uses it from its own flow.</remarks>
public sealed class GenerationMeter
{
    private readonly DateTimeOffset _start;
    private DateTimeOffset? _callStart;
    private DateTimeOffset? _callFirstToken;
    private long _callCharacters;
    private double? _callTimeToFirstToken;

    private double? _timeToFirstToken;
    private int _outputTokens;
    private bool _allReported = true;
    private int _calls;
    private int _timedTokens;
    private double _timedSeconds;

    /// <summary>Stretches shorter than this are a burst, not a measurement.</summary>
    public const double ShortestStretch = 0.05;

    public GenerationMeter(DateTimeOffset? start = null) => _start = start ?? DateTimeOffset.UtcNow;

    /// <summary>A request is going out.</summary>
    public void CallStarted(DateTimeOffset? at = null)
    {
        _callStart = at ?? DateTimeOffset.UtcNow;
        _callFirstToken = null;
        _callCharacters = 0;
        _callTimeToFirstToken = null;
    }

    /// <summary>A chunk of text or reasoning streamed in.</summary>
    public void Streamed(string chunk, DateTimeOffset? at = null)
    {
        if (string.IsNullOrEmpty(chunk)) return;
        if (_callFirstToken is null)
        {
            var time = at ?? DateTimeOffset.UtcNow;
            _callFirstToken = time;
            if (_callStart is { } start) _callTimeToFirstToken = Math.Max(0, (time - start).TotalSeconds);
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
    public void CallFinished(LlmUsage? usage, long extraCharacters = 0, DateTimeOffset? at = null)
    {
        var time = at ?? DateTimeOffset.UtcNow;
        int tokens;
        if (usage is { CompletionTokens: > 0 } reported)
        {
            tokens = reported.CompletionTokens;
        }
        else
        {
            tokens = (int)Math.Max(0, (_callCharacters + extraCharacters) / 4);
            if (tokens > 0 || usage is null) _allReported = false;
        }
        _outputTokens += tokens;
        _calls++;
        _timeToFirstToken ??= _callTimeToFirstToken;
        if (_callFirstToken is { } first)
        {
            var stretch = (time - first).TotalSeconds;
            if (stretch >= ShortestStretch && tokens > 1)
            {
                // The first token arrived at `first`: the stretch covers the ones after it.
                _timedTokens += tokens - 1;
                _timedSeconds += stretch;
            }
        }
        CallFailed();
    }

    /// <summary>What the run came to, as of <paramref name="end"/>. Null when no call finished.</summary>
    public GenerationStats? Stats(DateTimeOffset? end = null)
    {
        if (_calls == 0) return null;
        double? rate = _timedSeconds > 0 && _timedTokens > 0 ? _timedTokens / _timedSeconds : null;
        var duration = Math.Max(0, ((end ?? DateTimeOffset.UtcNow) - _start).TotalSeconds);
        return new GenerationStats(_outputTokens, _allReported, rate, _timeToFirstToken, duration);
    }
}
