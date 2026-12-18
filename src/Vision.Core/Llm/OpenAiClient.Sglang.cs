using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vision.Core;

// MARK: - SGLang's context-length routes, remembered when a server isn't SGLang
//
// When /models gives no window, a server you run is asked SGLang's own routes (get_model_info and get_server_info, at the
// endpoint path and at the server root, 6 s each). Ollama, LM Studio and llama.cpp answer all four without a window, and the
// probe runs before turns, so a server that answered every one of them without a context length is remembered as "not
// SGLang" for ten minutes (keyed by its base URL, at most 64 servers) and not asked again meanwhile. A server that couldn't be
// reached, timed out, or answered with a server error (a box swapping or loading its model answers 502/503 for a while) says
// nothing about what it is, so it is never remembered. The same rule as Vision for macOS's notSGLang cache.

public sealed partial class OpenAiClient
{
    /// <summary>How long a server that answered the SGLang routes without a context length isn't asked them again.</summary>
    public static readonly TimeSpan NotSglangFor = TimeSpan.FromMinutes(10);

    /// <summary>How many servers are remembered as not SGLang (the oldest is forgotten first).</summary>
    public const int NotSglangCapacity = 64;

    private static readonly Lock NotSglangLock = new();

    /// <summary>Base URL (trailing '/' trimmed) → when it was found not to be SGLang. Guarded by <see cref="NotSglangLock"/>.</summary>
    private static readonly Dictionary<string, DateTimeOffset> NotSglang = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The clock the cache is timed on (tests move it).</summary>
    internal static Func<DateTimeOffset> SglangClock { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>Forget a server remembered as not SGLang, or every one (tests: the cache is shared by every client).</summary>
    internal static void ForgetNotSglang(string? baseUrl = null)
    {
        lock (NotSglangLock)
        {
            if (baseUrl is null) NotSglang.Clear();
            else NotSglang.Remove(baseUrl.TrimEnd('/'));
        }
    }

    private string SglangKey => Profile.BaseUrl.TrimEnd('/');

    /// <summary>Whether this client's server is remembered as not SGLang (an expired entry is dropped).</summary>
    private bool RememberedNotSglang()
    {
        var key = SglangKey;
        lock (NotSglangLock)
        {
            if (!NotSglang.TryGetValue(key, out var at)) return false;
            if (SglangClock() - at < NotSglangFor) return true;
            NotSglang.Remove(key);
            return false;
        }
    }

    private void RememberNotSglang()
    {
        var key = SglangKey;
        lock (NotSglangLock)
        {
            if (!NotSglang.ContainsKey(key) && NotSglang.Count >= NotSglangCapacity)
            {
                var oldest = NotSglang.MinBy(e => e.Value).Key;
                NotSglang.Remove(oldest);
            }
            NotSglang[key] = SglangClock();
        }
    }

    /// <summary>SGLang-specific metadata routes. They live at the server root, but the base URL
    /// usually ends in /v1 (and behind a proxy the root may belong to something else entirely,
    /// which answers HTML — ignored), so try both.</summary>
    private async Task<int?> SglangContextLengthAsync(CancellationToken cancellationToken)
    {
        if (RememberedNotSglang()) return null;
        var root = StrippingV1(Profile.BaseUrl);
        string[] candidates =
        [
            Profile.Endpoint("get_model_info"), root + "/get_model_info",
            Profile.Endpoint("get_server_info"), root + "/get_server_info",
        ];
        var allAnswered = true;
        foreach (var candidate in candidates)
        {
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var url)) continue;
            var (obj, status) = await ProbeJsonAsync(url, TimeSpan.FromSeconds(6), cancellationToken).ConfigureAwait(false);
            // Unreachable or timed out, or a server error: nothing is learned about what the server is.
            if (status is null or >= 500) allAnswered = false;
            if (obj is null) continue;
            if (JsonNumbers.Positive(obj, "context_len") is { } a) return a;
            if (JsonNumbers.Positive(obj, "context_length") is { } b) return b;
        }
        if (allAnswered && !cancellationToken.IsCancellationRequested) RememberNotSglang();
        return null;
    }

    /// <summary>GET <paramref name="url"/>: its JSON object (2xx only) and its status — null when the request threw or timed
    /// out. The caller's own cancellation is rethrown.</summary>
    private async Task<(JsonObject? Body, int? Status)> ProbeJsonAsync(Uri url, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyHeaders(req);
            using var response = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode) return (null, status);
            try
            {
                var text = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                return (JsonNode.Parse(text) as JsonObject, status);
            }
            catch (JsonException)
            {
                return (null, status); // an HTML page from whatever owns the root: it answered, without a window
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, null);
        }
    }
}
