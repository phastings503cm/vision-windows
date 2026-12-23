using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vision.Core;

// MARK: - JSON for the files Vision shares with Periscope
//
// Knowledge packs and Periscope captures are written the way Vision for macOS writes them (JSONSerialization with
// sortedKeys and withoutEscapingSlashes): keys in order at every level, text as it is (no \u escapes for accents or "/"),
// so a pack edited from Vision, from Periscope (Python) or by hand diffs cleanly. Records are kept as JSON objects, not
// classes, so fields another program added round-trip untouched.

public static class KnowledgeJson
{
    private static readonly JsonWriterOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    // "\n" between lines on every system, as Periscope writes them: Utf8JsonWriter would use "\r\n" on Windows.
    private static readonly JsonWriterOptions Pretty = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, Indented = true, NewLine = "\n" };

    /// <summary><paramref name="node"/> as JSON text, keys sorted at every level.</summary>
    public static string Write(JsonNode? node, bool indented = false)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, indented ? Pretty : Compact)) WriteNode(writer, node);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteNode(Utf8JsonWriter writer, JsonNode? node)
    {
        switch (node)
        {
            case null:
                writer.WriteNullValue();
                break;
            case JsonObject obj:
                writer.WriteStartObject();
                foreach (var (key, value) in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(key);
                    WriteNode(writer, value);
                }
                writer.WriteEndObject();
                break;
            case JsonArray array:
                writer.WriteStartArray();
                foreach (var item in array) WriteNode(writer, item);
                writer.WriteEndArray();
                break;
            default:
                node.WriteTo(writer);
                break;
        }
    }

    /// <summary>Text, parsed as a JSON object (null when it isn't one).</summary>
    public static JsonObject? Object(string text)
    {
        try
        {
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>A string field ("" when missing or not a string).</summary>
    public static string Str(JsonObject? obj, string key) =>
        obj is not null && obj.TryGetPropertyValue(key, out var node) && node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    /// <summary>A string field, or null when it is missing or not a string.</summary>
    public static string? StrOrNull(JsonObject? obj, string key) =>
        obj is not null && obj.TryGetPropertyValue(key, out var node) && node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>An integral number field (Swift's <c>as? Int</c>), or null.</summary>
    public static int? Int(JsonObject? obj, string key) =>
        obj is not null && obj.TryGetPropertyValue(key, out var node) && JsonNumbers.TryGetInt(node, out var n) ? n : null;

    /// <summary>A true/false field, or null when it is missing or not a JSON boolean.</summary>
    public static bool? Bool(JsonObject? obj, string key) =>
        obj is not null && obj.TryGetPropertyValue(key, out var node) && node is JsonValue value
        && value.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? value.GetValue<bool>() : null;

    /// <summary>A list of strings (Swift's <c>as? [String]</c>): null unless every item is a string.</summary>
    public static List<string>? Strings(JsonNode? node)
    {
        if (node is not JsonArray array) return null;
        var list = new List<string>();
        foreach (var item in array)
        {
            if (item is JsonValue value && value.TryGetValue<string>(out var text)) list.Add(text);
            else return null;
        }
        return list;
    }

    /// <summary>A value as Swift's <c>"\(value)"</c> writes it: a string as it is, anything else as its JSON.</summary>
    public static string Describe(JsonNode? node) => node switch
    {
        null => "",
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        _ => node.ToJsonString(),
    };

    /// <summary>A UTC instant as ISO 8601 to the second ("2026-12-22T10:04:05Z"), as Swift's ISO8601DateFormatter writes it.</summary>
    public static string Iso(DateTimeOffset date) =>
        date.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>An ISO 8601 instant, or null.</summary>
    public static DateTimeOffset? ParseIso(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)
            ? at
            : null;

    /// <summary>Replace <paramref name="path"/> with <paramref name="text"/> in one step (a temp file moved over it).</summary>
    public static void AtomicWrite(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, text, TextUtil.Utf8NoBom);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
