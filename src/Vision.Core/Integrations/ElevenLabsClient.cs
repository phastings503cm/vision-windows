using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Vision.Core;

// MARK: - ElevenLabs
//
// Text to speech with the user's ElevenLabs key: the account check Settings runs (GET /v1/user/subscription, which also
// says how many characters are left), the voice list (GET /v2/voices) and speech itself (POST /v1/text-to-speech/{voice_id},
// which answers with the audio). The key travels in the xi-api-key header and nowhere else. The legacy default voices
// (George, Rachel, ...) expire at the end of 2026, so no voice id is hard-coded except the fallback, one of ElevenLabs'
// suggested replacements; a voice picker lists the account's own voices. The same calls as Vision for macOS
// (ElevenLabsClient.swift).

/// <summary>One voice the account can use. Kept as JSON <c>{"id","name","category"}</c> where a list is remembered.</summary>
public sealed record ElevenLabsVoice(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("category")] string? Category = null);

/// <summary>A speech model ElevenLabs offers, with the most characters one request may carry.</summary>
public sealed record ElevenLabsModel(string Id, string Name, int CharacterLimit);

/// <summary>What the account check found.</summary>
public sealed record ElevenLabsAccount(string? Tier = null, string? Status = null, long? CharactersUsed = null, long? CharacterLimit = null,
                                       DateTimeOffset? ResetsAt = null, bool LimitedKey = false)
{
    /// <summary>"Creator plan · 12,000 of 275,000 characters used · resets Jan 3, 2027".</summary>
    public string Summary
    {
        get
        {
            if (LimitedKey) return "The key works. It may not read the account, so its plan and characters aren't shown.";
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(Tier)) parts.Add($"{char.ToUpperInvariant(Tier[0])}{Tier[1..]} plan");
            if (CharactersUsed is { } used && CharacterLimit is { } limit) parts.Add($"{Fmt.N(used)} of {Fmt.N(limit)} characters used");
            if (ResetsAt is { } resets) parts.Add($"resets {IntegrationHttp.Date(resets)}");
            if (Status is { } status && status is not ("active" or "free" or "trialing")) parts.Add($"status: {status}");
            return parts.Count == 0 ? "The key works." : string.Join(" · ", parts);
        }
    }
}

public sealed class ElevenLabsClient
{
    public const string Service = "ElevenLabs";
    public static readonly Uri DefaultBaseUrl = new("https://api.elevenlabs.io");

    /// <summary>The speech models offered, fastest and cheapest first. The deprecated turbo ids are left out.</summary>
    public static IReadOnlyList<ElevenLabsModel> Models { get; } =
    [
        new("eleven_flash_v2_5", "Flash v2.5 (fast, half price)", 40_000),
        new("eleven_v4_turbo", "v4 Turbo (fast, expressive)", 40_000),
        new("eleven_v4", "v4 (best quality)", 100_000),
        new("eleven_multilingual_v2", "Multilingual v2 (steady long-form)", 10_000),
        new("eleven_v3", "v3", 5_000),
    ];

    public const string DefaultModel = "eleven_flash_v2_5";
    /// <summary>Eldrin: ElevenLabs' suggested replacement for George, used when no voice was chosen.</summary>
    public static readonly ElevenLabsVoice FallbackVoice = new("6WwXjDDEMyNmFG95zycZ", "Eldrin", "premade");
    public const string DefaultFormat = "mp3_44100_128";

    private readonly HttpClient _http;

    public string Key { get; }
    public Uri BaseUrl { get; }

    /// <param name="handler">Replaces the network (tests).</param>
    public ElevenLabsClient(string key, HttpMessageHandler? handler = null, Uri? baseUrl = null)
    {
        Key = (key ?? "").Trim();
        BaseUrl = baseUrl ?? DefaultBaseUrl;
        _http = IntegrationHttp.For(handler);
    }

    /// <summary>The most characters <paramref name="model"/> takes in one request (the smallest limit for one it doesn't know).</summary>
    public static int CharacterLimit(string? model) => Models.FirstOrDefault(m => m.Id == model)?.CharacterLimit ?? 5_000;

    // MARK: Requests

    private HttpRequestMessage Request(string path, string? query = null, HttpMethod? method = null)
    {
        var url = BaseUrl.ToString().TrimEnd('/') + "/" + path + (query is null ? "" : "?" + query);
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("xi-api-key", Key);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    internal HttpRequestMessage SubscriptionRequest() => Request("v1/user/subscription");

    internal HttpRequestMessage ModelsRequest() => Request("v1/models");

    internal HttpRequestMessage VoicesRequest(int pageSize = 100, string? nextPageToken = null)
    {
        var query = "page_size=" + Math.Clamp(pageSize, 1, 100);
        if (nextPageToken is not null) query += "&next_page_token=" + Uri.EscapeDataString(nextPageToken);
        return Request("v2/voices", query);
    }

    internal HttpRequestMessage SpeechRequest(string text, string voiceId, string model = DefaultModel, string format = DefaultFormat)
    {
        var request = Request("v1/text-to-speech/" + Uri.EscapeDataString(voiceId), "output_format=" + Uri.EscapeDataString(format), HttpMethod.Post);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("audio/mpeg"));
        var body = new JsonObject { ["model_id"] = model, ["text"] = text };
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return request;
    }

    // MARK: Calls

    /// <summary>Check the key: the account's plan and characters, or — for a key that may not read the account — that it
    /// works at all (GET /v1/models).</summary>
    public async Task<ElevenLabsAccount> CheckAsync(CancellationToken cancellationToken = default)
    {
        if (Key.Length == 0) throw new IntegrationException("No ElevenLabs key is saved.");
        try
        {
            var answer = await IntegrationHttp.SendAsync(_http, SubscriptionRequest(), Service, IntegrationHttp.ApiLimit, cancellationToken).ConfigureAwait(false);
            return Account(answer.Body);
        }
        catch (IntegrationException error) when (error.Status == 403)
        {
            // A key limited to some endpoints can be refused the account and still make speech.
            await IntegrationHttp.SendAsync(_http, ModelsRequest(), Service, IntegrationHttp.ApiLimit, cancellationToken).ConfigureAwait(false);
            return new ElevenLabsAccount(LimitedKey: true);
        }
    }

    internal static ElevenLabsAccount Account(byte[] body)
    {
        var json = IntegrationHttp.Json(body) ?? new JsonObject();
        var reset = IntegrationHttp.Double(json["next_character_count_reset_unix"]);
        return new ElevenLabsAccount(
            IntegrationHttp.String(json["tier"]),
            IntegrationHttp.String(json["status"]),
            IntegrationHttp.Number(json["character_count"]),
            IntegrationHttp.Number(json["character_limit"]),
            reset is { } seconds && Math.Abs(seconds) < 253_402_300_799 ? DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000)) : null);
    }

    /// <summary>Every voice the account can use (up to <paramref name="maxPages"/> pages of 100), by name.</summary>
    public async Task<IReadOnlyList<ElevenLabsVoice>> VoicesAsync(int maxPages = 5, CancellationToken cancellationToken = default)
    {
        if (Key.Length == 0) throw new IntegrationException("No ElevenLabs key is saved.");
        var found = new List<ElevenLabsVoice>();
        string? token = null;
        for (var page = 0; page < Math.Max(1, maxPages); page++)
        {
            var answer = await IntegrationHttp.SendAsync(_http, VoicesRequest(nextPageToken: token), Service, IntegrationHttp.ApiLimit, cancellationToken)
                .ConfigureAwait(false);
            var (voices, more, next) = VoicesPage(answer.Body);
            found.AddRange(voices);
            if (!more || next is null || next == token) break;
            token = next;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return found.Where(v => seen.Add(v.Id)).OrderBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    internal static (IReadOnlyList<ElevenLabsVoice> Voices, bool More, string? Next) VoicesPage(byte[] body)
    {
        var json = IntegrationHttp.Json(body) ?? new JsonObject();
        var voices = new List<ElevenLabsVoice>();
        if (json["voices"] is JsonArray entries)
        {
            foreach (var entry in entries.OfType<JsonObject>())
            {
                if (IntegrationHttp.String(entry["voice_id"]) is not { Length: > 0 } id) continue;
                voices.Add(new ElevenLabsVoice(id, IntegrationHttp.String(entry["name"]) ?? id, IntegrationHttp.String(entry["category"])));
            }
        }
        var more = json["has_more"] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
        return (voices, more, IntegrationHttp.String(json["next_page_token"]));
    }

    /// <summary>Speech for <paramref name="text"/> as audio (MP3 unless <paramref name="format"/> says otherwise). Text past
    /// the model's limit is cut at the last sentence that fits.</summary>
    public async Task<byte[]> SpeechAsync(string text, string? voiceId, string? model, string format = DefaultFormat,
                                          CancellationToken cancellationToken = default)
    {
        if (Key.Length == 0) throw new IntegrationException("No ElevenLabs key is saved.");
        var chosenModel = string.IsNullOrEmpty(model) ? DefaultModel : model;
        var voice = string.IsNullOrEmpty(voiceId) ? FallbackVoice.Id : voiceId;
        var fitted = Fit(text, CharacterLimit(chosenModel));
        if (fitted.Length == 0) throw new IntegrationException("There's no text to speak.");
        var answer = await IntegrationHttp.SendAsync(_http, SpeechRequest(fitted, voice, chosenModel, format), Service, IntegrationHttp.DownloadLimit,
            cancellationToken).ConfigureAwait(false);
        if (answer.Body.Length == 0) throw new IntegrationException("ElevenLabs sent back no audio.");
        return answer.Body;
    }

    /// <summary><paramref name="text"/>, cut to at most <paramref name="limit"/> characters at the end of a sentence where
    /// there is one in its second half.</summary>
    internal static string Fit(string? text, int limit)
    {
        var trimmed = (text ?? "").Trim();
        if (trimmed.Length <= limit) return trimmed;
        var head = TextUtil.Prefix(trimmed, limit);
        var end = head.LastIndexOfAny(['.', '!', '?', '\n']);
        return end > limit / 2 ? head[..(end + 1)] : head;
    }
}
