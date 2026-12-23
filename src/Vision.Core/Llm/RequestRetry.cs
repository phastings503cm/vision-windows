using System.Globalization;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;

namespace Vision.Core;

// MARK: - Retrying model calls
//
// A model server on the desk (the Spark) goes away for ordinary reasons: it is swapping models
// (minutes), restarting, loading a model cold (~11 min for a big one), prefilling a huge context
// slower than the idle timeout, or simply overloaded. None of those should kill a chat turn, a
// /goal, or a week-long task queue. So a model call that fails for a reason that can fix itself is
// retried — with backoff, indefinitely — until the server answers or the user presses Stop
// (cancellation ends the wait at once). Failures that can't fix themselves (a malformed request,
// bad credentials, a bad URL) surface immediately instead of spinning.

/// <summary>How a failed model call should be handled.</summary>
public abstract record RetryDisposition
{
    /// <summary>Surface the error now; trying again cannot help.</summary>
    public sealed record Fail : RetryDisposition;
    /// <summary>The server is unreachable, slow, restarting or busy: retry until it answers.</summary>
    public sealed record UntilAvailable : RetryDisposition;
    /// <summary>The server answered but choked on this request (HTTP 500): often transient (an OOM, a
    /// worker restart), sometimes deterministic — retry a bounded number of times, then surface it.</summary>
    public sealed record Limited(int Times) : RetryDisposition;
}

/// <summary>Retry settings for an engine's model calls.</summary>
public sealed partial record RetryPolicy
{
    /// <summary>False disables retrying entirely (every failure surfaces at once).</summary>
    public bool Enabled { get; init; } = true;
    /// <summary>How long to wait before retry attempt n (1-based).</summary>
    public Func<int, TimeSpan> Delay { get; init; } = RequestRetry.Backoff;
    /// <summary>Give up (surface the error) after this many failures in a row, whatever their kind. Null =
    /// keep retrying transient failures for as long as it takes. A subagent on a multi-server fleet sets
    /// this so a dead server hands its task to another instead of being waited on for ever.</summary>
    public int? MaxFailures { get; init; }
    /// <summary>Give up (surface the error) rather than wait longer than this before another try: a server can ask for an hour,
    /// a used-up plan for days. Null = wait as long as it takes. A subagent that can move to another server sets this.</summary>
    public TimeSpan? LongestWait { get; init; }

    /// <summary>Retry transient failures indefinitely with the standard backoff.</summary>
    public static RetryPolicy Standard { get; } = new();
    /// <summary>Never retry.</summary>
    public static RetryPolicy Off { get; } = new() { Enabled = false };

    /// <summary>Whether to try again after the <paramref name="attempt"/>-th consecutive failure (1-based).</summary>
    public bool ShouldRetry(Exception error, int attempt)
    {
        if (!Enabled) return false;
        // "Wait out usage limits" off: a used-up plan window ends the turn at once (RequestRetry.UsageLimits.cs).
        if (!WaitsOutUsageLimits && RequestRetry.UsageLimitOf(error) is not null) return false;
        return RequestRetry.Disposition(error) switch
        {
            RetryDisposition.UntilAvailable => true,
            RetryDisposition.Limited limited => attempt <= limited.Times,
            _ => false,
        };
    }
}

public static partial class RequestRetry
{
    /// <summary>Backoff: 2s, 4s, 8s, 16s, then every 30s for as long as it takes.</summary>
    public static TimeSpan Backoff(int attempt)
    {
        var n = Math.Max(1, attempt);
        return n >= 5 ? TimeSpan.FromSeconds(30) : TimeSpan.FromSeconds(1 << n);
    }

    /// <summary>How many times an HTTP 500 is retried before it is reported.</summary>
    public const int ServerErrorRetries = 8;

    // MARK: How long to wait

    /// <summary>How long a used-up quota ("insufficient_quota", a plan's "usage limit reached, resets in 5 hours") is left
    /// alone before trying again. It won't heal in seconds, and twenty chats asking every 30 s for hours is pointless traffic;
    /// unattended work still resumes on its own once the window resets.</summary>
    public static readonly TimeSpan QuotaWait = TimeSpan.FromMinutes(15);

    /// <summary>The longest wait a server's hint is taken at: a bad header must not park a chat for a day.</summary>
    public static readonly TimeSpan LongestHint = TimeSpan.FromHours(1);

    /// <summary>The wait before the next attempt: the policy's backoff, or what the server (or another chat on the same
    /// route) asked for if that is longer, spread by ±20% so twenty chats that failed together don't retry in lockstep —
    /// but never shorter than the server's own wait, since trying before it only earns another refusal (and the shared
    /// cool-down would refuse it anyway). <paramref name="jitter"/> is a test hook (0.8–1.2; random by default).</summary>
    public static TimeSpan Wait(TimeSpan backoff, Exception error, double? jitter = null)
    {
        var spread = Math.Clamp(jitter ?? 0.8 + Random.Shared.NextDouble() * 0.4, 0.8, 1.2);
        var asked = Hint(error) is { } hint && hint > TimeSpan.Zero ? hint : TimeSpan.Zero;
        var floor = backoff > asked ? backoff : asked;
        if (floor < TimeSpan.Zero) floor = TimeSpan.Zero;
        var spreadOut = floor * spread;
        return spreadOut > asked ? spreadOut : asked;
    }

    /// <summary>The wait an error itself asks for, if any: a throttled reply's Retry-After, or the long wait of a used-up
    /// quota when the server named no time.</summary>
    public static TimeSpan? Hint(Exception error)
    {
        if (error is not LlmException llm) return null;
        // A used-up plan window: the wait it calls for, past the hour a plain Retry-After is held to (RequestRetry.UsageLimits.cs).
        if (UsageHint(error) is { } usage) return usage;
        if (llm.RetryAfter is { } wait) return wait < TimeSpan.Zero ? TimeSpan.Zero : wait > LongestHint ? LongestHint : wait;
        if (llm is { Kind: LlmErrorKind.Http, StatusCode: 429, Permanent: false } && IsQuotaExhausted(llm.Body)) return QuotaWait;
        return null;
    }

    /// <summary>Gemini's per-minute limits, Bedrock's tokens-per-minute and the like: they heal in seconds.</summary>
    private static readonly string[] ShortWindow =
    [
        "per minute", "per second", "per-minute", "per-second", "/min", "tokens per", "requests per",
        "retry in", "retrydelay", "perminute", "persecond",
    ];

    /// <summary>Whether a 429's body says the quota or plan allowance is used up (as opposed to "slow down"): OpenAI's
    /// <c>insufficient_quota</c>, "You exceeded your current quota", a coding plan's "usage limit … resets …". A per-minute
    /// or per-second quota (Bedrock's tokens-per-minute, "quota exceeded for requests per minute") heals in seconds and is
    /// not one.</summary>
    public static bool IsQuotaExhausted(string body)
    {
        var text = body.ToLowerInvariant();
        if (text.Contains("insufficient_quota", StringComparison.Ordinal)) return true;
        // Gemini words its per-minute limits as "You exceeded your current quota" too, and says to retry in seconds
        // ("Please retry in 41.37s", a RetryInfo retryDelay): those heal in seconds.
        if (ShortWindow.Any(word => text.Contains(word, StringComparison.Ordinal))) return false;
        if (text.Contains("exceeded your current quota", StringComparison.Ordinal)) return true;
        return (text.Contains("usage limit", StringComparison.Ordinal) || text.Contains("quota", StringComparison.Ordinal))
               && text.Contains("reset", StringComparison.Ordinal);
    }

    /// <summary>The wait a Retry-After header asks for: a number of seconds, or an HTTP date (a date in the past means
    /// now). Null when there is none or it can't be read.</summary>
    public static TimeSpan? RetryAfter(string? header, DateTimeOffset now)
    {
        var text = header?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
            return double.IsFinite(seconds) && seconds >= 0 && seconds < TimeSpan.MaxValue.TotalSeconds ? TimeSpan.FromSeconds(seconds) : null;
        if (DateTimeOffset.TryParseExact(text, HttpDates, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal | DateTimeStyles.AllowInnerWhite, out var date))
            return date > now ? date - now : TimeSpan.Zero;
        return null;
    }

    /// <summary>RFC 9110's three date forms: IMF-fixdate, RFC 850, and asctime.</summary>
    private static readonly string[] HttpDates =
    [
        "ddd, dd MMM yyyy HH:mm:ss 'GMT'", "ddd, d MMM yyyy HH:mm:ss 'GMT'", "dddd, dd-MMM-yy HH:mm:ss 'GMT'",
        "ddd MMM d HH:mm:ss yyyy", "ddd MMM dd HH:mm:ss yyyy",
    ];

    /// <summary>The wait a refused reply's headers ask for: Retry-After (also as retry-after-ms), else the reset time of
    /// whichever OpenAI-style rate limit is used up (x-ratelimit-remaining-requests: 0 with x-ratelimit-reset-requests: 6m0s,
    /// and the same for tokens). Header names are matched without regard to case.</summary>
    public static TimeSpan? RetryAfter(IReadOnlyDictionary<string, string> headers, DateTimeOffset now)
    {
        var lower = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in headers) lower[name] = value;
        if (lower.TryGetValue("retry-after-ms", out var ms)
            && double.TryParse(ms.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var millis)
            && double.IsFinite(millis) && millis >= 0 && millis / 1000 < TimeSpan.MaxValue.TotalSeconds)
            return TimeSpan.FromMilliseconds(millis);
        if (RetryAfter(lower.GetValueOrDefault("retry-after"), now) is { } named) return named;
        TimeSpan? reset = null;
        foreach (var kind in new[] { "requests", "tokens" })
        {
            if (!lower.TryGetValue($"x-ratelimit-remaining-{kind}", out var remaining)
                || !double.TryParse(remaining.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var left) || left != 0)
                continue;
            if (lower.TryGetValue($"x-ratelimit-reset-{kind}", out var text) && Duration(text) is { } wait)
                reset = reset is { } longest && longest > wait ? longest : wait;
        }
        return reset;
    }

    /// <summary>A rate-limit reset written as a duration: "20ms", "1.5s", "6m0s", "1h2m3s", or plain seconds.</summary>
    internal static TimeSpan? Duration(string text)
    {
        text = text.Trim().ToLowerInvariant();
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var plain))
            return double.IsFinite(plain) && plain >= 0 && plain < TimeSpan.MaxValue.TotalSeconds ? TimeSpan.FromSeconds(plain) : null;
        double total = 0;
        var number = new StringBuilder();
        var matched = false;
        var index = 0;
        while (index < text.Length)
        {
            var ch = text[index];
            if (char.IsAsciiDigit(ch) || ch == '.')
            {
                number.Append(ch);
                index++;
                continue;
            }
            if (!double.TryParse(number.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) return null;
            if (string.CompareOrdinal(text, index, "ms", 0, 2) == 0)
            {
                total += value / 1000;
                index += 2;
            }
            else
            {
                switch (ch)
                {
                    case 'h': total += value * 3600; break;
                    case 'm': total += value * 60; break;
                    case 's': total += value; break;
                    default: return null;
                }
                index++;
            }
            number.Clear();
            matched = true;
        }
        return matched && number.Length == 0 && double.IsFinite(total) && total < TimeSpan.MaxValue.TotalSeconds
            ? TimeSpan.FromSeconds(total)
            : null;
    }

    /// <summary>Classify a model-call failure.</summary>
    public static RetryDisposition Disposition(Exception error)
    {
        // A used-up plan window heals by waiting, whatever status it came with (Kimi Code sends some as a 403) and however a
        // provider's explanation marked it.
        if (error is not OperationCanceledException && UsageLimitOf(error) is not null) return new RetryDisposition.UntilAvailable();
        switch (error)
        {
            case OperationCanceledException:
            case LlmException { Permanent: true }:
                return new RetryDisposition.Fail();
            case LlmException llm:
                return llm.Kind switch
                {
                    LlmErrorKind.NoModel or LlmErrorKind.Unsupported or LlmErrorKind.Overflow => new RetryDisposition.Fail(),
                    // Unreachable, or the stream was cut off mid-reply — unless the connection failed
                    // for a reason time won't fix (an untrusted certificate, rejected credentials).
                    LlmErrorKind.Connection => llm.InnerException is { } inner && Permanent(inner)
                        ? new RetryDisposition.Fail()
                        : new RetryDisposition.UntilAvailable(),
                    LlmErrorKind.Sse => new RetryDisposition.UntilAvailable(),
                    _ => HttpStatus(llm.StatusCode, llm.Body),
                };
            case HttpRequestException http:
                return Permanent(http) ? new RetryDisposition.Fail() : new RetryDisposition.UntilAvailable();
            case IOException or SocketException or TimeoutException:
                // Socket-level failures (connection reset/refused) that escape the client's mapping.
                return new RetryDisposition.UntilAvailable();
            default:
                return new RetryDisposition.Fail();
        }
    }

    /// <summary>Connection failures that retrying can't fix.</summary>
    private static bool Permanent(Exception error)
    {
        for (var e = error; e is not null; e = e.InnerException)
        {
            if (e is AuthenticationException) return true; // the server's certificate isn't trusted
            if (e is HttpRequestException { HttpRequestError: HttpRequestError.UserAuthenticationError
                                                           or HttpRequestError.ConfigurationLimitExceeded })
                return true;
            if (e is UriFormatException or NotSupportedException) return true; // a bad URL / scheme
        }
        return false;
    }

    public static RetryDisposition HttpStatus(int code, string body)
    {
        switch (code)
        {
            case 408 or 409 or 425 or 429 or 502 or 503 or 504 or 507 or (>= 520 and <= 524) or 529 or 598 or 599:
                // Timeout, overloaded, gateway can't reach the model (nginx in front of a server that
                // is down or restarting).
                return new RetryDisposition.UntilAvailable();
            case 500:
                return new RetryDisposition.Limited(ServerErrorRetries);
            case 404:
            {
                // "The model `x` does not exist" while the Spark swaps models: the route re-resolves
                // between attempts, so this heals itself.
                var lower = body.ToLowerInvariant();
                if (lower.Contains("model")
                    && (lower.Contains("not found") || lower.Contains("does not exist") || lower.Contains("not exist")
                        || lower.Contains("unknown") || lower.Contains("not loaded") || lower.Contains("loading")))
                    return new RetryDisposition.UntilAvailable();
                return new RetryDisposition.Fail();
            }
            case 400:
            {
                // A few servers say "still loading" with a 400.
                var lower = body.ToLowerInvariant();
                if (lower.Contains("loading model") || lower.Contains("model is loading") || lower.Contains("model is not loaded")
                    || lower.Contains("server is starting") || lower.Contains("not ready"))
                    return new RetryDisposition.UntilAvailable();
                return new RetryDisposition.Fail();
            }
            default:
                return code >= 500 ? new RetryDisposition.Limited(ServerErrorRetries) : new RetryDisposition.Fail();
        }
    }

    /// <summary>A short, plain reason for the status line ("timed out", "server unreachable").</summary>
    public static string Reason(Exception error)
    {
        if (UsageReasonOf(error) is { } usage) return usage;
        switch (error)
        {
            case LlmException { IsThrottled: true } throttled:
                return IsQuotaExhausted(throttled.Body)
                    ? $"the usage quota is used up for now (HTTP {throttled.StatusCode})"
                    : $"the server is limiting requests (HTTP {throttled.StatusCode})";
            case LlmException { Kind: LlmErrorKind.Http } http:
            {
                var snippet = http.Body.Trim().Replace("\r", " ").Replace('\n', ' ');
                return snippet.Length == 0 ? $"HTTP {http.StatusCode}" : $"HTTP {http.StatusCode}: {TextUtil.Prefix(snippet, 80)}";
            }
            case LlmException { Kind: LlmErrorKind.Sse } sse:
                return $"stream cut off ({TextUtil.Prefix(Detail(sse.Message), 80)})";
            case LlmException { Kind: LlmErrorKind.Connection } connection:
                return $"server unreachable ({TextUtil.Prefix(Detail(connection.Message), 80)})";
            case LlmException llm:
                return llm.Message;
            case TimeoutException:
                return "the request timed out";
            case HttpRequestException http:
                return http.HttpRequestError switch
                {
                    HttpRequestError.NameResolutionError => "the server's address can't be found",
                    HttpRequestError.ConnectionError => "the server refused the connection",
                    HttpRequestError.SecureConnectionError => "the secure connection failed",
                    HttpRequestError.ResponseEnded => "the connection dropped",
                    HttpRequestError.InvalidResponse => "the server sent a bad response",
                    _ => http.Message,
                };
            case IOException or SocketException:
                return "the connection dropped";
            default:
                return error.Message;
        }
    }

    /// <summary>The "(why)" inside an LlmException's user-facing sentence, when it has one.</summary>
    private static string Detail(string message)
    {
        var open = message.IndexOf('(');
        var close = message.LastIndexOf(')');
        return open >= 0 && close > open ? message[(open + 1)..close] : message;
    }
}
