using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vision.Core;

/// <summary>A call to an integration that didn't work, said so the user (or the model) knows what to do next. The key is
/// never part of the message.</summary>
public sealed class IntegrationException(string message, int? status = null) : Exception(message)
{
    /// <summary>The HTTP status, when the service answered.</summary>
    public int? Status { get; } = status;

    /// <summary>The service refused the key itself (as opposed to one request).</summary>
    public bool IsBadKey => Status == 401;
}

/// <summary>What a service answered: the body, and how long it asked to wait before asking again (Retry-After).</summary>
internal sealed record IntegrationResponse(byte[] Body, TimeSpan? RetryAfter);

/// <summary>Shared HTTP plumbing for the integration clients.</summary>
internal static class IntegrationHttp
{
    /// <summary>How long an API call may take before it counts as not answering.</summary>
    internal static readonly TimeSpan ApiLimit = TimeSpan.FromSeconds(120);
    /// <summary>How long a model or audio file may take to come down: a big .fbx is many megabytes.</summary>
    internal static readonly TimeSpan DownloadLimit = TimeSpan.FromMinutes(10);

    /// <summary>The client every integration call shares: no cookies, no total timeout (each call sets its own limit), saying
    /// which app calls.</summary>
    private static readonly Lazy<HttpClient> Shared = new(() => Make(new SocketsHttpHandler
    {
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    }, disposeHandler: true));

    /// <summary>The shared client, or one of its own in front of <paramref name="handler"/> (tests).</summary>
    internal static HttpClient For(HttpMessageHandler? handler) => handler is null ? Shared.Value : Make(handler, disposeHandler: false);

    private static HttpClient Make(HttpMessageHandler handler, bool disposeHandler)
    {
        var http = new HttpClient(handler, disposeHandler) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(OpenAiClient.UserAgent);
        return http;
    }

    /// <summary>Send <paramref name="request"/>; the body and headers on a 2xx, an <see cref="IntegrationException"/>
    /// otherwise. Cancelling <paramref name="cancellationToken"/> passes through as OperationCanceledException.</summary>
    internal static async Task<IntegrationResponse> SendAsync(HttpClient http, HttpRequestMessage request, string service, TimeSpan limit,
                                                              CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(limit);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            var body = await response.Content.ReadAsByteArrayAsync(linked.Token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (status is < 200 or >= 300) throw new IntegrationException(Failure(status, body, service), status);
            return new IntegrationResponse(body, RetryAfter(response.Headers));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw new IntegrationException($"Couldn't reach {service}: it didn't answer within {limit.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s.");
        }
        catch (HttpRequestException ex)
        {
            throw new IntegrationException($"Couldn't reach {service}: {ex.Message}");
        }
        catch (IOException ex)
        {
            throw new IntegrationException($"Couldn't reach {service}: {ex.Message}");
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or UriFormatException)
        {
            // A link that isn't http(s) (a model URL Meshy answered with, say): HttpClient refuses it before sending anything.
            throw new IntegrationException($"Couldn't reach {service}: {ex.Message}");
        }
        finally
        {
            request.Dispose();
        }
    }

    /// <summary>What a refusal means, with the service's own words when it gave any.</summary>
    internal static string Failure(int status, byte[] body, string service)
    {
        var detail = ServiceMessage(body) is { } message ? $" ({message})" : "";
        return status switch
        {
            401 => $"{service} didn't accept the API key{detail}. Check it in Settings › Integrations.",
            402 => $"{service} says the account is out of credits or needs a paid plan{detail}.",
            403 => $"{service} refused this request{detail}. The key may be limited to some endpoints or IP addresses.",
            404 => $"{service} has no such thing{detail}.",
            422 or 400 => $"{service} didn't accept the request{detail}.",
            429 => $"{service} is rate limiting this key{detail}. Wait a moment and try again.",
            _ => $"{service} answered HTTP {status}{detail}.",
        };
    }

    /// <summary>The message in an error body: <c>{"message"}</c>, <c>{"detail":{"message"}}</c>, <c>{"detail":"..."}</c>,
    /// <c>{"error"}</c>, <c>{"error":{"message"}}</c>; the start of a body that isn't a JSON object (not an HTML page).</summary>
    internal static string? ServiceMessage(byte[] body)
    {
        if (Json(body) is not { } json)
        {
            var text = Encoding.UTF8.GetString(body, 0, Math.Min(body.Length, 300)).Trim();
            return text.Length == 0 || text.StartsWith('<') ? null : text;
        }
        if (String(json["message"]) is { } message) return message;
        if (json["detail"] is JsonObject detail && String(detail["message"]) is { } detailMessage) return detailMessage;
        if (String(json["detail"]) is { } detailText) return detailText;
        if (String(json["error"]) is { } error) return error;
        if (json["error"] is JsonObject failure && String(failure["message"]) is { } errorMessage) return errorMessage;
        return null;
    }

    /// <summary>The body as a JSON object; null when it isn't one.</summary>
    internal static JsonObject? Json(byte[] body)
    {
        try
        {
            return body.Length == 0 ? null : JsonNode.Parse(body) as JsonObject;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    internal static string? String(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    /// <summary>A JSON number as a whole number (a fraction is cut, as NSNumber.intValue does); null otherwise.</summary>
    internal static long? Number(JsonNode? node)
    {
        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.Number) return null;
        if (value.TryGetValue<long>(out var whole)) return whole;
        return value.TryGetValue<double>(out var real) && double.IsFinite(real) ? (long)Math.Clamp(real, long.MinValue, long.MaxValue) : null;
    }

    internal static int? Int(JsonNode? node) => Number(node) is { } n ? (int)Math.Clamp(n, int.MinValue, int.MaxValue) : null;

    /// <summary>A JSON number as it is (seconds or milliseconds since 1970); null otherwise.</summary>
    internal static double? Double(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue<double>(out var d) ? d : null;

    /// <summary>The Retry-After header in seconds; null when there is none or it isn't a number of seconds.</summary>
    internal static TimeSpan? RetryAfter(HttpResponseHeaders headers)
    {
        if (!headers.NonValidated.TryGetValues("Retry-After", out var values)) return null;
        foreach (var value in values)
        {
            if (double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0 && double.IsFinite(seconds))
                return TimeSpan.FromSeconds(Math.Min(seconds, TimeSpan.FromDays(1).TotalSeconds));
        }
        return null;
    }

    /// <summary>"Jan 3, 2027" / "3 Jan 2027": a day in the user's own date format, month abbreviated.</summary>
    internal static string Date(DateTimeOffset date, CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        var local = date.ToLocalTime();
        var monthDay = culture.DateTimeFormat.MonthDayPattern.Replace("MMMM", "MMM", StringComparison.Ordinal);
        string day = local.ToString(monthDay, culture), year = local.ToString("yyyy", culture);
        return monthDay.TrimStart().StartsWith('d') ? $"{day} {year}" : $"{day}, {year}";
    }

    /// <summary>The text trimmed, or null when nothing is left.</summary>
    internal static string? NonEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
