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

/// <summary>Why the picture or file a line names doesn't go with the prompt (the line still goes, as text).</summary>
public enum AttachedProblem
{
    /// <summary>Nothing is at its path.</summary>
    NotFound,
    /// <summary>Larger than an attachment may be (25 MB).</summary>
    TooLarge,
    /// <summary>It couldn't be read: not a picture Vision can send (by its header, or it won't decode), or not readable.</summary>
    Unreadable,
}

/// <summary>A line whose picture or file didn't go with the prompt, and why.</summary>
public sealed record SkippedLine(AttachedPath Link, AttachedProblem Problem);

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

    /// <summary>
    /// A prompt as it comes back into the box: its words, then a line for every picture and file it carried. A line the
    /// text already has isn't written twice — nor is the kept copy of a picture a typed line named (see <see cref="Covers"/>)
    /// — so a prompt that was sent with its lines comes back the same. A line naming the same picture kept with another chat
    /// (a prompt recalled from there with Ctrl+Up and sent here) is written with this message's copy instead, which stays
    /// when that chat is deleted.
    /// </summary>
    /// <param name="stillKept">Whether a picture's kept copy is still on disk (<see cref="StillKept"/>); one that went with
    /// its chat isn't written out. Null takes each one as there. Files aren't looked up: one on a network share is only
    /// read when the prompt is sent.</param>
    public static string RecallText(string text, IEnumerable<KeptAttachment>? attachments, Func<string, bool>? stillKept = null)
    {
        if (attachments is null) return text;
        var links = new List<AttachedPath>();
        foreach (var file in attachments)
        {
            if (file.Path is not { } path || !PromptPaths.IsAbsolute(path)) continue;
            if (file.IsImage && stillKept is not null && !stillKept(path)) continue;
            var own = new AttachedPath(file.IsImage, path);
            var named = Referenced(text);
            if (named.Contains(own)) continue;
            if (named.FirstOrDefault(n => SameKeptPicture(n, own)) is { } elsewhere)
            {
                text = Replacing(elsewhere, own, text);
                continue;
            }
            if (named.Any(n => Covers(n, file))) continue;
            links.Add(own);
        }
        return links.Count == 0 ? text : Compose(text, links);
    }

    /// <summary>Whether a picture kept with a chat is still there: what <see cref="RecallText"/> asks before writing its
    /// line. One on a network share (an AppData redirected to a server) is taken as there rather than looked up.</summary>
    public static bool StillKept(string path) => PromptPaths.IsNetwork(path) || System.IO.File.Exists(path);

    /// <summary>
    /// Whether <paramref name="file"/>, kept with a message, is what <paramref name="link"/> names: the same path; the same
    /// picture kept with another chat (each chat keeps its own copies, in a folder named after the picture's content); or —
    /// for a picture line whose path is outside the kept pictures (typed or pasted) — the copy sending it made (kept under
    /// the file's own name, or with ".png" when it was re-encoded). Two kept pictures that only share a name stay two.
    /// </summary>
    public static bool Covers(AttachedPath link, KeptAttachment file)
    {
        if (file.Path is not { } path) return false;
        if (string.Equals(path, link.Path, StringComparison.OrdinalIgnoreCase)) return true;
        if (!link.IsImage || !file.IsImage || !IsKeptPicture(path)) return false;
        if (IsKeptPicture(link.Path)) return SameKeptPicture(link, AttachedPath.Image(path));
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

    /// <summary>Whether two picture lines name copies of one picture kept at different places — with two chats: both kept
    /// pictures whose hash folders (taken from the content) match.</summary>
    private static bool SameKeptPicture(AttachedPath a, AttachedPath b) =>
        a.IsImage && b.IsImage && !a.Equals(b) && IsKeptPicture(a.Path) && IsKeptPicture(b.Path)
        && string.Equals(KeptHash(a.Path), KeptHash(b.Path), StringComparison.OrdinalIgnoreCase);

    /// <summary>The hash folder of a kept picture's path (…\images\&lt;hash&gt;\name).</summary>
    private static string KeptHash(string path)
    {
        var parts = path.Split('\\', '/');
        return parts[^2];
    }

    /// <summary><paramref name="text"/> with each line that names <paramref name="from"/> naming <paramref name="to"/>
    /// instead, in its place.</summary>
    private static string Replacing(AttachedPath from, AttachedPath to, string text)
    {
        var output = new StringBuilder(text.Length);
        var last = 0;
        foreach (var (start, end) in Lines(text))
        {
            if (!Equals(Parse(text[start..end]), from)) continue;
            output.Append(text, last, start - last).Append(to.Line);
            last = end;
        }
        return output.Append(text, last, text.Length - last).ToString();
    }

    /// <summary><paramref name="text"/> without the lines that name <paramref name="link"/> (a card's × in the composer). When
    /// what's left ends in blank lines only because the line went, they go too; a line that sat between two blank lines
    /// (or between the start and one) leaves one.</summary>
    public static string Removing(AttachedPath link, string text)
    {
        var all = Lines(text);
        var output = new StringBuilder(text.Length);
        var keptAny = false;
        var lastKeptBlank = false;
        var afterRemoved = false;
        var removed = false;
        var removedAtEnd = false;
        for (var index = 0; index < all.Count; index++)
        {
            var (start, end) = all[index];
            if (Equals(Parse(text[start..end]), link))
            {
                removed = true;
                afterRemoved = true;
                removedAtEnd = all.Skip(index + 1).All(l =>
                    string.IsNullOrWhiteSpace(text[l.Start..l.End]) || Equals(Parse(text[l.Start..l.End]), link));
                continue;
            }
            var blank = string.IsNullOrWhiteSpace(text[start..end]);
            if (afterRemoved && blank && (!keptAny || lastKeptBlank)) continue;
            afterRemoved = false;
            // The break before this line, as the text had it ("\n" or a pasted "\r\n").
            if (keptAny) output.Append(text, all[index - 1].End, start - all[index - 1].End);
            output.Append(text, start, end - start);
            keptAny = true;
            lastKeptBlank = blank;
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

    /// <summary>A look at what a line names, without reading it whole: its size, and why it can't go, if it can't. The
    /// composer's card says the same as the note sending it would.</summary>
    public sealed record Probed(long Bytes, AttachedProblem? Problem);

    /// <summary>Look at what <paramref name="link"/> names: there, at most <paramref name="maxBytes"/>, and — for a picture —
    /// a picture by its header. Touches the disk, so call it off the UI thread.</summary>
    public static Probed Probe(AttachedPath link, long maxBytes)
    {
        try
        {
            var info = new FileInfo(link.Path);
            if (!info.Exists) return new Probed(0, AttachedProblem.NotFound);
            if (info.Length > maxBytes) return new Probed(info.Length, AttachedProblem.TooLarge);
            if (link.IsImage && !LooksLikePicture(link.Path)) return new Probed(info.Length, AttachedProblem.Unreadable);
            return new Probed(info.Length, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new Probed(0, ProblemOf(ex));
        }
    }

    /// <summary>What sending a prompt's lines read off the disk, and the lines whose picture or file doesn't go.</summary>
    public sealed record Loaded(IReadOnlyList<(AttachedPath Link, byte[] Data)> Found, IReadOnlyList<SkippedLine> Skipped);

    /// <summary>Read the pictures and files <paramref name="links"/> name, to send them again: a picture only when its
    /// header says it is one (checked before reading the file whole), anything only up to <paramref name="maxBytes"/>.
    /// Whatever isn't there, isn't a picture, or is too large is <see cref="Loaded.Skipped"/>, with why (its line goes as
    /// text). Reads files, so call it off the UI thread.</summary>
    public static Loaded Load(IEnumerable<AttachedPath> links, long maxBytes)
    {
        var found = new List<(AttachedPath, byte[])>();
        var skipped = new List<SkippedLine>();
        foreach (var link in links.Distinct())
        {
            if (Probe(link, maxBytes).Problem is { } problem)
            {
                skipped.Add(new SkippedLine(link, problem));
                continue;
            }
            try
            {
                var data = System.IO.File.ReadAllBytes(link.Path);
                // It may have grown since it was looked at.
                if (data.LongLength > maxBytes) skipped.Add(new SkippedLine(link, AttachedProblem.TooLarge));
                else found.Add((link, data));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                skipped.Add(new SkippedLine(link, ProblemOf(ex)));
            }
        }
        return new Loaded(found, skipped);
    }

    private static AttachedProblem ProblemOf(Exception ex) =>
        ex is FileNotFoundException or DirectoryNotFoundException or ArgumentException or NotSupportedException
            ? AttachedProblem.NotFound
            : AttachedProblem.Unreadable;

    /// <summary>What goes with a prompt: <see cref="Attachments"/>, and the lines whose picture or file doesn't
    /// (<see cref="Skipped"/>, for the chat's note).</summary>
    public sealed record Outgoing(IReadOnlyList<MessageAttachment> Attachments, IReadOnlyList<SkippedLine> Skipped);

    /// <summary>
    /// The attachments that go with a prompt: <paramref name="chips"/> (the composer's), then what its lines named and
    /// <see cref="Load"/> read — each picture once, even when it is also a chip or named by two paths. A file keeps its path
    /// (<see cref="MessageAttachment.Source"/>), so the prompt recalled again names it again. A picture kept with a chat goes
    /// as it is, so it is kept under the same hash again (its line comes back once); any other picture goes as one dropped
    /// in does, as PNG (<paramref name="toPng"/>; null when it won't decode, and then its line is skipped as unreadable).
    /// </summary>
    public static Outgoing Attach(IReadOnlyList<MessageAttachment> chips, Loaded? loaded, Func<byte[], byte[]?> toPng)
    {
        var output = chips.ToList();
        var skipped = (loaded?.Skipped ?? []).ToList();
        foreach (var (link, data) in loaded?.Found ?? [])
        {
            MessageAttachment attachment;
            if (!link.IsImage)
            {
                attachment = new MessageAttachment(AttachmentKind.File, link.Name, data) { Source = link.Path };
            }
            else if (IsKeptPicture(link.Path))
            {
                attachment = new MessageAttachment(AttachmentKind.Image, link.Name, data);
            }
            else if (toPng(data) is { } png)
            {
                attachment = new MessageAttachment(AttachmentKind.Image, System.IO.Path.ChangeExtension(link.Name, ".png"), png);
            }
            else
            {
                skipped.Add(new SkippedLine(link, AttachedProblem.Unreadable));
                continue;
            }
            if (output.Any(a => a.Data.AsSpan().SequenceEqual(attachment.Data))) continue;
            output.Add(attachment);
        }
        return new Outgoing(output, skipped);
    }

    /// <summary>The chat's note when lines named what couldn't go along (<paramref name="maxBytes"/> is the size limit): one
    /// sentence for each reason, naming the paths.</summary>
    public static string SkippedNote(IReadOnlyList<SkippedLine> skipped, long maxBytes)
    {
        var sentences = new List<string>();
        foreach (var group in skipped.GroupBy(s => s.Problem).OrderBy(g => g.Key))
        {
            var links = group.Select(s => s.Link).Distinct().ToList();
            var one = links.Count == 1;
            var subject = links.All(l => l.IsImage) ? (one ? "Picture" : "Pictures")
                : links.Any(l => l.IsImage) ? "Pictures and files"
                : one ? "File" : "Files";
            var why = group.Key switch
            {
                AttachedProblem.NotFound => "not found",
                AttachedProblem.TooLarge => $"too large to attach (over {Limit(maxBytes)})",
                _ => "couldn't be read",
            };
            var names = string.Join(", ", links.Select(l => $"`{l.Path}`"));
            sentences.Add($"{subject} {why}, so {(one ? "its line" : "their lines")} went as plain text: {names}");
        }
        return string.Join("\n", sentences);
    }

    /// <summary>"25 MB" for the limit (a whole number of megabytes), else as <see cref="AttachmentFormat.Bytes"/> says it.</summary>
    public static string Limit(long maxBytes) =>
        maxBytes >= 1024 * 1024 && maxBytes % (1024 * 1024) == 0 ? $"{maxBytes / (1024 * 1024)} MB" : AttachmentFormat.Bytes(maxBytes);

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
