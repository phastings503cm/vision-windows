using System.Text.Json.Nodes;

namespace Vision.Core;

// MARK: - The footer of a turn Claude Code answered

/// <summary>Works out a Claude Code turn's <see cref="GenerationStats"/> from the lines of its stream, as
/// <see cref="GenerationMeter"/> does for the engine's own model calls. Each figure is Claude Code's own where it gives one,
/// and one nothing in the stream tells is left out.
///
/// The tokens are what the turn's results say the model wrote, never what it read (cached or not); only when a result gives no
/// count are they estimated from the text. The speed comes from the replies Claude Code streamed: each from its first event to
/// its last, with that reply's own count, so neither the tools nor the wait for a permission is in it. A command Claude Code ran
/// itself (/compact) is no turn of the model's and has no footer.
///
/// Fed by <see cref="ClaudeCodeStream"/>, one line of the main conversation at a time (not thread-safe).</summary>
/// <param name="clock">The time now, for a test to set.</param>
public sealed class ClaudeCodeMeter(Func<DateTimeOffset>? clock = null)
{
    private readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly DateTimeOffset _start = (clock ?? (() => DateTimeOffset.UtcNow))();

    /// <summary>The reply streaming now: when its first event came, and its tokens so far as Claude Code counts them.</summary>
    private DateTimeOffset? _replyStart;
    private int _replyTokens;
    private int _timedTokens;
    private double _timedSeconds;

    /// <summary>What the model wrote since the last result, for the estimate.</summary>
    private int _characters;
    private int _tokens;
    private bool _allReported = true;

    private double? _streamedFirstToken;
    private double? _firstToken;
    private DateTimeOffset? _firstResult;
    private DateTimeOffset _lastResult;
    private double _firstDuration;

    /// <summary>One line of the stream, as it arrives.</summary>
    public void Read(JsonObject line)
    {
        switch (Str(line["type"]))
        {
            case "stream_event":
                OnStreamEvent(line);
                break;
            case "assistant":
                OnReply(line);
                break;
            case "result" when Str(line["local_command"]) is null:
                OnResult(line);
                break;
        }
    }

    private void OnStreamEvent(JsonObject line)
    {
        var e = line["event"];
        switch (Str(Field(e, "type")))
        {
            // (One that was cut off and is tried again starts over: it never reached its message_stop.)
            case "message_start":
                _replyStart = _now();
                _replyTokens = 0;
                _streamedFirstToken ??= Seconds(line["ttft_ms"]);
                break;
            case "message_delta" when Count(Field(Field(e, "usage"), "output_tokens")) is { } tokens:
                _replyTokens = tokens; // the count so far, not what this event adds
                break;
            case "message_stop" when _replyStart is { } start:
            {
                var stretch = (_now() - start).TotalSeconds;
                if (stretch >= GenerationMeter.ShortestStretch && _replyTokens > 1)
                {
                    // The first token was there when the reply began (Claude Code times it by the same event): the stretch
                    // covers the ones after it.
                    _timedTokens += _replyTokens - 1;
                    _timedSeconds += stretch;
                }
                _replyStart = null;
                break;
            }
        }
    }

    private void OnReply(JsonObject line)
    {
        var message = line["message"];
        // Not the model speaking: Claude Code telling that its call failed.
        if (Str(Field(message, "model")) == "<synthetic>" || Field(message, "content") is not JsonArray blocks) return;
        foreach (var block in blocks)
        {
            _characters += Str(Field(block, "type")) switch
            {
                "text" => Str(Field(block, "text"))?.Length ?? 0,
                "thinking" => Str(Field(block, "thinking"))?.Length ?? 0,
                "tool_use" => (Str(Field(block, "name"))?.Length ?? 0) + (Field(block, "input")?.ToJsonString().Length ?? 0),
                _ => 0,
            };
        }
    }

    /// <summary>Work left running in the background can bring more turns, each with a result of its own: their tokens add up,
    /// and the time runs on to the last one.</summary>
    private void OnResult(JsonObject line)
    {
        var at = _now();
        if (Count(Field(line["usage"], "output_tokens")) is { } reported) _tokens += reported;
        else if (_characters / 4 is > 0 and var estimate)
        {
            _tokens += estimate;
            _allReported = false;
        }
        _characters = 0;
        _lastResult = at;
        if (_firstResult is not null) return;
        _firstResult = at;
        _firstToken = Seconds(line["ttft_ms"]) ?? _streamedFirstToken;
        _firstDuration = Seconds(line["duration_ms"]) ?? Math.Max(0, (at - _start).TotalSeconds);
    }

    /// <summary>What the turn came to: null until it has a result, and when the model wrote nothing.</summary>
    public GenerationStats? Stats
    {
        get
        {
            if (_firstResult is not { } first || _tokens == 0) return null;
            double? rate = _timedSeconds > 0 ? _timedTokens / _timedSeconds : null;
            return new GenerationStats(_tokens, _allReported, rate, _firstToken, _firstDuration + Math.Max(0, (_lastResult - first).TotalSeconds));
        }
    }

    /// <summary>A field of <paramref name="node"/>, null when it isn't an object: a line of another shape costs a figure, never
    /// the turn.</summary>
    private static JsonNode? Field(JsonNode? node, string name) => (node as JsonObject)?[name];

    private static string? Str(JsonNode? node) => ClaudeCodePermissionRequest.Str(node);

    /// <summary>A number above zero; null for anything else (Claude Code didn't say).</summary>
    private static double? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<double>(out var number) && double.IsFinite(number) && number > 0 ? number : null;

    private static int? Count(JsonNode? node) => Number(node) is >= 1 and <= int.MaxValue and var count ? (int)count : null;

    private static double? Seconds(JsonNode? milliseconds) => Number(milliseconds) / 1000;
}
