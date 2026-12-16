using System.Text;

namespace Vision.Core;

// MARK: - Pictures and files a prompt carried, written out as lines (Vision for macOS 0.22)
//
// A picture sent in a chat is kept with it (AttachmentStore.SaveImage), and a file keeps the path it was attached from. A
// prompt recalled into the box — Up in an empty box, Ctrl+Up / Ctrl+Down, the Prompts panel's "Add to composer" — writes
// each one out under its words: "Attached image: C:\…\images\0123456789abcdef\shot.png", "Attached file: C:\…\plan.pdf".
// The composer shows those lines as picture and file cards while they are in the text, and sending the prompt attaches
// each one still on disk again, so the model gets the picture (or the file) as well as its path. The lines stay in the
// text; a line the text already has is never written twice.

/// <summary>A picture or file named by full path in a prompt's "Attached image:" / "Attached file:" line.</summary>
public sealed record AttachedPath(bool IsImage, string Path)
{
    public static AttachedPath Image(string path) => new(true, path);
    public static AttachedPath File(string path) => new(false, path);

    /// <summary>The line it is written as.</summary>
    public string Line => (IsImage ? AttachedLines.ImagePrefix : AttachedLines.FilePrefix) + Path;

    /// <summary>What a card shows: the last part of the path.</summary>
    public string Name => AttachedLines.LastPart(Path);

    // Windows paths: "C:\A.png" and "c:\a.png" are the same file.
    public bool Equals(AttachedPath? other) =>
        other is not null && IsImage == other.IsImage && string.Equals(Path, other.Path, StringComparison.OrdinalIgnoreCase);

    public override int GetHashCode() => HashCode.Combine(IsImage, StringComparer.OrdinalIgnoreCase.GetHashCode(Path));
}

/// <summary>A picture or file a sent prompt carried, where it is on disk — kept with the prompt's record as
/// <c>"attachmentFiles": [{"name", "kind", "bytes", "path"}]</c>, the shape Vision for macOS writes.</summary>
public sealed record KeptAttachment(string Name, bool IsImage, long Bytes, string? Path);

public static class AttachedLines
{
    /// <summary>How a picture is written in a recalled prompt, before its full path.</summary>
    public const string ImagePrefix = "Attached image: ";
    /// <summary>How a file is written in a recalled prompt, before its full path.</summary>
    public const string FilePrefix = "Attached file: ";

    /// <summary>The picture or file a line names, or null when it isn't one ("Attached image: C:\…" or "Attached file:
    /// C:\…", the path full; spaces around it don't count, the prefix is as written).</summary>
    public static AttachedPath? Parse(string line)
    {
        foreach (var (prefix, image) in new[] { (ImagePrefix, true), (FilePrefix, false) })
        {
            if (!line.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var path = line[prefix.Length..].Trim();
            return PromptPaths.IsAbsolute(path) ? new AttachedPath(image, path) : null;
        }
        return null;
    }

    /// <summary>Whether <paramref name="text"/> may name a picture or file at all: a quick look before reading it line by line.</summary>
    public static bool MayName(string text) => text.Contains("Attached ", StringComparison.Ordinal);

    /// <summary>The pictures and files a text names by path, anywhere in it, each once and in order — what the composer
    /// shows as cards while a recalled prompt is in the box.</summary>
    public static IReadOnlyList<AttachedPath> Referenced(string text)
    {
        if (!MayName(text)) return [];
        var seen = new HashSet<AttachedPath>();
        var output = new List<AttachedPath>();
        foreach (var (start, end) in Lines(text))
        {
            if (Parse(text[start..end]) is { } link && seen.Add(link)) output.Add(link);
        }
        return output;
    }

    /// <summary>
    /// <paramref name="text"/> with a line for each of <paramref name="links"/> it doesn't have yet: under the words after a
    /// blank line, or straight under the lines already there. Linked paths ("@C:\src\", <see cref="PromptPaths"/>) stay the
    /// last block, so the transcript still shows them as chips.
    /// </summary>
    public static string Compose(string text, IEnumerable<AttachedPath> links)
    {
        var named = Referenced(text).ToHashSet();
        var adding = links.Where(l => named.Add(l)).Select(l => l.Line).ToList();
        if (adding.Count == 0) return text;
        var parts = PromptPaths.Split(text);
        var words = parts.Linked.Count > 0 ? parts.Typed : text.TrimEnd();
        var block = string.Join("\n", adding);
        string body;
        if (words.Length == 0) body = block;
        else body = words + (Parse(LastLine(words)) is not null ? "\n" : "\n\n") + block;
        return parts.Linked.Count > 0 ? PromptPaths.Compose(body, parts.Linked.Select(l => l.Path)) : body;
    }

    /// <summary>A prompt as it comes back into the box: its words, then a line for every picture and file it carried that
    /// is still kept on disk. A line the text already has isn't written twice — nor is the kept copy of a picture a typed
    /// line named (see <see cref="Covers"/>) — so a prompt that was sent with its lines comes back the same.</summary>
    public static string RecallText(string text, IEnumerable<KeptAttachment>? attachments)
    {
        if (attachments is null) return text;
        var named = Referenced(text);
        var links = new List<AttachedPath>();
        foreach (var file in attachments)
        {
            if (file.Path is not { } path || !PromptPaths.IsAbsolute(path) || named.Any(n => Covers(n, file))) continue;
            links.Add(new AttachedPath(file.IsImage, path));
        }
        return links.Count == 0 ? text : Compose(text, links);
    }

    /// <summary>
    /// Whether <paramref name="file"/>, kept with a message, is what <paramref name="link"/> names: the same path, or — for a
    /// picture line whose path is outside the chat's kept pictures (typed or pasted) — the copy sending it made (kept under
    /// the file's own name, or with ".png" when it was re-encoded). A line that names a kept picture matches by path only,
    /// so two pictures that only share a name stay two.
    /// </summary>
    public static bool Covers(AttachedPath link, KeptAttachment file)
    {
        if (file.Path is not { } path) return false;
        if (string.Equals(path, link.Path, StringComparison.OrdinalIgnoreCase)) return true;
        if (!link.IsImage || !file.IsImage || IsKeptPicture(link.Path) || !IsKeptPicture(path)) return false;
        var own = LastPart(link.Path);
        var dot = own.LastIndexOf('.');
        var png = (dot > 0 ? own[..dot] : own) + ".png";
        var names = new[] { own, png };
        if (!names.Any(n => string.Equals(n, file.Name, StringComparison.OrdinalIgnoreCase))) return false;
        return string.Equals(LastPart(path), AttachmentStore.SafeFileName(file.Name), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether <paramref name="path"/> is a picture kept with a chat: …\images\&lt;16 hex digits&gt;\&lt;name&gt;
    /// (<see cref="AttachmentStore.SaveImage"/>).</summary>
    public static bool IsKeptPicture(string path)
    {
        var parts = path.Split('\\', '/');
        if (parts.Length < 3) return false;
        var hash = parts[^2];
        return string.Equals(parts[^3], AttachmentStore.ImagesFolder, StringComparison.OrdinalIgnoreCase)
            && hash.Length == 16 && hash.All(char.IsAsciiHexDigit) && parts[^1].Length > 0;
    }

    /// <summary><paramref name="text"/> without the lines that name <paramref name="link"/> (a card's × in the composer). When
    /// what's left ends in blank lines only because the line went, they go too.</summary>
    public static string Removing(AttachedPath link, string text)
    {
        var all = Lines(text);
        var output = new StringBuilder(text.Length);
        var keptAny = false;
        var removed = false;
        var removedAtEnd = false;
        for (var index = 0; index < all.Count; index++)
        {
            var (start, end) = all[index];
            if (Equals(Parse(text[start..end]), link))
            {
                removed = true;
                removedAtEnd = all.Skip(index + 1).All(l =>
                    string.IsNullOrWhiteSpace(text[l.Start..l.End]) || Equals(Parse(text[l.Start..l.End]), link));
                continue;
            }
            // The break before this line, as the text had it ("\n" or a pasted "\r\n").
            if (keptAny) output.Append(text, all[index - 1].End, start - all[index - 1].End);
            output.Append(text, start, end - start);
            keptAny = true;
        }
        if (!removed) return text;
        return removedAtEnd ? output.ToString().TrimEnd() : output.ToString();
    }

    /// <summary>What a recalled prompt's sent message kept: each picture's copy with the chat (<paramref name="imagePath"/>
    /// turns a badge's preview into its full path, null when it is gone) and each file's own path.</summary>
    public static IReadOnlyList<KeptAttachment> Kept(IEnumerable<AttachmentBadge> badges, Func<string, string?> imagePath,
                                                    IReadOnlyList<long>? bytes = null)
    {
        var output = new List<KeptAttachment>();
        var index = 0;
        foreach (var badge in badges)
        {
            var size = bytes is not null && index < bytes.Count ? bytes[index] : 0;
            index++;
            var path = badge.HasPreview ? imagePath(badge.Preview!) : badge.Image ? null : badge.Path;
            if (path is null || !PromptPaths.IsAbsolute(path)) continue;
            output.Add(new KeptAttachment(badge.Name, badge.Image, size, path));
        }
        return output;
    }

    /// <summary>The bubble's text: the trailing "Attached …" lines go (the cards under it show them), the rest stays.</summary>
    public static string WithoutTrailingLines(string text)
    {
        if (!MayName(text)) return text;
        var all = Lines(text);
        var cut = text.Length;
        var any = false;
        for (var k = all.Count - 1; k >= 0; k--)
        {
            var line = text[all[k].Start..all[k].End];
            if (line.Trim().Length == 0)
            {
                if (!any) continue;
                break;
            }
            if (Parse(line) is null) break;
            any = true;
            cut = all[k].Start;
        }
        return any ? text[..cut].TrimEnd() : text;
    }

    // MARK: Reading what the lines name

    /// <summary>What sending a prompt's lines found on disk.</summary>
    public sealed record Loaded(IReadOnlyList<(AttachedPath Link, byte[] Data)> Found, IReadOnlyList<AttachedPath> Missing);

    /// <summary>Read the pictures and files <paramref name="links"/> name, to send them again: a picture only when its
    /// header says it is one (checked before reading the file whole), anything only up to <paramref name="maxBytes"/>.
    /// Whatever isn't there, isn't a picture, or is too large is <see cref="Loaded.Missing"/> (its line goes as text).
    /// Reads files, so call it off the UI thread.</summary>
    public static Loaded Load(IEnumerable<AttachedPath> links, long maxBytes)
    {
        var found = new List<(AttachedPath, byte[])>();
        var missing = new List<AttachedPath>();
        foreach (var link in links.Distinct())
        {
            try
            {
                var info = new FileInfo(link.Path);
                if (!info.Exists || info.Length > maxBytes || (link.IsImage && !LooksLikePicture(link.Path)))
                {
                    missing.Add(link);
                    continue;
                }
                found.Add((link, System.IO.File.ReadAllBytes(link.Path)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                missing.Add(link);
            }
        }
        return new Loaded(found, missing);
    }

    /// <summary>The chat's note when lines named what wasn't there to attach.</summary>
    public static string MissingNote(IReadOnlyList<AttachedPath> missing)
    {
        var names = string.Join(", ", missing.Select(m => $"`{m.Path}`"));
        var what = missing.All(m => m.IsImage) ? "Picture" : missing.Any(m => m.IsImage) ? "Picture and file" : "File";
        return missing.Count == 1
            ? $"{what} not found, so its line went as plain text: {names}"
            : $"{(what == "Picture and file" ? "Pictures and files" : what + "s")} not found, so their lines went as plain text: {names}";
    }

    /// <summary>Whether a file starts like a picture Vision can send: PNG, JPEG, GIF, BMP, WebP or TIFF.</summary>
    public static bool LooksLikePicture(string path)
    {
        var head = new byte[12];
        int read;
        using (var stream = System.IO.File.OpenRead(path)) read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        return IsPicture(head.AsSpan(0, read));
    }

    /// <summary>Whether <paramref name="head"/> (a file's first bytes) is a picture's header.</summary>
    public static bool IsPicture(ReadOnlySpan<byte> head) =>
        head.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47])
        || head.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF])
        || head.StartsWith("GIF8"u8)
        || head.StartsWith("BM"u8)
        || (head.Length >= 12 && head[..4].SequenceEqual("RIFF"u8) && head[8..12].SequenceEqual("WEBP"u8))
        || head.StartsWith((ReadOnlySpan<byte>)[0x49, 0x49, 0x2A, 0x00])
        || head.StartsWith((ReadOnlySpan<byte>)[0x4D, 0x4D, 0x00, 0x2A]);

    // MARK: Helpers

    /// <summary>The last part of a Windows or Unix path (a folder's closing separator ignored).</summary>
    internal static string LastPart(string path)
    {
        var bare = path.TrimEnd('\\', '/');
        var name = bare[(bare.LastIndexOfAny(['\\', '/']) + 1)..];
        return name.Length > 0 ? name : path;
    }

    /// <summary>Each line's range in the text, without its break ("\n", or "\r\n" as pasted).</summary>
    private static List<(int Start, int End)> Lines(string text)
    {
        var output = new List<(int, int)>();
        var start = 0;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && text[i] != '\n') continue;
            var end = i > start && text[i - 1] == '\r' ? i - 1 : i;
            output.Add((start, end));
            start = i + 1;
        }
        return output;
    }

    private static string LastLine(string text)
    {
        var lines = Lines(text);
        return text[lines[^1].Start..lines[^1].End];
    }
}
