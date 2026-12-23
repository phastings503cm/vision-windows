using System.Text.Json.Nodes;

namespace Vision.Core;

// MARK: - The local API server as a gateway to every route
//
// Vision for macOS 0.24 (APIServer.swift): a request whose `model` names a route set up in Vision — its route id, name or
// model id, any case — is answered by that route, GET /v1/models lists every route (the main one first, each once), and a
// user message's image_url parts with data: URLs go to the model as pictures (the server fetches nothing). A request with no
// model, "default", or a name Vision doesn't know still gets the main model. Periscope's teacher uses this: a big hosted model
// reached through Vision while the app chats with a small private one.

public sealed partial class LocalApiServer
{
    private readonly Func<ProviderProfile?>? _main;
    private readonly Func<IReadOnlyList<ProviderProfile>>? _routes;
    private readonly Func<ProviderProfile, ILlmClient?>? _clientFor;

    /// <param name="port">The port to bind (0 = any free one).</param>
    /// <param name="main">The primary route right now (with its key), read at request time; null when none is configured.</param>
    /// <param name="routes">Every route set up in the app (with its key), for requests that name one.</param>
    /// <param name="clientFor">The client for a route (null for one that can't be served this way).</param>
    public LocalApiServer(int port, Func<ProviderProfile?> main, Func<IReadOnlyList<ProviderProfile>> routes,
                          Func<ProviderProfile, ILlmClient?> clientFor)
        : this(port, () => main() is { } profile ? clientFor(profile) : null, () => main()?.Model ?? "")
    {
        _main = main;
        _routes = routes;
        _clientFor = clientFor;
    }

    /// <summary>Serving every route by name (the app's server) rather than one model (the plain constructor).</summary>
    private bool IsGateway => _main is not null;

    /// <summary>The main model first, then every other route (each once, by route id).</summary>
    internal static List<ProviderProfile> AllRoutes(ProviderProfile? main, IEnumerable<ProviderProfile> others)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return new[] { main }.OfType<ProviderProfile>().Concat(others).Where(p => seen.Add(p.RouteId)).ToList();
    }

    /// <summary>The route a request's <c>model</c> names: a route's id, name or model id (case ignored). Null, empty, "default"
    /// or an unknown name means the main model, as before routes could be named.</summary>
    internal static ProviderProfile? Resolve(string? model, ProviderProfile? main, IEnumerable<ProviderProfile> routes)
    {
        var wanted = (model ?? "").Trim().ToLowerInvariant();
        if (wanted.Length == 0 || wanted == "default") return main;
        var all = AllRoutes(main, routes);
        return all.FirstOrDefault(p => p.RouteId.ToLowerInvariant() == wanted)
               ?? all.FirstOrDefault(p => p.Name.ToLowerInvariant() == wanted)
               ?? all.FirstOrDefault(p => p.Model.ToLowerInvariant() == wanted)
               ?? main;
    }

    /// <summary>A picture from an OpenAI <c>image_url</c> part: only inline <c>data:</c> URLs are taken (the server fetches
    /// nothing).</summary>
    internal static MessageAttachment? ImageFromDataUrl(string url, int index)
    {
        if (!url.StartsWith("data:", StringComparison.Ordinal) || url.IndexOf(',') is not (var comma and > 0)) return null;
        var header = url[5..comma];
        if (!header.Contains(";base64", StringComparison.Ordinal)) return null;
        byte[] data;
        try
        {
            data = Convert.FromBase64String(url[(comma + 1)..]);
        }
        catch (FormatException)
        {
            return null;
        }
        var mime = header.Split(';')[0] is { Length: > 0 } type ? type : "image/png";
        var extension = mime.Split('/')[^1] is { Length: > 0 } ext ? ext : "png";
        return new MessageAttachment(AttachmentKind.Image, $"image-{index}.{extension}", data);
    }

    /// <summary>The pictures in a user message's parts, numbered across the request.</summary>
    internal static IReadOnlyList<MessageAttachment>? Images(JsonNode? content, ref int count)
    {
        if (content is not JsonArray parts) return null;
        var images = new List<MessageAttachment>();
        foreach (var part in parts.OfType<JsonObject>())
        {
            if ((part["image_url"] as JsonObject)?["url"] is not JsonValue value || !value.TryGetValue<string>(out var url)) continue;
            count++;
            if (ImageFromDataUrl(url, count) is { } image) images.Add(image);
        }
        return images.Count == 0 ? null : images;
    }

    /// <summary>The client and model id for a request naming <paramref name="model"/>: the named route on a gateway, otherwise
    /// the one model this server serves.</summary>
    private (ILlmClient? Client, string Model) ClientFor(string? model)
    {
        if (!IsGateway) return (Client(), Model());
        if (Resolve(model, _main!(), _routes!()) is not { } profile) return (null, "");
        return (_clientFor!(profile), profile.Model);
    }

    private string? HealthModel() => IsGateway ? _main!()?.Model : Client() is null ? null : Model();

    private int RouteCount() => IsGateway ? AllRoutes(_main!(), _routes!()).Count : Client() is null ? 0 : 1;

    /// <summary>GET /v1/models on a gateway: every route, the main one first.</summary>
    private byte[] ModelsList()
    {
        var main = _main!();
        var all = AllRoutes(main, _routes!());
        if (all.Count == 0) return Error("503 Service Unavailable", "No model is configured.", "server_error");
        return Json("200 OK", new Dictionary<string, object?>
        {
            ["object"] = "list",
            ["data"] = all.Select(p => new Dictionary<string, object?>
            {
                ["id"] = p.Model,
                ["object"] = "model",
                ["owned_by"] = Product,
                ["name"] = p.Name,
                ["route_id"] = p.RouteId,
                ["main"] = p.RouteId == main?.RouteId,
                ["private"] = p.IsPrivateRoute,
            }).ToList(),
        });
    }
}
