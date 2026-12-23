using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Vision.Core;

// MARK: - The files a chat's tool calls created, edited or deleted
//
// A port of Vision for macOS's FileEdits.swift: what the Changed Files panel lists and what each finished tool call keeps
// on its row in the chat's log. The JSON (path, operation "created" | "modified" | "deleted", added?, removed?) is the
// Mac's, so logs, exports and Guardian carry the same records between the two harnesses.

/// <summary>What a tool call did to a file.</summary>
public enum FileEditOperation { Created, Modified, Deleted }

public static class FileEditOperations
{
    /// <summary>"Created", "Edited", "Deleted".</summary>
    public static string Label(this FileEditOperation operation) => operation switch
    {
        FileEditOperation.Created => "Created",
        FileEditOperation.Deleted => "Deleted",
        _ => "Edited",
    };

    /// <summary>The panel's badge: "A", "M", "D".</summary>
    public static string Letter(this FileEditOperation operation) => operation switch
    {
        FileEditOperation.Created => "A",
        FileEditOperation.Deleted => "D",
        _ => "M",
    };

    /// <summary>As stored: "created", "modified", "deleted".</summary>
    public static string RawValue(this FileEditOperation operation) => operation switch
    {
        FileEditOperation.Created => "created",
        FileEditOperation.Deleted => "deleted",
        _ => "modified",
    };

    public static FileEditOperation? FromRaw(string? raw) => raw switch
    {
        "created" => FileEditOperation.Created,
        "modified" => FileEditOperation.Modified,
        "deleted" => FileEditOperation.Deleted,
        _ => null,
    };
}

/// <summary>One file a tool call created, changed or deleted, with how many lines it added and removed when that can be told
/// from the call. Kept on the tool's row in the chat's log, so the Changed Files panel survives a relaunch.</summary>
/// <param name="Path">Absolute when the tool or the chat's folder made that possible; otherwise as the call gave it.</param>
/// <param name="Added">Lines added; null when neither the call nor its tool says (a command).</param>
/// <param name="Removed">Lines removed; null when the call doesn't say.</param>
[JsonConverter(typeof(FileEditJsonConverter))]
public sealed record FileEdit(string Path, FileEditOperation Operation, int? Added = null, int? Removed = null)
{
    /// <summary>The edit as JSON: <c>{path, operation, added?, removed?}</c>.</summary>
    public JsonObject ToJson()
    {
        var json = new JsonObject { ["path"] = Path, ["operation"] = Operation.RawValue() };
        if (Added is { } added) json["added"] = added;
        if (Removed is { } removed) json["removed"] = removed;
        return json;
    }

    /// <summary>An edit read back, or null when it isn't one this build can read (a later build's operation, a missing path).</summary>
    public static FileEdit? FromJson(JsonNode? node)
    {
        if (node is not JsonObject json) return null;
        if (json["path"] is not JsonValue pathValue || !pathValue.TryGetValue<string>(out var path) || path.Length == 0) return null;
        if (json["operation"] is not JsonValue opValue || !opValue.TryGetValue<string>(out var raw)
            || FileEditOperations.FromRaw(raw) is not { } operation) return null;
        int? added = null, removed = null;
        if (json["added"] is { } addedNode && (added = Count(addedNode)) is null) return null;
        if (json["removed"] is { } removedNode && (removed = Count(removedNode)) is null) return null;
        return new FileEdit(path, operation, added, removed);
    }

    /// <summary>A list of edits read back one by one: one this build can't read drops alone. Null when none is left.</summary>
    public static List<FileEdit>? ListFromJson(JsonNode? node)
    {
        if (node is not JsonArray array) return null;
        var kept = array.Select(FromJson).OfType<FileEdit>().ToList();
        return kept.Count == 0 ? null : kept;
    }

    public static JsonArray ListToJson(IEnumerable<FileEdit> edits) => new(edits.Select(e => (JsonNode)e.ToJson()).ToArray());

    private static int? Count(JsonNode node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue<double>(out var number)
            && number == Math.Floor(number) && number is >= int.MinValue and <= int.MaxValue ? (int)number : null;
}

/// <summary>Writes the Mac's shape; reads strictly (a value it can't read is a <see cref="JsonException"/> — lists are read
/// through <see cref="LenientFileEditListConverter"/>, which drops such an edit alone).</summary>
public sealed class FileEditJsonConverter : JsonConverter<FileEdit>
{
    public override FileEdit Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        return FileEdit.FromJson(JsonNode.Parse(document.RootElement.GetRawText()))
               ?? throw new JsonException("Not a file edit this build can read.");
    }

    public override void Write(Utf8JsonWriter writer, FileEdit value, JsonSerializerOptions options) => value.ToJson().WriteTo(writer);
}

/// <summary>A row's edits, read leniently: each on its own, so one this build doesn't understand drops alone and the chat still
/// loads; anything that isn't a list reads as none.</summary>
public sealed class LenientFileEditListConverter : JsonConverter<List<FileEdit>>
{
    public override List<FileEdit>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        return FileEdit.ListFromJson(JsonNode.Parse(document.RootElement.GetRawText()));
    }

    public override void Write(Utf8JsonWriter writer, List<FileEdit> value, JsonSerializerOptions options) =>
        FileEdit.ListToJson(value).WriteTo(writer);
}

/// <summary>A <see cref="FileEdit"/> placed in the chat: which prompt's turn made it, and when.</summary>
/// <param name="PromptId">The transcript entry of the user prompt whose turn made the edit (null before the first prompt).</param>
public sealed record FileEditRecord(FileEdit Edit, string? PromptId, DateTimeOffset At);

/// <summary>One row of the Changed Files panel: a file and everything done to it in the chosen span.</summary>
/// <param name="Operation">What the span did to it overall: created (and maybe edited since), edited, or deleted.</param>
/// <param name="Added">From the checkpoints' contents, else sums over the edits that knew their counts; null when none did.</param>
/// <param name="Touches">How many tool calls touched it (turns, where the calls aren't known).</param>
public sealed record ChangedFile(string Path, FileEditOperation Operation, int? Added, int? Removed, int Touches, DateTimeOffset LastAt)
{
    /// <summary>The file before and after, as the turns' checkpoints have it; null when none of them does (see
    /// <see cref="ChangedFiles"/>). What its diff is made of.</summary>
    public CheckpointFile? Recorded { get; init; }

    /// <summary>Whether <paramref name="other"/> is the same row, and shows the same diff.</summary>
    public bool Shows(ChangedFile other) =>
        this with { Recorded = null } == other with { Recorded = null }
        && (Recorded?.Before, Recorded?.After, Recorded?.Skipped, Recorded?.IsLate) == (other.Recorded?.Before, other.Recorded?.After, other.Recorded?.Skipped, other.Recorded?.IsLate);
}

/// <summary>
/// Working out which files a chat's tool calls touched, from the calls themselves.
///
/// <c>write_file</c> and <c>edit</c> say exactly which file and whether it was new (their <see cref="FileChange"/>s); their
/// arguments give the line counts. An <c>apply_patch</c> call (a plugin's) is read from its patch. A shell command is read
/// for the common ways a command changes files (<see cref="ShellEdits"/>: rm, mv, cp, sed -i and &gt; in bash; Remove-Item,
/// Move-Item, Set-Content and &gt; in PowerShell; del, move, ren and &gt; in cmd) — which catches most of what an agent does
/// with a shell, but not what a script it runs does (in a git repository the turn's checkpoint adds those).
/// </summary>
public static partial class FileEdits
{
    /// <summary>The tools whose arguments this reads.</summary>
    public static readonly IReadOnlySet<string> ToolNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "write_file", "edit", "apply_patch", "run_shell_command",
    };

    /// <summary>Blocks past this many lines (both sides together) count every line instead of being diffed.</summary>
    public const int MaxDiffedLines = 600;

    // MARK: From a finished call

    /// <summary>The files a finished call touched. <paramref name="changes"/> are the <see cref="FileChange"/>s the tool
    /// reported; <paramref name="output"/> its result (for an edit's occurrence count); <paramref name="baseFolder"/> the folder
    /// relative paths are resolved against; <paramref name="shell"/> the dialect a command is written in;
    /// <paramref name="looked"/> the files a command names that were looked at before and after it (<see cref="ToolResult.Looked"/>);
    /// <paramref name="lines"/> a whole file's line counts when the tool knows them (<see cref="ToolResult.Lines"/>).</summary>
    public static IReadOnlyList<FileEdit> Edits(string tool, string? arguments, string output, IReadOnlyList<FileChange> changes,
                                                string? baseFolder, ShellKind shell = ShellKind.Bash,
                                                IReadOnlyList<string>? looked = null, (int Added, int Removed)? lines = null)
    {
        var output_ = new List<FileEdit>();
        var args = arguments is null ? null : JsonArgs.Object(arguments);
        switch (tool)
        {
            case "write_file":
                var content = args is null ? null : JsonArgs.String(args, "content");
                foreach (var change in changes)
                {
                    int? all = content is null ? null : LineCount(content);
                    output_.Add(new FileEdit(ChangePath(change), Operation(change.Kind), lines?.Added ?? all,
                        lines?.Removed ?? (change.Kind == FileChangeKind.Created ? 0 : null)));
                }
                break;
            case "edit":
                var old = (args is null ? null : JsonArgs.String(args, "old_string")) ?? "";
                var @new = (args is null ? null : JsonArgs.String(args, "new_string")) ?? "";
                var (added, removed) = LineDelta(old, @new);
                var times = Math.Max(1, Occurrences(output));
                foreach (var change in changes)
                    output_.Add(new FileEdit(ChangePath(change), Operation(change.Kind), added * times, removed * times));
                break;
            case "apply_patch":
                if (args is not null && (JsonArgs.String(args, "input") ?? JsonArgs.String(args, "patch")) is { } patch)
                    output_ = PatchEdits(patch, baseFolder).ToList();
                break;
            case "run_shell_command":
                if (args is not null && JsonArgs.String(args, "command") is { } command)
                    output_ = ShellEdits.For(command, baseFolder, shell).Select(e => AsFound(e, changes, looked ?? [])).OfType<FileEdit>().ToList();
                break;
        }
        // Anything else a tool reported (a plugin's own file tools, what git saw a command change) counts too, without line counts.
        foreach (var change in changes)
        {
            var path = ChangePath(change);
            if (!output_.Any(e => SamePath(e.Path, path))) output_.Add(new FileEdit(path, Operation(change.Kind)));
        }
        return output_;
    }

    /// <summary>What a command line says of one file, put right by what the disk showed: a file seen to change changed the way it was
    /// seen to (<c>&gt;</c> may have made it), and one that was looked at and hadn't is left out (<c>rm</c> of a file that wasn't
    /// there). A folder isn't a file: what went into it or came out of it is listed by itself.</summary>
    private static FileEdit? AsFound(FileEdit said, IReadOnlyList<FileChange> changes, IReadOnlyList<string> looked)
    {
        if (changes.FirstOrDefault(c => SamePath(ChangePath(c), said.Path)) is { } change) return said with { Operation = Operation(change.Kind) };
        if (changes.Select(ChangePath).Concat(looked).Any(path => SamePath(path, said.Path) || IsInside(path, said.Path))) return null;
        // Nobody looked before the command ran: what is there now still tells a little.
        return Directory.Exists(said.Path) || (said.Operation == FileEditOperation.Deleted && File.Exists(said.Path)) ? null : said;
    }

    /// <summary>The edits of a call that finished (empty for one that touched nothing) — never throws: reading a call
    /// is a nicety, and a tool's result must not fail over it. A call that failed did nothing its arguments say, only what it
    /// reports itself (a subagent stopped half way, whose changes stay changed).</summary>
    public static IReadOnlyList<FileEdit> OfFinishedCall(string tool, string? arguments, string output, bool ok,
                                                         IReadOnlyList<FileChange> changes, string? baseFolder, ShellKind shell,
                                                         IReadOnlyList<string>? looked = null, (int Added, int Removed)? lines = null)
    {
        if (changes.Count == 0 && (!ok || !ToolNames.Contains(tool))) return [];
        try
        {
            return Edits(tool, ok ? arguments : null, output, changes, baseFolder, shell, looked, lines);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or RegexMatchTimeoutException
                                          or NotSupportedException or PathTooLongException or IndexOutOfRangeException)
        {
            return [];
        }
    }

    /// <summary>The edits of a Claude Code tool call (a Claude Code turn runs its own tools): Write and Edit as write_file and edit
    /// (their arguments have the same names), MultiEdit as the sum of its edits, Bash and PowerShell as commands in those shells.</summary>
    public static IReadOnlyList<FileEdit> OfClaudeCodeCall(string tool, JsonNode? input, string output, bool ok,
                                                           IReadOnlyList<FileChange> changes, string? baseFolder,
                                                           IReadOnlyList<string>? looked = null, (int Added, int Removed)? lines = null)
    {
        var arguments = input?.ToJsonString() ?? "{}";
        switch (tool)
        {
            case "MultiEdit" when ok && changes.Count > 0:
                var added = 0;
                var removed = 0;
                try
                {
                    foreach (var edit in ((input as JsonObject)?["edits"] as JsonArray ?? []).OfType<JsonObject>())
                    {
                        var (a, r) = LineDelta(JsonArgs.String(edit, "old_string") ?? "", JsonArgs.String(edit, "new_string") ?? "");
                        added += a;
                        removed += r;
                    }
                }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException)
                {
                    // (Input this can't read: the files still count, without line counts.)
                    return changes.Select(c => new FileEdit(ChangePath(c), Operation(c.Kind))).ToList();
                }
                return changes.Select(c => new FileEdit(ChangePath(c), Operation(c.Kind), added, removed)).ToList();
            case "PowerShell":
                return OfFinishedCall("run_shell_command", arguments, output, ok, changes, baseFolder, ShellKind.PowerShell, looked);
            default:
                var name = tool switch { "Write" => "write_file", "Edit" => "edit", "Bash" => "run_shell_command", _ => tool };
                return OfFinishedCall(name, arguments, output, ok, changes, baseFolder, ShellKind.Bash, looked, lines);
        }
    }

    /// <summary>For a tool row stored before edits were kept: what its name and preview (the path, or the command) still tell.
    /// No line counts, and a written file reads as edited (whether it was new isn't known).</summary>
    public static IReadOnlyList<FileEdit> Fallback(string tool, string preview, string? baseFolder, ShellKind shell = ShellKind.Bash)
    {
        var trimmed = preview.Trim();
        if (trimmed.Length == 0 || trimmed == tool) return [];
        try
        {
            return tool switch
            {
                "write_file" or "edit" => [new FileEdit(Resolve(trimmed, baseFolder), FileEditOperation.Modified)],
                "run_shell_command" => ShellEdits.For(trimmed, baseFolder, shell).Select(e => new FileEdit(e.Path, e.Operation)).ToList(),
                _ => [],
            };
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or RegexMatchTimeoutException)
        {
            return [];
        }
    }

    private static FileEditOperation Operation(FileChangeKind kind) => kind switch
    {
        FileChangeKind.Created => FileEditOperation.Created,
        FileChangeKind.Deleted => FileEditOperation.Deleted,
        _ => FileEditOperation.Modified,
    };

    private static string ChangePath(FileChange change) => Resolve(change.Path, null);

    // MARK: Lines

    /// <summary>Lines in <paramref name="text"/>; a final line break doesn't start another line.</summary>
    public static int LineCount(string text)
    {
        if (text.Length == 0) return 0;
        var lines = 0;
        foreach (var c in text) if (c == '\n') lines++;
        if (text[^1] != '\n') lines++;
        return lines;
    }

    /// <summary>Lines added and removed going from <paramref name="old"/> to <paramref name="new"/>: a line diff, so lines the
    /// two blocks share aren't counted. Blocks too big to diff cheaply count every line on each side.</summary>
    public static (int Added, int Removed) LineDelta(string old, string @new)
    {
        var before = LineDiff.Lines(old).Length;
        var after = LineDiff.Lines(@new).Length;
        if (before + after > MaxDiffedLines) return (after, before);
        return LineDiff.Count(old, @new);
    }

    /// <summary>"replaced 3 occurrences" in an edit's result.</summary>
    private static int Occurrences(string output)
    {
        var match = OccurrencesPattern().Match(output);
        return match.Success && int.TryParse(match.Groups[1].Value, out var n) ? n : 1;
    }

    [GeneratedRegex(@"replaced (\d+) occurrence", RegexOptions.CultureInvariant, 200)]
    private static partial Regex OccurrencesPattern();

    // MARK: Patches

    /// <summary>The files an <c>*** Begin Patch</c> style patch adds, updates, deletes or moves.</summary>
    public static IReadOnlyList<FileEdit> PatchEdits(string patch, string? baseFolder)
    {
        var output = new List<FileEdit>();
        int? current = null;
        foreach (var raw in patch.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (Value(line, "*** Add File: ") is { } added)
            {
                output.Add(new FileEdit(Resolve(added, baseFolder), FileEditOperation.Created, 0, 0));
                current = output.Count - 1;
            }
            else if (Value(line, "*** Update File: ") is { } updated)
            {
                output.Add(new FileEdit(Resolve(updated, baseFolder), FileEditOperation.Modified, 0, 0));
                current = output.Count - 1;
            }
            else if (Value(line, "*** Delete File: ") is { } deleted)
            {
                output.Add(new FileEdit(Resolve(deleted, baseFolder), FileEditOperation.Deleted));
                current = null;
            }
            else if (Value(line, "*** Move to: ") is { } moved && current is { } index)
            {
                // The old name goes; the new one carries the changes.
                var from = output[index];
                output[index] = new FileEdit(from.Path, FileEditOperation.Deleted);
                output.Add(new FileEdit(Resolve(moved, baseFolder), FileEditOperation.Created, from.Added, from.Removed));
                current = output.Count - 1;
            }
            else if (line.StartsWith("***", StringComparison.Ordinal))
            {
                current = null;
            }
            else if (current is { } at)
            {
                if (line.StartsWith('+')) output[at] = output[at] with { Added = (output[at].Added ?? 0) + 1 };
                if (line.StartsWith('-')) output[at] = output[at] with { Removed = (output[at].Removed ?? 0) + 1 };
            }
        }
        return output;
    }

    private static string? Value(string line, string prefix)
    {
        if (!line.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var rest = line[prefix.Length..].Trim(' ', '\t');
        return rest.Length == 0 ? null : rest;
    }

    // MARK: Paths
    //
    // Read the same on every machine, so a chat (and these tests) mean one thing wherever they run: a path that starts with a
    // drive ("C:\", "C:/") or "\\server\share" is a Windows path, separated and compared as Windows does (either slash, any
    // case); one that starts with "/" is a POSIX path.

    /// <summary>Whether <paramref name="path"/> is a Windows path with a drive or a share.</summary>
    public static bool IsWindowsRooted(string path) =>
        (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':' && (path.Length == 2 || path[2] is '\\' or '/'))
        || path.StartsWith(@"\\", StringComparison.Ordinal);

    /// <summary>The drive of a Windows path ("C:"), or null.</summary>
    internal static string? DriveOf(string? path) =>
        path is { Length: >= 2 } p && char.IsAsciiLetter(p[0]) && p[1] == ':' ? p[..2] : null;

    /// <summary>The user's home folder, for "~".</summary>
    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary><paramref name="path"/> made absolute against <paramref name="baseFolder"/> (a leading "~" is the home folder;
    /// "\x" is the top of the base's drive), "." and ".." taken out. A relative path with no base stays as given.</summary>
    public static string Resolve(string path, string? baseFolder)
    {
        if (path == "~") path = Home;
        else if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith(@"~\", StringComparison.Ordinal)) path = Home + path[1..];
        if (IsWindowsRooted(path) || path.StartsWith('/')) return Normalize(path);
        if (path.StartsWith('\\') && DriveOf(baseFolder) is { } drive) return Normalize(drive + path);
        if (string.IsNullOrEmpty(baseFolder)) return path;
        var windows = IsWindowsRooted(baseFolder) || (!baseFolder.StartsWith('/') && baseFolder.Contains('\\'));
        var joined = baseFolder.TrimEnd('\\', '/') + (windows ? "\\" : "/") + path;
        return Normalize(joined);
    }

    /// <summary>A rooted path with "." and ".." resolved and one kind of separator (Windows' for a Windows path).</summary>
    internal static string Normalize(string path)
    {
        var windows = IsWindowsRooted(path);
        string root;
        string rest;
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            // \\server\share\…: the server and share are the root.
            var parts = path[2..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return path;
            root = $@"\\{parts[0]}\{parts[1]}\";
            rest = string.Join('\\', parts.Skip(2));
        }
        else if (windows)
        {
            root = char.ToUpperInvariant(path[0]) + @":\";
            rest = path.Length > 2 ? path[3..] : "";
        }
        else if (path.StartsWith('/'))
        {
            root = "/";
            rest = path[1..];
        }
        else return path;
        var separators = windows ? new[] { '\\', '/' } : new[] { '/' };
        var kept = new List<string>();
        foreach (var part in rest.Split(separators, StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (kept.Count > 0) kept.RemoveAt(kept.Count - 1);
                continue;
            }
            kept.Add(part);
        }
        var joined = root + string.Join(windows ? '\\' : '/', kept);
        return joined.Length > root.Length || windows ? joined : root;
    }

    /// <summary>Whether two paths name the same file (Windows paths in any case).</summary>
    public static bool SamePath(string a, string b) => string.Equals(a, b, ComparisonFor(a));

    private static StringComparison ComparisonFor(string path) =>
        IsWindowsRooted(path) || OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Whether <paramref name="path"/> is in <paramref name="folder"/> or a folder in it.</summary>
    private static bool IsInside(string path, string folder) =>
        path.Length > folder.Length && path[folder.Length] is '\\' or '/' && path.StartsWith(folder, ComparisonFor(folder));

    /// <summary>What two spellings of one file have in common.</summary>
    internal static string Key(string path) => IsWindowsRooted(path) || OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;

    /// <summary><paramref name="path"/> as the panel shows it: relative to <paramref name="root"/> when it's inside it, otherwise
    /// with "~" for the home folder.</summary>
    public static string DisplayPath(string path, string? root)
    {
        if (!string.IsNullOrEmpty(root))
        {
            var trimmed = root.TrimEnd('\\', '/');
            var separator = IsWindowsRooted(root) || (!root.StartsWith('/') && root.Contains('\\')) ? '\\' : '/';
            var prefix = trimmed + separator;
            if (path.StartsWith(prefix, ComparisonFor(path))) return path[prefix.Length..];
        }
        var home = Home.TrimEnd('\\', '/');
        if (home.Length > 0)
        {
            foreach (var separator in new[] { '\\', '/' })
            {
                if (path.StartsWith(home + separator, ComparisonFor(path))) return "~" + path[home.Length..];
            }
        }
        return path;
    }

    /// <summary>The folder part of a path as shown ("src\app" of "src\app\main.cs"; "" for a bare name).</summary>
    public static string FolderOf(string shownPath)
    {
        var at = shownPath.TrimEnd('\\', '/').LastIndexOfAny(['\\', '/']);
        return at <= 0 ? (at == 0 ? shownPath[..1] : "") : shownPath[..at];
    }

    /// <summary>The last part of a path ("main.cs").</summary>
    public static string NameOf(string path)
    {
        var trimmed = path.TrimEnd('\\', '/');
        var at = trimmed.LastIndexOfAny(['\\', '/']);
        return at < 0 ? trimmed : trimmed[(at + 1)..];
    }

    // MARK: The panel's rows

    /// <summary>One row per file, the most recently touched first. <paramref name="promptId"/> limits it to that prompt's turn;
    /// null takes the whole chat.</summary>
    public static IReadOnlyList<ChangedFile> Summarize(IEnumerable<FileEditRecord> records, string? promptId)
    {
        var rows = new Dictionary<string, ChangedFile>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            if (promptId is not null && record.PromptId != promptId) continue;
            var edit = record.Edit;
            var key = Key(edit.Path);
            if (!rows.TryGetValue(key, out var row))
            {
                rows[key] = new ChangedFile(edit.Path, edit.Operation, edit.Added, edit.Removed, 1, record.At);
                continue;
            }
            rows[key] = row with
            {
                Operation = Merged(row.Operation, edit.Operation),
                Added = edit.Added is { } added ? (row.Added ?? 0) + added : row.Added,
                Removed = edit.Removed is { } removed ? (row.Removed ?? 0) + removed : row.Removed,
                Touches = row.Touches + 1,
                LastAt = record.At > row.LastAt ? record.At : row.LastAt,
            };
        }
        return rows.Values.OrderByDescending(r => r.LastAt).ThenBy(r => r.Path, StringComparer.Ordinal).ToList();
    }

    /// <summary>What a file amounts to after <paramref name="first"/> and then <paramref name="next"/>.</summary>
    internal static FileEditOperation Merged(FileEditOperation first, FileEditOperation next) => (first, next) switch
    {
        (_, FileEditOperation.Deleted) => FileEditOperation.Deleted,
        (FileEditOperation.Created, _) => FileEditOperation.Created,   // new in this span, edited since
        (FileEditOperation.Deleted, _) => FileEditOperation.Modified,  // deleted and written again: replaced
        _ => FileEditOperation.Modified,
    };
}
