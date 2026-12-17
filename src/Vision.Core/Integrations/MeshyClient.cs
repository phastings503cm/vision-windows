using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Vision.Core;

// MARK: - Meshy
//
// 3D models with the user's Meshy key, through API v2 (https://api.meshy.ai/openapi/v2): the free balance check Settings
// runs, a one-call text-to-3D or image-to-3D task, polling the task until it is done, and downloading the model it made.
// v1 and the text-to-3D preview/refine steps stop working in March 2027, so neither is used. The key travels as
// Authorization: Bearer to Meshy's API only: the finished model comes from a signed URL on another host, which is fetched
// without it. The same calls as Vision for macOS (MeshyClient.swift).

/// <summary>The file formats a model can be saved in.</summary>
public enum MeshyFormat { Glb, Fbx, Obj, Usdz, Stl, ThreeMf }

public static class MeshyFormats
{
    public static IReadOnlyList<MeshyFormat> All { get; } =
        [MeshyFormat.Glb, MeshyFormat.Fbx, MeshyFormat.Obj, MeshyFormat.Usdz, MeshyFormat.Stl, MeshyFormat.ThreeMf];

    /// <summary>"glb", "fbx", "obj", "usdz", "stl", "3mf": the name Meshy uses, and the file's extension.</summary>
    public static string Raw(this MeshyFormat format) => format switch
    {
        MeshyFormat.Fbx => "fbx",
        MeshyFormat.Obj => "obj",
        MeshyFormat.Usdz => "usdz",
        MeshyFormat.Stl => "stl",
        MeshyFormat.ThreeMf => "3mf",
        _ => "glb",
    };

    public static MeshyFormat? FromRaw(string? raw) =>
        All.Cast<MeshyFormat?>().FirstOrDefault(f => string.Equals(f!.Value.Raw(), raw?.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>What a model is made from.</summary>
public abstract record MeshySource
{
    private MeshySource() { }

    /// <summary>Text to 3D: a description of the object (at most 800 characters).</summary>
    public sealed record Text(string Prompt) : MeshySource;

    /// <summary>Image to 3D: a public https URL or a data: URI (jpg, png or webp).</summary>
    public sealed record Image(string Url) : MeshySource;
}

/// <summary>What to make.</summary>
/// <param name="AiModel">latest (Meshy 7.5), meshy-7.1, meshy-6, meshy-6-lite. meshy-7 is no longer a geometry model.</param>
/// <param name="Texture">Paint the model (base colour, and PBR maps when <paramref name="Pbr"/>); off makes the bare mesh,
/// which costs less.</param>
public sealed record MeshyJob(MeshySource Source, string AiModel = "latest", bool Texture = true, string? TexturePrompt = null,
                              bool Pbr = false, MeshyFormat Format = MeshyFormat.Glb)
{
    /// <summary>The geometry models a call may name.</summary>
    public static IReadOnlyList<string> AiModels { get; } = ["latest", "meshy-7.1", "meshy-6", "meshy-6-lite"];

    /// <summary>The texture model sent with a textured task.</summary>
    public const string TextureModel = "meshy-7";

    /// <summary>Roughly what the task costs, in Meshy credits (Meshy's price list, December 2026).</summary>
    public int EstimatedCredits
    {
        get
        {
            var lite = AiModel == "meshy-6-lite";
            return Texture ? (lite ? 15 : 30) : (lite ? 5 : 20);
        }
    }

    /// <summary>The request body, its keys in order (as Vision for macOS sends them).</summary>
    internal JsonObject Body()
    {
        var body = new JsonObject { ["ai_model"] = AiModel };
        if (Texture && Pbr) body["enable_pbr"] = true;
        switch (Source)
        {
            case MeshySource.Image image:
                body["image_url"] = image.Url;
                break;
            case MeshySource.Text text:
                body["prompt"] = TextUtil.Prefix(text.Prompt, 800);
                break;
        }
        body["should_texture"] = Texture;
        body["target_formats"] = new JsonArray(Format.Raw());
        if (Texture)
        {
            body["texture_model"] = TextureModel;
            if (!string.IsNullOrEmpty(TexturePrompt)) body["texture_prompt"] = TextUtil.Prefix(TexturePrompt, 600);
        }
        return body;
    }
}

/// <summary>The account's credits.</summary>
public sealed record MeshyBalance(long Balance, long? Monthly = null, long? Permanent = null, DateTimeOffset? ResetsAt = null)
{
    /// <summary>"1,200 credits (1,000 monthly, 200 kept) · monthly credits reset Jan 3, 2027".</summary>
    public string Summary
    {
        get
        {
            var text = $"{Fmt.N(Balance)} credits";
            if (Monthly is { } monthly && Permanent is { } permanent) text += $" ({Fmt.N(monthly)} monthly, {Fmt.N(permanent)} kept)";
            if (ResetsAt is { } resets) text += $" · monthly credits reset {IntegrationHttp.Date(resets)}";
            return text;
        }
    }
}

public enum MeshyStatus { Pending, InProgress, Succeeded, Failed, Canceled, Expired }

public static class MeshyStatuses
{
    /// <summary>"PENDING", "IN_PROGRESS", "SUCCEEDED", "FAILED", "CANCELED", "EXPIRED".</summary>
    public static string Raw(this MeshyStatus status) => status switch
    {
        MeshyStatus.InProgress => "IN_PROGRESS",
        MeshyStatus.Succeeded => "SUCCEEDED",
        MeshyStatus.Failed => "FAILED",
        MeshyStatus.Canceled => "CANCELED",
        MeshyStatus.Expired => "EXPIRED",
        _ => "PENDING",
    };

    /// <summary>The status Meshy wrote; an unknown one means pending.</summary>
    public static MeshyStatus FromRaw(string? raw) => (raw ?? "").Trim().ToUpperInvariant() switch
    {
        "IN_PROGRESS" => MeshyStatus.InProgress,
        "SUCCEEDED" => MeshyStatus.Succeeded,
        "FAILED" => MeshyStatus.Failed,
        "CANCELED" => MeshyStatus.Canceled,
        "EXPIRED" => MeshyStatus.Expired,
        _ => MeshyStatus.Pending,
    };

    public static bool IsFinal(this MeshyStatus status) =>
        status is MeshyStatus.Succeeded or MeshyStatus.Failed or MeshyStatus.Canceled or MeshyStatus.Expired;
}

/// <summary>A task as Meshy reports it.</summary>
/// <param name="ModelUrls">The model's files by format (glb, fbx, obj, usdz, stl, 3mf, mtl).</param>
/// <param name="RetryAfter">How long Meshy asked to wait before looking again.</param>
public sealed record MeshyTask(string Id, MeshyStatus Status, int Progress, IReadOnlyDictionary<string, Uri> ModelUrls, Uri? Thumbnail = null,
                               string? Error = null, int? ConsumedCredits = null, TimeSpan? RetryAfter = null);

public sealed class MeshyClient
{
    public const string Service = "Meshy";
    public static readonly Uri DefaultBaseUrl = new("https://api.meshy.ai/openapi/v2");
    /// <summary>The shared test-mode key Meshy retired on 16 September 2026 (it answers 401 now).</summary>
    public const string RetiredTestKey = "msy_dummy_api_key_for_test_mode_12345678";
    /// <summary>How often to look at a task when Meshy doesn't say.</summary>
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(5);

    private readonly HttpClient _http;
    private readonly Func<TimeSpan, CancellationToken, Task> _sleep;
    private readonly TimeProvider _time;

    public string Key { get; }
    public Uri BaseUrl { get; }

    /// <param name="handler">Replaces the network (tests).</param>
    /// <param name="sleep">Waits between polls (tests make it instant).</param>
    /// <param name="time">The clock the wait is measured on (tests move it themselves).</param>
    public MeshyClient(string key, HttpMessageHandler? handler = null, Func<TimeSpan, CancellationToken, Task>? sleep = null, Uri? baseUrl = null,
                       TimeProvider? time = null)
    {
        Key = (key ?? "").Trim();
        BaseUrl = baseUrl ?? DefaultBaseUrl;
        _http = IntegrationHttp.For(handler);
        _sleep = sleep ?? ((wait, ct) => Task.Delay(wait, ct));
        _time = time ?? TimeProvider.System;
    }

    // MARK: Requests

    private HttpRequestMessage Request(string path, HttpMethod? method = null)
    {
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, BaseUrl.ToString().TrimEnd('/') + "/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Key);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    internal HttpRequestMessage BalanceRequest() => Request("balance");

    internal HttpRequestMessage CreateRequest(MeshyJob job)
    {
        var request = Request(job.Source is MeshySource.Image ? "image-to-3d" : "text-to-3d", HttpMethod.Post);
        request.Content = new StringContent(job.Body().ToJsonString(), Encoding.UTF8, "application/json");
        return request;
    }

    internal HttpRequestMessage TaskRequest(string id) => Request("tasks/" + EscapeId(id));

    /// <summary>A finished model's file. Signed URLs carry their own permission, so the key is not sent with it.</summary>
    internal static HttpRequestMessage DownloadRequest(Uri url) => new(HttpMethod.Get, url);

    /// <summary>A task id as one path segment: letters, digits, - and _ as they are, everything else escaped.</summary>
    private static string EscapeId(string id)
    {
        var builder = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(id))
        {
            var c = (char)b;
            if (b < 0x80 && (char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) builder.Append(c);
            else builder.Append('%').Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
        }
        return builder.ToString();
    }

    // MARK: Calls

    /// <summary>The account's credits (free to ask).</summary>
    public async Task<MeshyBalance> BalanceAsync(CancellationToken cancellationToken = default)
    {
        if (Key.Length == 0) throw new IntegrationException("No Meshy key is saved.");
        var answer = await IntegrationHttp.SendAsync(_http, BalanceRequest(), Service, IntegrationHttp.ApiLimit, cancellationToken).ConfigureAwait(false);
        var json = IntegrationHttp.Json(answer.Body) ?? new JsonObject();
        if (IntegrationHttp.Number(json["balance"]) is not { } balance) throw new IntegrationException("Meshy's balance answer had no balance in it.");
        var reset = IntegrationHttp.Double(json["monthly_resets_at"]);
        return new MeshyBalance(balance, IntegrationHttp.Number(json["monthly_credits"]), IntegrationHttp.Number(json["permanent_credits"]),
            reset is { } ms && Math.Abs(ms) < 253_402_300_799_000 ? DateTimeOffset.FromUnixTimeMilliseconds((long)ms) : null);
    }

    /// <summary>Start a task; its id and how long to wait before the first look.</summary>
    public async Task<(string Id, TimeSpan? RetryAfter)> CreateAsync(MeshyJob job, CancellationToken cancellationToken = default)
    {
        if (Key.Length == 0) throw new IntegrationException("No Meshy key is saved.");
        var answer = await IntegrationHttp.SendAsync(_http, CreateRequest(job), Service, IntegrationHttp.ApiLimit, cancellationToken).ConfigureAwait(false);
        var json = IntegrationHttp.Json(answer.Body) ?? new JsonObject();
        // v2 answers with the task object; older answers were {"result": "<id>"}.
        var id = IntegrationHttp.String(json["id"]) is { Length: > 0 } v2 ? v2 : IntegrationHttp.String(json["result"]);
        if (string.IsNullOrEmpty(id)) throw new IntegrationException("Meshy started nothing: its answer had no task id.");
        return (id, answer.RetryAfter);
    }

    /// <summary>The task as it stands.</summary>
    public async Task<MeshyTask> TaskAsync(string id, CancellationToken cancellationToken = default)
    {
        var answer = await IntegrationHttp.SendAsync(_http, TaskRequest(id), Service, IntegrationHttp.ApiLimit, cancellationToken).ConfigureAwait(false);
        if (ParseTask(answer.Body) is not { } task) throw new IntegrationException($"Meshy's answer about task {id} couldn't be read.");
        return task with { RetryAfter = answer.RetryAfter };
    }

    internal static MeshyTask? ParseTask(byte[] body)
    {
        if (IntegrationHttp.Json(body) is not { } json || IntegrationHttp.String(json["id"]) is not { } id) return null;
        var status = MeshyStatuses.FromRaw(IntegrationHttp.String(json["status"]));
        // v2 keeps the results under "output"; the legacy routes had them at the top.
        var output = json["output"] as JsonObject ?? json;
        var urls = new Dictionary<string, Uri>(StringComparer.Ordinal);
        if (output["model_urls"] is JsonObject models)
        {
            foreach (var (format, value) in models)
            {
                if (IntegrationHttp.String(value) is { Length: > 0 } text && Uri.TryCreate(text, UriKind.Absolute, out var url))
                    urls[format.ToLowerInvariant()] = url;
            }
        }
        Uri? thumbnail = IntegrationHttp.String(output["thumbnail_url"]) is { Length: > 0 } thumb && Uri.TryCreate(thumb, UriKind.Absolute, out var t) ? t : null;
        string? error = null;
        if (json["task_error"] is JsonObject failure && IntegrationHttp.String(failure["message"]) is { Length: > 0 } message) error = message;
        else if (IntegrationHttp.String(json["task_error"]) is { Length: > 0 } text) error = text;
        return new MeshyTask(id, status, IntegrationHttp.Int(json["progress"]) ?? 0, urls, thumbnail, error, IntegrationHttp.Int(json["consumed_credits"]));
    }

    /// <summary>Look at the task until it finishes or <paramref name="timeout"/> runs out, telling
    /// <paramref name="onProgress"/> each new percentage. Meshy's Retry-After sets the pace (5 s when it doesn't say, never
    /// more than 30 s). Polls count against the rate limit, so a 429 waits and tries again rather than failing.</summary>
    public async Task<MeshyTask> WaitAsync(string id, TimeSpan? firstWait, TimeSpan timeout, Action<int>? onProgress = null,
                                           CancellationToken cancellationToken = default)
    {
        var started = _time.GetUtcNow();
        var pause = firstWait ?? DefaultPollInterval;
        var lastProgress = -1;
        while (true)
        {
            var wait = TimeSpan.FromSeconds(Math.Clamp(pause.TotalSeconds, 1, 30));
            await _sleep(wait, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            MeshyTask current;
            try
            {
                current = await TaskAsync(id, cancellationToken).ConfigureAwait(false);
            }
            catch (IntegrationException error) when (error.Status == 429)
            {
                pause = DefaultPollInterval * 2;
                if (_time.GetUtcNow() - started > timeout) throw TimedOut(id, lastProgress, timeout);
                continue;
            }
            if (current.Progress != lastProgress)
            {
                lastProgress = current.Progress;
                onProgress?.Invoke(current.Progress);
            }
            if (current.Status.IsFinal()) return current;
            if (_time.GetUtcNow() - started > timeout) throw TimedOut(id, lastProgress, timeout);
            pause = current.RetryAfter ?? DefaultPollInterval;
        }
    }

    internal static IntegrationException TimedOut(string id, int progress, TimeSpan timeout) =>
        new($"Meshy task {id} wasn't finished after {(int)timeout.TotalSeconds} s ({Math.Max(progress, 0)}% done). It keeps running on Meshy's side: " +
            $"call again with task_id \"{id}\" to pick it up without paying again.");

    /// <summary>A finished model's file.</summary>
    public async Task<byte[]> DownloadAsync(Uri url, CancellationToken cancellationToken = default)
    {
        var answer = await IntegrationHttp.SendAsync(_http, DownloadRequest(url), Service, IntegrationHttp.DownloadLimit, cancellationToken).ConfigureAwait(false);
        if (answer.Body.Length == 0) throw new IntegrationException("Meshy's model file came back empty.");
        return answer.Body;
    }
}
