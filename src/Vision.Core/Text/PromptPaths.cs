using System.Text.RegularExpressions;

namespace Vision.Core;

// MARK: - Files and folders linked to a prompt (issue #3)
//
// A folder dropped on the chat, a file dropped with Alt held, a file too large to attach, a paste of several paths, or
// "Mention in Chat" links the file or folder to the prompt by its path rather than sending what is in it. The composer
// and the sent message show each one as a small chip — a folder or file icon and its name, the whole path in its
// tooltip — but the prompt itself carries every one as a full absolute path, one "@path" per line after what was typed.
// So the model reads absolute paths, and a prompt recalled as text (Up in an empty box, the Prompts panel, Copy, a task,
// the saved chat) shows them too.

/// <summary>A file or folder linked to a prompt by its full path. A folder's path ends with a separator ("C:\src\app\"),
/// so the prompt — and the model reading it — can tell it is a folder.</summary>
public sealed record LinkedPath(string Path)
{
    /// <summary>A picture named by its path ("Attached image: C:\…\shot.png", see <see cref="PromptPaths.ImagePrefix"/>): sent as
    /// a picture with the prompt again while the file is there. A picture linked like any file ("@C:\…\shot.png") is not.</summary>
    public bool IsImage { get; init; }

    public bool IsFolder => !IsImage && (Path.EndsWith('\\') || Path.EndsWith('/'));

    /// <summary>The path without a folder's closing separator (a drive or the root keeps its own).</summary>
    public string Bare
    {
        get
        {
            var trimmed = Path.TrimEnd('\\', '/');
            if (trimmed.Length == 0) return Path;
            if (trimmed.Length == 2 && trimmed[1] == ':') return Path;
            return trimmed;
        }
    }

    /// <summary>The last part of the path: "report.pdf", "app" (a drive stays "C:\").</summary>
    public string Name
    {
        get
        {
            var bare = Bare;
            if (bare.EndsWith('\\') || bare.EndsWith('/')) return bare;
            var name = bare[(bare.LastIndexOfAny(['\\', '/']) + 1)..];
            return name.Length > 0 ? name : bare;
        }
    }

    /// <summary>The chip's tooltip: the whole path, then what it is.</summary>
    public string Tooltip => IsImage
        ? $"{Path}\nPicture named by its path: sent as a picture with the prompt while the file is there."
        : $"{Path}\n{(IsFolder ? "Folder" : "File")} linked by its path: the agent reads it from there.";

    /// <summary>A picture named by its path.</summary>
    public static LinkedPath Image(string path) => new(path) { IsImage = true };
}

public static partial class PromptPaths
{
    /// <summary>A paste becomes chips only when it is this many paths or more: one path pasted into a sentence stays text.</summary>
    public const int PasteMinimum = 2;

    /// <summary>A paste of more lines than this is text, whatever it holds.</summary>
    private const int PasteMaximum = 200;

    /// <summary>Whether <paramref name="path"/> is a full path: "C:\…", "\\server\share\…" or "/…".</summary>
    public static bool IsAbsolute(string path) =>
        (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/')
        || (path.Length > 2 && path.StartsWith(@"\\", StringComparison.Ordinal))
        || path.StartsWith('/');

    /// <summary>Whether <paramref name="path"/> is on a network share ("\\server\share\…"): checking that it is there can
    /// block for the share's whole timeout when the server is away, so the UI thread does not.</summary>
    public static bool IsNetwork(string path) => path.Length > 2 && path.StartsWith(@"\\", StringComparison.Ordinal);

    /// <summary>Link <paramref name="fullPath"/> to a prompt's <paramref name="links"/> once: a folder (as
    /// <paramref name="isFolder"/> says) ends with a separator, and a path already linked, in any case, is not added again.
    /// False when it was already there.</summary>
    public static bool AddLink(IList<LinkedPath> links, string fullPath, Func<string, bool> isFolder)
    {
        if (fullPath.Length == 0) return false;
        var link = new LinkedPath(isFolder(fullPath) ? AsFolder(fullPath) : fullPath);
        if (links.Any(l => string.Equals(l.Bare, link.Bare, StringComparison.OrdinalIgnoreCase))) return false;
        links.Add(link);
        return true;
    }

    /// <summary>What a file dropped or picked for a prompt becomes.</summary>
    public enum Staging { Skip, Attach, Link }

    /// <summary>A folder, or a file dropped with Alt held (<paramref name="linkFiles"/>), is linked; a file larger than
    /// <paramref name="maxBytes"/> is linked too, since it cannot be attached; any other file is attached; a path that is
    /// not there is skipped. <paramref name="fileLength"/> is null when no file is there.</summary>
    public static Staging Stage(bool isFolder, long? fileLength, bool linkFiles, long maxBytes) =>
        isFolder ? Staging.Link
        : fileLength is not { } length ? Staging.Skip
        : linkFiles || length > maxBytes ? Staging.Link
        : Staging.Attach;

    /// <summary>The path of a folder, ending with one separator.</summary>
    public static string AsFolder(string path)
    {
        if (path.EndsWith('\\') || path.EndsWith('/')) return path;
        return path + (path.Contains('\\') || !path.Contains('/') ? '\\' : '/');
    }

    /// <summary>"@C:\src\app\" — in quotes when the path has a space in it.</summary>
    public static string Mention(string path) => "@" + (path.Any(char.IsWhiteSpace) ? $"\"{path}\"" : path);

    /// <summary>The prompt as it is sent and kept: what was typed, a blank line, then each linked path on a line of its own.</summary>
    public static string Compose(string typed, IEnumerable<string> paths) => ComposeLinks(typed, paths.Select(p => new LinkedPath(p)));

    /// <summary>The prompt as it is sent and kept: what was typed (its trailing white space trimmed), a blank line, then a
    /// line per link (<see cref="Line"/>). A link whose line the text already carries anywhere — a recalled prompt sent again
    /// with its chip — isn't written twice, and a text that already ends with link lines gets the new ones right under them,
    /// so a prompt is always one block of links at its end. With nothing typed the lines are the whole prompt.</summary>
    public static string ComposeLinks(string typed, IEnumerable<LinkedPath> links)
    {
        var body = typed.TrimEnd();
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var endsWithLinks = false;
        foreach (var line in body.Split('\n'))
        {
            var found = LinksOn(line.Trim());
            endsWithLinks = found is not null;
            foreach (var link in found ?? []) present.Add(Key(link));
        }
        var lines = links.Where(l => l.Path.Length > 0 && present.Add(Key(l))).Select(Line).ToList();
        if (lines.Count == 0) return body;
        var block = string.Join("\n", lines);
        if (body.Length == 0) return block;
        return body + (endsWithLinks ? "\n" : "\n\n") + block;
    }

    /// <summary>What makes two links the same: the kind (a picture line or a path link) and the path, in any case, a folder
    /// with or without its closing separator.</summary>
    private static string Key(LinkedPath link) => (link.IsImage ? "image|" : "path|") + link.Bare;

    /// <summary>A prompt taken apart for the transcript: what was typed, and the files and folders linked after it.</summary>
    public sealed record Parts(string Typed, IReadOnlyList<LinkedPath> Linked);

    /// <summary>Undo <see cref="Compose"/>: the trailing lines made only of "@path" mentions of full paths (or "Attached image:"
    /// lines, and the Mac's "Attached file:" / "Attached folder:" lines) are the links, the rest is what was typed. A mention
    /// inside a sentence stays part of the text.</summary>
    public static Parts Split(string text)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n') starts.Add(i + 1);
        }
        var linked = new List<LinkedPath>();
        var cut = text.Length;
        for (var k = starts.Count - 1; k >= 0; k--)
        {
            var end = k + 1 < starts.Count ? starts[k + 1] - 1 : text.Length;
            var line = text[starts[k]..end].Trim();
            if (line.Length == 0)
            {
                // Blank lines after the last mention are nothing; one before the block ends it.
                if (linked.Count == 0) continue;
                break;
            }
            if (LinksOn(line) is not { } mentions) break;
            linked.InsertRange(0, mentions);
            cut = starts[k];
        }
        return linked.Count == 0 ? new Parts(text, []) : new Parts(text[..cut].TrimEnd(), linked);
    }

    /// <summary>The paths a line of nothing but "@path" mentions links; null when it holds anything else.</summary>
    private static List<LinkedPath>? Mentions(string line)
    {
        var found = new List<LinkedPath>();
        var i = 0;
        while (true)
        {
            while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
            if (i == line.Length) break;
            if (line[i] != '@') return null;
            i++;
            string path;
            if (i < line.Length && line[i] == '"')
            {
                var close = line.IndexOf('"', i + 1);
                if (close < 0) return null;
                path = line[(i + 1)..close];
                i = close + 1;
                if (i < line.Length && !char.IsWhiteSpace(line[i])) return null;
            }
            else
            {
                var start = i;
                while (i < line.Length && !char.IsWhiteSpace(line[i])) i++;
                path = line[start..i];
            }
            if (!IsAbsolute(path)) return null;
            found.Add(new LinkedPath(path));
        }
        return found.Count > 0 ? found : null;
    }

    /// <summary>The paths a paste links instead of pasting as text: <see cref="PastedPaths"/>, when every one is there (as
    /// <paramref name="exists"/> says). A path on a network share is not checked — the agent says so if it is gone —
    /// so a paste never waits on a server that is away. Null: the paste is text.</summary>
    public static IReadOnlyList<string>? PasteLinks(string text, Func<string, bool> exists) =>
        PastedPaths(text) is { } paths && paths.All(p => IsNetwork(p) || exists(p)) ? paths : null;

    /// <summary>The prompt with every "@C:\…" mention of a Windows drive path passed through <paramref name="map"/> — for
    /// Claude Code inside WSL, which reaches C:\ as /mnt/c. The prompt kept in the chat keeps the Windows paths.</summary>
    public static string MapMentions(string text, Func<string, string> map) =>
        DriveImageLine().Replace(DriveMention().Replace(text, m =>
        {
            var quoted = m.Groups["q"].Success;
            var path = quoted ? m.Groups["q"].Value : m.Groups["p"].Value;
            var mapped = map(path);
            return m.Groups["lead"].Value + "@" + (quoted || mapped.Any(char.IsWhiteSpace) ? $"\"{mapped}\"" : mapped);
        }), m => m.Groups["lead"].Value + ImagePrefix + map(m.Groups["p"].Value) + m.Groups["tail"].Value);

    /// <summary>An "Attached image: C:\…" line (a picture named by its path).</summary>
    [GeneratedRegex(@"^(?<lead>[ \t]*)Attached image: (?<p>[A-Za-z]:[\\/][^\r\n]*?)(?<tail>[ \t]*\r?)$", RegexOptions.Multiline)]
    private static partial Regex DriveImageLine();

    [GeneratedRegex(@"(?<lead>^|\s)@(?:""(?<q>[A-Za-z]:[\\/][^""]*)""|(?<p>[A-Za-z]:[\\/]\S*))", RegexOptions.Multiline)]
    private static partial Regex DriveMention();

    /// <summary>The paths in pasted text made only of full paths, one per line — as Explorer's "Copy as path" gives them, in
    /// quotes or not, with or without an "@" — when there are at least <see cref="PasteMinimum"/>; otherwise null (the paste
    /// is text). Whether each one exists is for the caller to check.</summary>
    public static IReadOnlyList<string>? PastedPaths(string text)
    {
        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (lines.Count < PasteMinimum || lines.Count > PasteMaximum) return null;
        var paths = new List<string>(lines.Count);
        foreach (var line in lines)
        {
            var path = line.StartsWith('@') ? line[1..] : line;
            if (path.Length >= 2 && path[0] == '"' && path[^1] == '"') path = path[1..^1];
            if (path.Contains('"') || !IsAbsolute(path)) return null;
            paths.Add(path);
        }
        return paths;
    }
}
