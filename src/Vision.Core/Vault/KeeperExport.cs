using System.Text;
using System.Text.Json;

namespace Vision.Core;

// MARK: - Reading a Keeper export
//
// Keeper Security exports a vault as JSON (Settings › Export › JSON, or Keeper Commander's `export`) or as CSV.
//   JSON: { "records": [ { "title", "login", "password", "login_url", "notes", "custom_fields": { label: value },
//           "folders": [ { "folder" } | { "shared_folder", "folder" } ] } ], "shared_folders": [...] }
//         A two-factor secret is a custom field holding an otpauth:// link — "$oneTimeCode" in today's exports,
//         "TFC:Keeper" in older ones.
//         Typed (v3) records keep their parts in "fields" and "custom" arrays of { "type", "label", "value": [...] } instead:
//         "login", "password" and "url" fill those when the record has none, "oneTimeCode" / "otp" / "totp" are two-factor
//         secrets, "fileRef" (an attachment) is left out, and anything else is a field named by its label (or its type).
//   CSV:  Folder, Title, Login, Password, Website Address, Notes, Shared Folder, then custom fields as label, value
//         pairs ("TFC:Keeper", "otpauth://…"). Usually no header row; notes write line breaks as \n.
// The file is only read. Every value that could be a secret is held as SecretText, so printing a record shows
// fingerprints, never passwords.

public enum KeeperFormat { Json, Csv }

/// <summary>One custom field of a record, other than a one-time code.</summary>
public sealed record KeeperField(string Label, SecretText Value);

/// <summary>One record of a Keeper export.</summary>
public sealed record KeeperRecord
{
    public string Title { get; init; } = "";
    /// <summary>Keeper's record type ("login", "bankCard", …) when the export says.</summary>
    public string? Type { get; init; }
    public string? Login { get; init; }
    public SecretText? Password { get; init; }
    public string? Url { get; init; }
    public SecretText? Notes { get; init; }
    /// <summary>The folders it was filed in ("Work", "Team Shared\Infra").</summary>
    public IReadOnlyList<string> Folders { get; init; } = [];
    /// <summary>Two-factor secrets: otpauth:// links (or, rarely, bare base32 keys).</summary>
    public IReadOnlyList<SecretText> OneTimeCodes { get; init; } = [];
    public IReadOnlyList<KeeperField> Fields { get; init; } = [];
}

/// <summary>Everything read from one export file.</summary>
public sealed record KeeperExport(KeeperFormat Format, IReadOnlyList<KeeperRecord> Records, IReadOnlyList<string> Problems);

/// <summary>The file isn't a Keeper export Vision can read. The message is written for the user and never quotes
/// the file's contents.</summary>
public sealed class KeeperFormatException(string message, Exception? inner = null) : Exception(message, inner);

public static class KeeperReader
{
    /// <summary>Exports bigger than this are refused (a vault of tens of thousands of records is still far smaller).</summary>
    public const long MaxFileBytes = 64L * 1024 * 1024;

    /// <summary>Read the export at <paramref name="path"/>.</summary>
    /// <exception cref="KeeperFormatException">Too big, unreadable, or not a Keeper export.</exception>
    public static KeeperExport ReadFile(string path)
    {
        string text;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) throw new KeeperFormatException("That file isn't there any more.");
            if (info.Length > MaxFileBytes) throw new KeeperFormatException($"That file is over {MaxFileBytes / (1024 * 1024)} MB — too big to be a Keeper export.");
            text = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new KeeperFormatException($"Couldn't read the file: {ex.Message}", ex);
        }
        return Parse(text, Path.GetExtension(path).Equals(".csv", StringComparison.OrdinalIgnoreCase) ? KeeperFormat.Csv : null);
    }

    /// <summary>Read an export's text. JSON or CSV is told from the text itself unless <paramref name="format"/> says.</summary>
    /// <exception cref="KeeperFormatException">Not a Keeper export.</exception>
    public static KeeperExport Parse(string text, KeeperFormat? format = null)
    {
        text = text.TrimStart('﻿');
        var first = text.TrimStart();
        format ??= first.StartsWith('{') || first.StartsWith('[') ? KeeperFormat.Json : KeeperFormat.Csv;
        return format == KeeperFormat.Json ? ParseJson(text) : ParseCsv(text);
    }

    // MARK: JSON

    private static KeeperExport ParseJson(string text)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 64 });
        }
        catch (JsonException ex)
        {
            // The parser's message can quote the text around the error, so only its position is passed on.
            throw new KeeperFormatException($"The file isn't valid JSON (line {ex.LineNumber + 1}).", ex);
        }
        using (document)
        {
            var root = document.RootElement;
            JsonElement list;
            if (root.ValueKind == JsonValueKind.Array) list = root;
            else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("records", out var records) && records.ValueKind == JsonValueKind.Array) list = records;
            else throw new KeeperFormatException("The file is JSON but has no \"records\" list — it doesn't look like a Keeper export.");

            var result = new List<KeeperRecord>();
            var problems = new List<string>();
            var index = 0;
            foreach (var element in list.EnumerateArray())
            {
                index++;
                if (element.ValueKind != JsonValueKind.Object)
                {
                    problems.Add($"Record {index} isn't a record — left out.");
                    continue;
                }
                result.Add(JsonRecord(element));
            }
            return new KeeperExport(KeeperFormat.Json, result, problems);
        }
    }

    private static KeeperRecord JsonRecord(JsonElement e)
    {
        var codes = new List<SecretText>();
        var fields = new List<KeeperField>();
        foreach (var key in new[] { "totp", "otp", "one_time_code" })
            if (Str(e, key) is { } otp) codes.Add(new SecretText(otp));

        if (e.TryGetProperty("custom_fields", out var custom))
        {
            if (custom.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in custom.EnumerateObject()) AddField(property.Name, property.Value, codes, fields);
            }
            else if (custom.ValueKind == JsonValueKind.Array)
            {
                // [{ "name"/"label"/"type", "value" }] — what some tools write when they convert to Keeper's format.
                foreach (var item in custom.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object))
                {
                    var label = Str(item, "name") ?? Str(item, "label") ?? Str(item, "type") ?? "";
                    if (item.TryGetProperty("value", out var value)) AddField(label, value, codes, fields);
                }
            }
        }

        // Typed records: the login, password and website can live here rather than at the top.
        var login = Str(e, "login");
        var password = Str(e, "password");
        var url = Str(e, "login_url") ?? Str(e, "url");
        foreach (var key in new[] { "fields", "custom" })
        {
            if (!e.TryGetProperty(key, out var typed) || typed.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in typed.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object))
            {
                var type = Str(item, "type") ?? "";
                var label = Str(item, "label") is { Length: > 0 } named ? named : type;
                if (!item.TryGetProperty("value", out var value)) continue;
                switch (type.ToLowerInvariant())
                {
                    case "login":
                        login ??= FirstString(value);
                        break;
                    case "password":
                        password ??= FirstString(value);
                        break;
                    case "url":
                        url ??= FirstString(value);
                        break;
                    case "onetimecode" or "otp" or "totp":
                        foreach (var text in Strings(value).Where(t => t.Length > 0)) codes.Add(new SecretText(text));
                        break;
                    case "fileref":
                        break;
                    default:
                        AddField(label, value, codes, fields);
                        break;
                }
            }
        }

        var folders = new List<string>();
        if (e.TryGetProperty("folders", out var folderList) && folderList.ValueKind == JsonValueKind.Array)
        {
            foreach (var folder in folderList.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.Object))
            {
                var path = string.Join("\\", new[] { Str(folder, "shared_folder"), Str(folder, "folder") }.Where(p => p is not null));
                if (path.Length > 0 && !folders.Contains(path, StringComparer.OrdinalIgnoreCase)) folders.Add(path);
            }
        }

        return new KeeperRecord
        {
            Title = Str(e, "title") ?? "",
            Type = Str(e, "$type"),
            Login = login,
            Password = password is not null ? new SecretText(password) : null,
            Url = url,
            Notes = Str(e, "notes") is { } notes ? new SecretText(notes) : null,
            Folders = folders,
            OneTimeCodes = codes,
            Fields = fields,
        };
    }

    /// <summary>File one custom field: a one-time code when its label or value says so, otherwise an ordinary field.</summary>
    private static void AddField(string key, JsonElement value, List<SecretText> codes, List<KeeperField> fields)
    {
        var label = FieldLabel(key);
        if (IsOneTimeCodeLabel(key))
        {
            foreach (var text in Strings(value).Where(t => t.Length > 0)) codes.Add(new SecretText(text));
            return;
        }
        var flat = Flatten(value);
        if (flat.Length == 0) return;
        if (flat.StartsWith("otpauth://", StringComparison.OrdinalIgnoreCase)) codes.Add(new SecretText(flat));
        else fields.Add(new KeeperField(label, new SecretText(flat)));
    }

    /// <summary>"$oneTimeCode", "$oneTimeCode::1", "TFC:Keeper", "TOTP"…</summary>
    internal static bool IsOneTimeCodeLabel(string key)
    {
        var k = key.Trim();
        return k.Contains("onetimecode", StringComparison.OrdinalIgnoreCase)
               || k.Equals("TFC:Keeper", StringComparison.OrdinalIgnoreCase)
               || k.Equals("totp", StringComparison.OrdinalIgnoreCase)
               || k.Equals("otp", StringComparison.OrdinalIgnoreCase)
               || k.Equals("2fa", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Keeper's typed field keys made readable: "$text:Recovery Phrase::1" → "Recovery Phrase", "$pinCode" → "pinCode".</summary>
    internal static string FieldLabel(string key)
    {
        var label = key.Trim();
        var copies = label.IndexOf("::", StringComparison.Ordinal);
        if (copies > 0) label = label[..copies];
        if (label.StartsWith('$'))
        {
            label = label[1..];
            var colon = label.IndexOf(':');
            if (colon >= 0 && colon < label.Length - 1) label = label[(colon + 1)..];
        }
        return label.Length == 0 ? "Field" : label;
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } s ? s : null;

    /// <summary>A typed field's value as one string: the first non-empty one of its array (a login or password has one).</summary>
    private static string? FirstString(JsonElement value) => Strings(value).FirstOrDefault(s => s.Length > 0) is { } text
        ? text
        : value.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False ? value.GetRawText() : null;

    private static IEnumerable<string> Strings(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => [value.GetString() ?? ""],
        JsonValueKind.Array => value.EnumerateArray().SelectMany(Strings),
        _ => [],
    };

    /// <summary>A field's value as one line of text: arrays joined with "; ", objects as "key: value, …".</summary>
    private static string Flatten(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
        JsonValueKind.Array => string.Join("; ", value.EnumerateArray().Select(Flatten).Where(s => s.Length > 0)),
        JsonValueKind.Object => string.Join(", ", value.EnumerateObject()
            .Select(p => (p.Name, Text: Flatten(p.Value))).Where(p => p.Text.Length > 0).Select(p => $"{p.Name}: {p.Text}")),
        _ => "",
    };

    // MARK: CSV

    private static KeeperExport ParseCsv(string text)
    {
        var rows = CsvRows(text);
        var records = new List<KeeperRecord>();
        var problems = new List<string>();
        var line = 0;
        var first = true;
        foreach (var row in rows)
        {
            line++;
            if (row.All(string.IsNullOrWhiteSpace)) continue;
            // A header row, when there is one: the first row that isn't blank.
            var isFirst = first;
            first = false;
            if (isFirst && row.Count >= 2 && row[0].Trim().Equals("Folder", StringComparison.OrdinalIgnoreCase)
                && row[1].Trim().Equals("Title", StringComparison.OrdinalIgnoreCase)) continue;
            if (row.Count < 4)
            {
                problems.Add($"Row {line} has {row.Count} column{(row.Count == 1 ? "" : "s")}, not a Keeper record — left out.");
                continue;
            }
            string Cell(int i) => i < row.Count ? row[i].Trim() : "";
            var codes = new List<SecretText>();
            var fields = new List<KeeperField>();
            for (var i = 7; i < row.Count; i += 2)
            {
                var label = row[i].Trim();
                var value = i + 1 < row.Count ? row[i + 1].Trim() : "";
                if (value.Length == 0) continue;
                if (IsOneTimeCodeLabel(label) || value.StartsWith("otpauth://", StringComparison.OrdinalIgnoreCase)) codes.Add(new SecretText(value));
                else fields.Add(new KeeperField(FieldLabel(label), new SecretText(value)));
            }
            var folders = new[] { Cell(6), Cell(0) }.Where(f => f.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var notes = row.Count > 5 ? row[5].Replace("\\n", "\n", StringComparison.Ordinal).Trim() : "";
            records.Add(new KeeperRecord
            {
                Title = Cell(1),
                Login = Cell(2) is { Length: > 0 } login ? login : null,
                Password = row[3].Length > 0 ? new SecretText(row[3]) : null,
                Url = Cell(4) is { Length: > 0 } url ? url : null,
                Notes = notes.Length > 0 ? new SecretText(notes) : null,
                Folders = folders,
                OneTimeCodes = codes,
                Fields = fields,
            });
        }
        if (records.Count == 0 && problems.Count > 0)
            throw new KeeperFormatException("No row of the file looks like a Keeper record (folder, title, login, password, website…).");
        return new KeeperExport(KeeperFormat.Csv, records, problems);
    }

    /// <summary>RFC 4180 rows: fields split on commas, quoted fields may hold commas, line breaks and doubled quotes.</summary>
    internal static List<List<string>> CsvRows(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var any = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        quoted = false;
                    }
                }
                else
                {
                    field.Append(c);
                }
                continue;
            }
            switch (c)
            {
                case '"' when field.Length == 0:
                    quoted = true;
                    any = true;
                    break;
                case ',':
                    row.Add(field.ToString());
                    field.Clear();
                    any = true;
                    break;
                case '\r':
                    break;
                case '\n':
                    row.Add(field.ToString());
                    field.Clear();
                    rows.Add(row);
                    row = [];
                    any = false;
                    break;
                default:
                    field.Append(c);
                    any = true;
                    break;
            }
        }
        if (any || field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            rows.Add(row);
        }
        return rows;
    }
}
