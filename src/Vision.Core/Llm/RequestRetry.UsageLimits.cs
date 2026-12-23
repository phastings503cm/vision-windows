using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vision.Core;

// MARK: - Plan usage windows (Vision for macOS 0.24, 9536fa6)
//
// Kimi Code's five-hour and weekly limits, a coding plan's "usage limit reached, resets at …": a used-up plan allowance is
// waited out until it resets and the turn carries on by itself — rather than failing, or polling every 30 seconds for five
// hours. A reset time the reply names is waited for (even past the hour a plain Retry-After is held to); otherwise a five-hour
// window is checked again every 5 minutes, a weekly one every 30. Kimi Code sends some of these as a 403, which used to end the
// turn at once. The wait runs by the wall clock (SleepAsync): .NET's timers stop counting while the PC sleeps, and a PC that
// slept through part of a five-hour wait should try again once the reset has passed, not hours late.

/// <summary>Which of a plan's usage windows is used up.</summary>
public enum UsageWindow { FiveHour, Weekly, Daily, Other }

/// <summary>A plan's usage allowance that is used up for now, and when it comes back.</summary>
public sealed record UsageLimit(UsageWindow Window, TimeSpan? ResetsIn = null)
{
    /// <summary>"5-hour", "weekly", "daily" — null for one the reply didn't name.</summary>
    public static string? Label(UsageWindow window) => window switch
    {
        UsageWindow.FiveHour => "5-hour",
        UsageWindow.Weekly => "weekly",
        UsageWindow.Daily => "daily",
        _ => null,
    };

    /// <summary>How long to wait before trying again: until the named reset (and a little), else the window's probe.</summary>
    public TimeSpan Wait
    {
        get
        {
            if (ResetsIn is { } resets)
            {
                var wait = (resets < TimeSpan.Zero ? TimeSpan.Zero : resets) + RequestRetry.ResetGrace;
                return wait < RequestRetry.LongestUsageWait ? wait : RequestRetry.LongestUsageWait;
            }
            return Window switch
            {
                UsageWindow.FiveHour => RequestRetry.FiveHourProbe,
                UsageWindow.Weekly => RequestRetry.WeeklyProbe,
                _ => RequestRetry.QuotaWait,
            };
        }
    }
}

public sealed partial record RetryPolicy
{
    /// <summary>Wait out a used-up plan allowance (Kimi Code's five-hour or weekly window, a coding plan's usage limit) and carry
    /// on by itself once it resets. False: such a refusal ends the turn at once (Settings › General › Usage limits).</summary>
    public bool WaitsOutUsageLimits { get; init; } = true;
}

public static partial class RequestRetry
{
    /// <summary>The longest a used-up plan window is waited out in one go: a weekly limit that resets in six days is waited for,
    /// and a reply naming a reset a month off is taken as a mistake and checked again in a week.</summary>
    public static readonly TimeSpan LongestUsageWait = TimeSpan.FromDays(7);

    /// <summary>How often a five-hour window that named no reset time is checked again. The window rolls from first use, so the
    /// reset can be minutes away; a refused request costs nothing.</summary>
    public static readonly TimeSpan FiveHourProbe = TimeSpan.FromMinutes(5);

    /// <summary>The same for a weekly window.</summary>
    public static readonly TimeSpan WeeklyProbe = TimeSpan.FromMinutes(30);

    /// <summary>Added to a named reset time, so the next try lands after the window has turned over rather than on it.</summary>
    public static readonly TimeSpan ResetGrace = TimeSpan.FromSeconds(20);

    /// <summary>The longest one timer of a wait runs before the wall clock is read again.</summary>
    internal static readonly TimeSpan WallClockStep = TimeSpan.FromMinutes(1);

    private static readonly AsyncLocal<Action<TimeSpan>?> SleepOverrideSlot = new();

    /// <summary>Tests: called with the wait instead of sleeping between retries (for the calling async flow only), so a five-hour
    /// window's wait can be checked without waiting it.</summary>
    public static Action<TimeSpan>? SleepOverride
    {
        get => SleepOverrideSlot.Value;
        set => SleepOverrideSlot.Value = value;
    }

    /// <summary>Wait <paramref name="delay"/> between retries, by the wall clock a minute at a time: a usage window's wait runs
    /// for hours, and a PC that slept through part of it tries again when the reset has passed (.NET's timers don't count
    /// sleep). Cancellation ends it at once.</summary>
    public static async Task SleepAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        if (SleepOverride is { } skip)
        {
            skip(delay);
            return;
        }
        if (delay <= TimeSpan.Zero) return;
        var deadline = DateTimeOffset.UtcNow + delay;
        var left = delay;
        while (left > TimeSpan.Zero)
        {
            await Task.Delay(left < WallClockStep ? left : WallClockStep, cancellationToken).ConfigureAwait(false);
            left = deadline - DateTimeOffset.UtcNow;
        }
    }

    /// <summary>The used-up plan window an error reports, if it is one: a 429 (or the 402/403 some plans send) whose body says the
    /// usage allowance is spent — Kimi Code's "You've reached your 5-hour usage limit. Your quota will reset when the current
    /// 5-hour window ends." and its weekly (7-day) twin, its APIProviderQuotaExhaustedError, a coding plan's "usage limit reached,
    /// resets at …". A per-minute rate limit is not one.</summary>
    public static UsageLimit? UsageLimitOf(Exception error, DateTimeOffset? now = null)
    {
        if (error is not LlmException { Kind: LlmErrorKind.Http } llm) return null;
        var code = llm.StatusCode;
        if (code is not (402 or 403 or 429) && !(code == 400 && MentionsPlanWindow(llm.Body.ToLowerInvariant()))) return null;
        return UsageLimitIn(llm.Body, now);
    }

    private static readonly string[] UsageMarkers =
    [
        "apiproviderquotaexhaustederror", "quota_exhausted", "quotaexhausted", "usage_limit_reached",
        "usage limit reached", "reached your usage limit", "usage limit has been reached",
    ];

    /// <summary>Z.ai's business codes for a used-up GLM Coding Plan window (the ones <see cref="ZaiErrors.Explain"/> words as "the
    /// Z.ai plan's usage limit is used up"): waited out like any other plan's, whatever the message beside them says.</summary>
    private static readonly HashSet<string> ZaiUsageCodes = new(StringComparer.Ordinal)
    {
        "1308", "1310", "1316", "1317", "1318", "1319", "1320", "1321",
    };

    /// <summary>The used-up plan window a refusal's body describes, with its reset time when it names one.</summary>
    public static UsageLimit? UsageLimitIn(string body, DateTimeOffset? now = null)
    {
        var text = body.ToLowerInvariant();
        if (!MentionsPlanWindow(text) && !UsageMarkers.Any(m => text.Contains(m, StringComparison.Ordinal)) && !IsQuotaExhausted(body)
            && !(text.Contains("\"code\"", StringComparison.Ordinal) && ParameterRejection.BusinessCode(body) is { } code && ZaiUsageCodes.Contains(code)))
            return null;
        bool Has(params string[] words) => words.Any(w => text.Contains(w, StringComparison.Ordinal));
        var window = Has("5-hour", "5 hour", "five-hour", "five hour", "5h window", "5-hour window") ? UsageWindow.FiveHour
            : Has("weekly", "7-day", "7 day", "per week") ? UsageWindow.Weekly
            : Has("daily", "24-hour", "per day") ? UsageWindow.Daily
            : UsageWindow.Other;
        return new UsageLimit(window, ResetTime(body, now ?? DateTimeOffset.UtcNow));
    }

    /// <summary>Whether a body speaks of a plan's usage window ("5-hour usage limit", "weekly usage limit", "quota will reset").</summary>
    internal static bool MentionsPlanWindow(string text)
    {
        string[] windowWords = ["5-hour", "5 hour", "five-hour", "five hour", "weekly", "7-day", "daily"];
        string[] limitWords = ["usage limit", "quota", "allowance", "limit reached"];
        if (windowWords.Any(w => text.Contains(w, StringComparison.Ordinal)) && limitWords.Any(w => text.Contains(w, StringComparison.Ordinal)))
            return true;
        return text.Contains("quota will reset", StringComparison.Ordinal)
               || text.Contains("usage limit", StringComparison.Ordinal) && text.Contains("window", StringComparison.Ordinal);
    }

    /// <summary>The time until a reset a refusal's body names, if it names one: a JSON field (reset_at, resets_at, reset_time,
    /// resetAt… as a date, epoch seconds or milliseconds; retry_after, reset_in… as seconds), a date in the prose ("resets at
    /// 2026-12-20T18:00:00Z", "at 2026-12-20 18:00:00 UTC"), or a span ("resets in 3h 12m", "try again in 2 hours 5 minutes",
    /// "after 45 minutes"). Null when it names none.</summary>
    public static TimeSpan? ResetTime(string body, DateTimeOffset now)
    {
        if (ResetFromJson(body, now) is { } fromJson) return fromJson;
        var text = body.ToLowerInvariant();
        // A date written out after "reset", "until" or "available" (not a request's own timestamp).
        foreach (var word in new[] { "reset", "until", "available", "again at" })
        {
            var at = text.IndexOf(word, StringComparison.Ordinal);
            if (at < 0) continue;
            var tail = body.Substring(at, Math.Min(120, body.Length - at));
            if (FirstDate(tail) is { } date)
            {
                var wait = date - now;
                if (wait > TimeSpan.FromSeconds(-60)) return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
            }
        }
        // A span after "in", "after" or "within".
        foreach (var lead in new[] { "resets in ", "reset in ", "try again in ", "retry in ", "available in ", "again in ", "in about ",
                                     "try again after ", "after ", "within " })
        {
            for (var at = text.IndexOf(lead, StringComparison.Ordinal); at >= 0; at = text.IndexOf(lead, at + lead.Length, StringComparison.Ordinal))
            {
                var start = at + lead.Length;
                var tail = text.Substring(start, Math.Min(48, text.Length - start));
                if (SpokenDuration(tail) is { } span && span > TimeSpan.Zero) return span;
            }
        }
        return null;
    }

    private static readonly HashSet<string> ResetDateKeys = new(StringComparer.Ordinal)
    {
        "reset_at", "resets_at", "reset_time", "resetat", "resetsat", "resettime", "next_reset", "next_reset_at", "nextresetat",
        "window_reset_at", "quota_reset_at", "reset",
    };

    private static readonly HashSet<string> ResetSpanKeys = new(StringComparer.Ordinal)
    {
        "retry_after", "retryafter", "reset_in", "resetin", "reset_after", "resets_in", "reset_seconds", "seconds_until_reset",
        "retry_after_seconds",
    };

    /// <summary>A reset time from the JSON fields services put it in.</summary>
    internal static TimeSpan? ResetFromJson(string body, DateTimeOffset now)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
        if (root is null) return null;
        TimeSpan? found = null;
        void Visit(JsonNode? node, int depth)
        {
            if (depth >= 6 || found is not null || node is null) return;
            switch (node)
            {
                case JsonObject obj:
                    foreach (var (key, inner) in obj)
                    {
                        var name = key.ToLowerInvariant();
                        if (ResetDateKeys.Contains(name) && WaitUntil(inner, now) is { } wait)
                        {
                            found = wait;
                            return;
                        }
                        if (ResetSpanKeys.Contains(name) && Number(inner) is { } seconds && seconds >= 0)
                        {
                            found = seconds > 10_000_000 ? WaitUntil(inner, now) : Seconds(seconds);
                            return;
                        }
                    }
                    foreach (var (_, inner) in obj) Visit(inner, depth + 1);
                    break;
                case JsonArray list:
                    foreach (var inner in list) Visit(inner, depth + 1);
                    break;
                case JsonValue value when depth > 0 && value.TryGetValue<string>(out var text) && text.Contains('{')
                                          && ResetFromJson(text, now) is { } nested:
                    // A message that carries the provider's own JSON as a string.
                    found = nested;
                    break;
            }
        }
        Visit(root, 0);
        return found;
    }

    /// <summary>Time from <paramref name="now"/> until a date given as text, epoch seconds or epoch milliseconds (a small number
    /// is a span in seconds).</summary>
    internal static TimeSpan? WaitUntil(JsonNode? value, DateTimeOffset now)
    {
        if (Number(value) is { } number)
        {
            // Past the last millisecond a date can hold (a stamp in micro- or nanoseconds, a mistake): no date Vision can read,
            // so the window's own probe applies — never an exception out of the retry path.
            if (number <= 0 || !double.IsFinite(number) || number > LastEpochMillisecond) return null;
            DateTimeOffset date;
            if (number > 100_000_000_000) date = DateTimeOffset.FromUnixTimeMilliseconds((long)number);
            else if (number > 1_000_000_000) date = DateTimeOffset.FromUnixTimeMilliseconds((long)(number * 1000));
            else return Seconds(number);
            return date > now ? date - now : TimeSpan.Zero;
        }
        if (value is JsonValue text && text.TryGetValue<string>(out var s) && FirstDate(s) is { } parsed)
            return parsed > now ? parsed - now : TimeSpan.Zero;
        return null;
    }

    /// <summary>The last moment <see cref="DateTimeOffset"/> can hold, in epoch milliseconds (the end of the year 9999).</summary>
    private static readonly double LastEpochMillisecond = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    private static double? Number(JsonNode? value)
    {
        if (value is not JsonValue v) return null;
        if (v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<double>(out var n)) return n;
        if (v.TryGetValue<string>(out var s)
            && double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }

    private static TimeSpan? Seconds(double seconds) =>
        double.IsFinite(seconds) && seconds >= 0 && seconds < LongestUsageWait.TotalSeconds * 100 ? TimeSpan.FromSeconds(seconds) : null;

    /// <summary>The first ISO-8601-ish date in a text that says its zone: "2026-12-20T18:00:00Z", "2026-12-20T18:00:00+08:00",
    /// "2026-12-20 18:00:00 UTC". Null for one that doesn't ("2026-12-20 18:00"): it could be in any zone — Z.ai's "Your limit will
    /// reset at 2026-10-19 03:00:00" is most likely Beijing time, which read as UTC is eight hours late — so the window's own probe
    /// applies instead, and the chat carries on within minutes of the real reset whichever zone it meant.</summary>
    internal static DateTimeOffset? FirstDate(string text)
    {
        var match = DatePattern().Match(text);
        if (!match.Success || !match.Groups[5].Success) return null;
        var day = match.Groups[1].Value;
        var minute = match.Groups[2].Value;
        var seconds = match.Groups[3].Success ? match.Groups[3].Value : ":00";
        var zone = match.Groups[5].Value.ToUpperInvariant();
        if (zone is "UTC" or "GMT") zone = "Z";
        if (zone.Length == 5 && !zone.Contains(':')) zone = zone[..3] + ":" + zone[3..];
        return DateTimeOffset.TryParseExact($"{day}T{minute}{seconds}{zone}", "yyyy-MM-dd'T'HH:mm:ssK", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date)
            ? date
            : null;
    }

    [GeneratedRegex(@"(\d{4}-\d{2}-\d{2})[T ](\d{2}:\d{2})(:\d{2})?(\.\d+)?\s*(Z|UTC|GMT|[+-]\d{2}:?\d{2})?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DatePattern();

    /// <summary>A span written in words or units at the start of a text: "3h 12m", "2 hours 5 minutes", "45 minutes", "1.5 hours",
    /// "30s", "2 days". Null when it doesn't start with one.</summary>
    internal static TimeSpan? SpokenDuration(string text)
    {
        var whole = SpanPattern().Match(text);
        if (!whole.Success) return null;
        double total = 0;
        foreach (Match piece in SpanPart().Matches(whole.Value))
        {
            if (!double.TryParse(piece.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) continue;
            total += char.ToLowerInvariant(piece.Groups[2].Value[0]) switch
            {
                'd' => value * 86_400,
                'h' => value * 3_600,
                'm' => value * 60,
                _ => value,
            };
        }
        return total > 0 ? Seconds(total) : null;
    }

    [GeneratedRegex(@"^\s*(?:(\d+(?:\.\d+)?)\s*(d|days?|h|hrs?|hours?|m|mins?|minutes?|s|secs?|seconds?)\b[\s,]*(?:and\s+)?)+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SpanPattern();

    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s*(d|days?|h|hrs?|hours?|m|mins?|minutes?|s|secs?|seconds?)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SpanPart();

    /// <summary>The status line for a used-up plan window: "the 5-hour usage limit is used up (HTTP 429) — it resets in 3h 12m,
    /// and the chat carries on then".</summary>
    public static string UsageReason(UsageLimit limit, int status)
    {
        var name = UsageLimit.Label(limit.Window) is { } label ? $"the {label} usage limit" : "the plan's usage limit";
        return limit.ResetsIn is { } resets
            ? $"{name} is used up (HTTP {status}) — it resets in {Spoken(resets)}, and the chat carries on then"
            : $"{name} is used up (HTTP {status}) — waiting for it to reset; the chat carries on by itself";
    }

    /// <summary>Whether a status line from <see cref="Reason"/> is a used-up plan window's (see <see cref="UsageReason"/>).</summary>
    public static bool IsUsageReason(string reason) => reason.Contains("usage limit is used up", StringComparison.Ordinal);

    /// <summary>"4h 59m", "12m", "40s", "2d 3h".</summary>
    public static string Spoken(TimeSpan span)
    {
        var s = (long)Math.Round(Math.Max(0, span.TotalSeconds), MidpointRounding.AwayFromZero);
        if (s >= 86_400) return $"{s / 86_400}d {s % 86_400 / 3_600}h";
        if (s >= 3_600) return $"{s / 3_600}h {s % 3_600 / 60}m";
        if (s >= 60) return $"{s / 60}m";
        return $"{s}s";
    }

    /// <summary>The wait a used-up plan window calls for (its reset time when the reply names one), past the hour a plain
    /// Retry-After is held to — a five-hour window that resets in three hours is waited out. Null for anything else.</summary>
    private static TimeSpan? UsageHint(Exception error)
    {
        if (UsageLimitOf(error) is not { } limit) return null;
        if (error is LlmException { RetryAfter: { } named })
        {
            var wait = named > limit.Wait ? named : limit.Wait;
            if (wait < TimeSpan.Zero) wait = TimeSpan.Zero;
            return wait < LongestUsageWait ? wait : LongestUsageWait;
        }
        return limit.Wait;
    }

    /// <summary>The status line for a used-up plan window, or null for anything else.</summary>
    private static string? UsageReasonOf(Exception error) =>
        error is LlmException llm && UsageLimitOf(error) is { } limit ? UsageReason(limit, llm.StatusCode) : null;
}
