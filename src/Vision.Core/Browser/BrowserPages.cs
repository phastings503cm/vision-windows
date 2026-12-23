using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vision.Core;

// MARK: - Where a page is, and where a call leads
//
// A picture of the work is only one of a page from this PC or its network (GoalScreenshot.Shows): a site the agent read something up
// on is not the result. And what a later picture is of depends on where a call led (Engine.Preview). The same as Vision for macOS's
// BrowserURLs.isNearby and BrowserCatalog.opens (0.26).

public static class BrowserPages
{
    /// <summary>A page served by this PC or in its network, or a file on it: where an agent's own work comes up. (<paramref name="address"/>
    /// as an agent gave it: "localhost:3000" is one too.)</summary>
    public static bool IsNearby(string address)
    {
        if (BrowserUrls.Fixup(address) is not { } url || url.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) return false;
        if (BrowserUrls.IsLocal(url)) return true;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed)) return false;
        var host = parsed.Host.ToLowerInvariant();
        if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
        // (A computer in the network goes by "studio.local" as well.)
        return BrowserUrls.IsLocalNetwork(host) || host.EndsWith(".local", StringComparison.Ordinal);
    }

    /// <summary>The page a call opens, as the agent gave it ("http://localhost:3000", "back"): the last one, for several steps in one
    /// call. Null when it opens none.</summary>
    public static string? Opens(string tool, string arguments) => Opens(tool, JsonArgs.Object(arguments));

    private static string? Opens(string tool, JsonObject args)
    {
        switch (BrowserCatalog.Canonical(tool))
        {
            case BrowserCatalog.Navigate:
            case BrowserCatalog.Tabs:
                return JsonArgs.String(args, "url");
            case BrowserCatalog.Batch:
                var steps = List(args["actions"]) ?? [];
                for (var i = steps.Count - 1; i >= 0; i--)
                {
                    if (steps[i] is not JsonObject step || JsonArgs.String(step, "tool") is not { } inner
                        || BrowserCatalog.Canonical(inner) == BrowserCatalog.Batch)
                        continue;
                    var given = step["args"] switch
                    {
                        JsonObject fields => fields,
                        JsonValue text when text.GetValueKind() == JsonValueKind.String => JsonArgs.Object(text.GetValue<string>()),
                        _ => new JsonObject(),
                    };
                    if (Opens(inner, given) is { } url) return url;
                }
                return null;
            default:
                return null;
        }
    }

    /// <summary>A list, also when it was sent as text.</summary>
    private static List<JsonNode?>? List(JsonNode? value)
    {
        if (value is JsonArray array) return [.. array];
        if (value is not JsonValue text || text.GetValueKind() != JsonValueKind.String) return null;
        try
        {
            return JsonNode.Parse(text.GetValue<string>()) is JsonArray parsed ? [.. parsed] : null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return null;
        }
    }
}
