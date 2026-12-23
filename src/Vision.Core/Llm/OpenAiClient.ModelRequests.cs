namespace Vision.Core;

// MARK: - Many chats on one server: stalls, rate limits, request slots
//
// Once a reply has started, a stream that goes quiet for StreamIdleLimit (longer on a server that needed it: IdleLimits) is
// cut and retried, rather than waiting out the ten-minute per-line timer (which also stops counting while the PC sleeps).
// A refusal that says how long to wait (Retry-After, a rate limit's reset, a used-up quota) becomes a throttle, and every
// chat on the same route and key waits with it (RouteCooldown).

public sealed partial class OpenAiClient
{
    /// <summary>How long a reply that has started may go without a byte before it is given up on and retried. The long
    /// <see cref="IdleTimeout"/> is only for the silent prefill before the first output; a stream that stops mid-reply (a
    /// server that died, a socket left half-open by sleep or a network change) is otherwise indistinguishable from a working
    /// one for ten minutes. A test hook as much as a setting.</summary>
    public static TimeSpan StreamIdleLimit { get; set; } = TimeSpan.FromSeconds(150);

    /// <summary>What the silent-stream error's reason starts with (<see cref="FailoverClient"/> reads it as a timeout).</summary>
    internal const string SilentStreamPrefix = "no data from the server for";

    /// <summary>The mid-reply limit in force per server: <see cref="StreamIdleLimit"/>, lengthened on a server whose replies
    /// the watchdog had to cut (see <see cref="StreamIdleLimits"/>). Never above the prefill timer (clamped again at use:
    /// <see cref="IdleTimeout"/> can be changed).</summary>
    internal static readonly StreamIdleLimits IdleLimits = new(TimeSpan.FromSeconds(600));

    /// <summary>Which server a reply's silence is judged by: its host and port, whatever the model or key.</summary>
    internal static string IdleKey(ProviderProfile profile) => ModelRequestGate.Key(profile);

    /// <summary>How long every chat on a route pauses after a plain 429 that named no wait.</summary>
    internal static readonly TimeSpan PlainThrottlePause = TimeSpan.FromSeconds(10);

    /// <summary>How long every chat on a route pauses after a used-up quota whose server named no wait. Shorter than the
    /// fifteen minutes the refused chat waits (<see cref="RequestRetry.QuotaWait"/>), which is only a guess: once someone
    /// tops the account up, a message sent again must not be refused unsent for a quarter of an hour.</summary>
    internal static readonly TimeSpan QuotaHold = TimeSpan.FromSeconds(60);

    /// <summary>A response's headers (content headers included) by name, any case; repeated values joined with commas.</summary>
    internal static Dictionary<string, string> HeaderMap(HttpResponseMessage response)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in response.Headers) map[name] = string.Join(",", values);
        foreach (var (name, values) in response.Content.Headers) map[name] = string.Join(",", values);
        return map;
    }

    /// <summary>A refused reply as a throttle with a wait, when it is one: a 429 or 503 whose headers name a wait
    /// (Retry-After, a used-up rate limit's reset), or a 429 saying the quota is used up (a long fixed wait, unless the
    /// server named a longer one). Null for anything else, which stays an ordinary HTTP error. <paramref name="message"/>
    /// keeps a provider's own wording.</summary>
    internal static LlmException? Throttle(int status, IReadOnlyDictionary<string, string> headers, string body, DateTimeOffset now,
                                          string? message = null)
    {
        if (status is not (429 or 503)) return null;
        // A used-up plan window (Kimi Code's five-hour or weekly limit): wait until it resets — the time the reply or its headers
        // name, else the window's own probe interval — past the hour a plain Retry-After is held to.
        if (status == 429 && RequestRetry.UsageLimitIn(body, now) is { } limit)
        {
            var asked = RequestRetry.RetryAfter(headers, now) is { } header && header > limit.Wait ? header : limit.Wait;
            return LlmException.Throttled(status, asked < RequestRetry.LongestUsageWait ? asked : RequestRetry.LongestUsageWait, body, message);
        }
        var named = RequestRetry.RetryAfter(headers, now) is { } wait ? (wait > RequestRetry.LongestHint ? RequestRetry.LongestHint : wait) : (TimeSpan?)null;
        if (status == 429 && RequestRetry.IsQuotaExhausted(body))
        {
            var longest = named is { } n && n > RequestRetry.QuotaWait ? n : RequestRetry.QuotaWait;
            return LlmException.Throttled(status, longest, body, message);
        }
        return named is null ? null : LlmException.Throttled(status, named, body, message);
    }

    /// <summary>How long a throttle holds every chat on the route: the wait the server named, else (a used-up quota) a short
    /// pause.</summary>
    internal static TimeSpan? SharedHold(LlmException throttled, IReadOnlyDictionary<string, string> headers, DateTimeOffset now)
    {
        if (throttled.RetryAfter is not { } wait) return null;
        if (RequestRetry.RetryAfter(headers, now) is { } named) return named > RequestRetry.LongestHint ? RequestRetry.LongestHint : named;
        return wait < QuotaHold ? wait : QuotaHold;
    }

    /// <summary>After a refusal on <paramref name="profile"/>'s route: the throttle to throw (every chat on the route and key
    /// waits too), or null — when a plain 429 named no wait, every chat pauses briefly anyway, so the others don't each run
    /// into the same limit a moment later.</summary>
    internal static LlmException? ThrottleAndHold(ProviderProfile profile, int status, IReadOnlyDictionary<string, string> headers,
                                                  string body, string? message = null)
    {
        var now = DateTimeOffset.UtcNow;
        var key = RouteCooldown.Key(profile);
        if (Throttle(status, headers, body, now, message) is { } throttled)
        {
            if (SharedHold(throttled, headers, now) is { } hold) RouteCooldown.Shared.HoldFor(key, hold, status, body, now);
            return throttled;
        }
        if (status == 429) RouteCooldown.Shared.HoldFor(key, PlainThrottlePause, 429, body, now);
        return null;
    }

    /// <summary>Cancel a request's token from a watchdog, which may run after the request ended and disposed it.</summary>
    internal static void CancelQuietly(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (Exception)
        {
            // Disposed (the request is over), or a callback of the HTTP stack threw: either way the stream is done.
        }
    }

    /// <summary>Another chat on this route was just told to slow down: the refusal to wait with it, instead of sending one
    /// more request into the limit. Null when the route is free.</summary>
    internal static LlmException? WhileCoolingDown(ProviderProfile profile) =>
        RouteCooldown.Shared.Active(RouteCooldown.Key(profile)) is { } hold ? RouteCooldown.Refusal(hold) : null;
}
