namespace Vision.Core;

// MARK: - Pictures and files a prompt names by line (Vision for macOS 0.22/0.23, ComposerLinks.swift)
//
// A picture or a file a prompt carried is kept with its chat (AttachmentStore), and a prompt brought back into the box —
// Ctrl+Up, Up in an empty box, Edit and Resend, a draft opened after a relaunch, a message the agent stopped before reading
// — writes each one out as a line with its kept path: "Attached image: C:\…\attachments\<chat>\images\<hash>\shot.png" for a
// picture, "@C:\…\files\<hash>\report.pdf" for a file (the Windows way of naming a file by its path). The composer shows
// those lines as cards while they are in the text, and sending the prompt makes each picture that is still on disk a picture
// of the message again, so the model sees it as well as its path. A file line only names the file, except a kept document the
// agent couldn't read by its path (a PDF, an Office file): that one is attached again (NamedAttachments). The Mac's "Attached
// file:" and "Attached folder:" lines (a chat made on the Mac) read as links too.

public static partial class PromptPaths
{
    /// <summary>How a picture named by its path is written in a prompt, before its absolute path.</summary>
    public const string ImagePrefix = "Attached image: ";

    /// <summary>How Vision for macOS writes a file linked by its path (read for chats made there; Windows writes "@path").</summary>
    public const string MacFilePrefix = "Attached file: ";

    /// <summary>How Vision for macOS writes a folder that joins the chat (read for chats made there).</summary>
    public const string MacFolderPrefix = "Attached folder: ";

    /// <summary>The link a line names, or null when it isn't one: "Attached image: C:\…", or the Mac's "Attached file: /…" and
    /// "Attached folder: /…". The prefix is matched as written (case and all); the path must be absolute, spaces around it
    /// don't count and spaces inside it do.</summary>
    public static LinkedPath? ParseLine(string line)
    {
        var trimmed = line.Trim();
        foreach (var (prefix, make) in LinePrefixes)
        {
            if (!trimmed.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var path = trimmed[prefix.Length..].Trim();
            return IsAbsolute(path) ? make(path) : null;
        }
        return null;
    }

    private static readonly (string Prefix, Func<string, LinkedPath> Make)[] LinePrefixes =
    [
        (ImagePrefix, LinkedPath.Image),
        (MacFilePrefix, path => new LinkedPath(path)),
        (MacFolderPrefix, path => new LinkedPath(AsFolder(path))),
    ];

    /// <summary>The line a prompt carries for a link: "Attached image: C:\…" for a picture, "@path" for a file or folder.</summary>
    public static string Line(LinkedPath link) => link.IsImage ? ImagePrefix + link.Path : Mention(link.Path);

    /// <summary>The links a whole line names (a picture line, a Mac link line, or nothing but "@path" mentions); null when it
    /// holds anything else.</summary>
    private static List<LinkedPath>? LinksOn(string line) =>
        ParseLine(line) is { } link ? [link] : Mentions(line.Trim());

    /// <summary>Whether a text may name a picture or a file at all: a quick look before reading it line by line.</summary>
    public static bool MayName(string text) =>
        text.Contains("Attached ", StringComparison.Ordinal) || text.Contains('@');

    /// <summary>The pictures and files a text names by whole lines, anywhere in it, each once and in order — what the composer
    /// shows as cards while a recalled prompt is in the box. Folders aren't included (a folder is linked from a chip).</summary>
    public static IReadOnlyList<LinkedPath> Referenced(string text)
    {
        if (!MayName(text)) return [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var output = new List<LinkedPath>();
        foreach (var line in text.Split('\n'))
        {
            foreach (var link in LinksOn(line) ?? [])
            {
                if (link.IsFolder) continue;
                if (seen.Add((link.IsImage ? "image|" : "file|") + link.Path)) output.Add(link);
            }
        }
        return output;
    }

    /// <summary><paramref name="text"/> without the lines that name <paramref name="link"/> (a card's × in the composer), its own
    /// line breaks kept. A line of several "@path" mentions loses only that one. When what is left ends in blank lines only
    /// because the line went, they go too. A link the text doesn't name leaves it as it is.</summary>
    public static string Removing(LinkedPath link, string text)
    {
        var lines = LineSpans(text);
        // Each line as it stays: null when it goes.
        var kept = new string?[lines.Count];
        var removed = false;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = text.Substring(lines[i].Start, lines[i].Length);
            kept[i] = line;
            if (ParseLine(line) is { } named)
            {
                if (!Same(named, link)) continue;
                kept[i] = null;
                removed = true;
                continue;
            }
            if (link.IsImage || Mentions(line.Trim()) is not { } mentions || !mentions.Any(m => Same(m, link))) continue;
            removed = true;
            var rest = mentions.Where(m => !Same(m, link)).Select(m => Mention(m.Path)).ToList();
            kept[i] = rest.Count == 0 ? null : line[..(line.Length - line.TrimStart().Length)] + string.Join(" ", rest);
        }
        if (!removed) return text;
        var output = new System.Text.StringBuilder(text.Length);
        var keptAny = false;
        var removedAtEnd = false;
        for (var i = 0; i < lines.Count; i++)
        {
            if (kept[i] is not { } line)
            {
                removedAtEnd = Enumerable.Range(i + 1, lines.Count - i - 1).All(j => kept[j] is null || kept[j]!.Trim().Length == 0);
                continue;
            }
            // The break before this line, as the text had it ("\n", or a pasted "\r\n").
            if (keptAny)
            {
                var breakStart = lines[i - 1].Start + lines[i - 1].Length;
                output.Append(text, breakStart, lines[i].Start - breakStart);
            }
            output.Append(line);
            keptAny = true;
        }
        var result = output.ToString();
        return removedAtEnd ? result.TrimEnd() : result;
    }

    /// <summary>Whether two links name the same thing (a picture line and a path link to one file are different links).</summary>
    private static bool Same(LinkedPath a, LinkedPath b) =>
        a.IsImage == b.IsImage && string.Equals(a.Bare, b.Bare, StringComparison.OrdinalIgnoreCase);

    /// <summary>Where each line of a text starts and how long it is, without its break ("\r\n" counts as one break, as does a
    /// lone "\r" or "\n").</summary>
    private static List<(int Start, int Length)> LineSpans(string text)
    {
        var spans = new List<(int, int)>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is not ('\n' or '\r')) continue;
            spans.Add((start, i - start));
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
            start = i + 1;
        }
        spans.Add((start, text.Length - start));
        return spans;
    }

    /// <summary>A draft saved with its chips written out (<see cref="DraftForDisk"/>), taken back into a box that still holds
    /// those chips: the lines the chips stand for come off, so nothing shows twice. A box without them (the app was quit) keeps
    /// every line, and the paths stay in the text, where they can be read and edited.</summary>
    public static string Restore(string saved, IReadOnlyCollection<LinkedPath> chips)
    {
        if (chips.Count == 0) return saved;
        var parts = Split(saved);
        if (parts.Linked.Count == 0) return saved;
        var held = chips.Select(Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ComposeLinks(parts.Typed, parts.Linked.Where(l => !held.Contains(Key(l))));
    }

    /// <summary>An unsent draft as it is kept on disk: with no chips, exactly as typed (composing trims the end, which would eat
    /// a line break still being typed); with chips — linked files and folders, and the pictures and files waiting in the box
    /// that are kept with the chat — their lines written out, so a chat opened after a relaunch brings the full paths back.</summary>
    public static string DraftForDisk(string text, IReadOnlyCollection<LinkedPath> links) =>
        links.Count == 0 ? text : ComposeLinks(text, links);

    /// <summary>A picture or a file a prompt carried, as kept with its chat: its badge, and the absolute path of the copy
    /// (null when it couldn't be kept).</summary>
    public readonly record struct KeptAttachment(AttachmentBadge Badge, string? Path);

    /// <summary>A prompt as it comes back into the box (Ctrl+Up, Up in an empty box, Edit and Resend): its words, then a line
    /// for every picture and file it carried that is kept on disk ("Attached image: C:\…", "@C:\…"). A line the text already
    /// has isn't written twice, so a prompt that was sent with its lines comes back the same (a line naming another chat's copy
    /// of the same picture or file included); a picture named by a line outside the store travelled as a kept copy, and that
    /// copy isn't written out again either.</summary>
    public static string RecallText(string text, IEnumerable<KeptAttachment> kept)
    {
        var named = new List<LinkedPath>();
        foreach (var line in text.Split('\n')) named.AddRange(LinksOn(line) ?? []);
        var links = new List<LinkedPath>();
        foreach (var item in kept)
        {
            if (item.Path is not { } path || !IsAbsolute(path) || named.Any(n => Covers(n, item.Badge, path))) continue;
            links.Add(item.Badge.Image ? LinkedPath.Image(path) : new LinkedPath(path));
        }
        return links.Count == 0 ? text : ComposeLinks(text, links);
    }

    /// <summary>Whether <paramref name="badge"/>'s kept copy (at <paramref name="keptPath"/>) is what <paramref name="link"/>
    /// names: the same path; or, for a line naming a kept copy (in this chat's store or another's), a copy of the same picture
    /// or file (the same content hash); or, for a picture line naming a file outside any store, the copy sending it made —
    /// kept under the file's own name, or that name with ".png" when it was re-encoded. A line that names a kept copy matches by
    /// its hash only, so two pictures that only share a name stay two.</summary>
    public static bool Covers(LinkedPath link, AttachmentBadge badge, string? keptPath)
    {
        if (keptPath is null) return false;
        if (string.Equals(link.Path, keptPath, StringComparison.OrdinalIgnoreCase)) return true;
        if (link.IsImage != badge.Image) return false;
        // A file outside the store stays its own thing: linking it by its path sent no copy.
        if (!link.IsImage) return KeptFileHash(link.Path) is { } fileHash && string.Equals(fileHash, KeptFileHash(keptPath), StringComparison.OrdinalIgnoreCase);
        if (KeptPictureHash(link.Path) is { } lineHash) return string.Equals(lineHash, KeptPictureHash(keptPath), StringComparison.OrdinalIgnoreCase);
        // A picture outside the store: the copy sending it made, when the badge's file is the store's.
        if (KeptPictureHash(keptPath) is null) return false;
        var own = FileNameOf(link.Path);
        return string.Equals(badge.Name, own, StringComparison.OrdinalIgnoreCase)
               || string.Equals(badge.Name, System.IO.Path.ChangeExtension(own, ".png"), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The content hash of a picture kept by a chat's store (…\images\&lt;16 hex&gt;\name), or null for any other path.</summary>
    public static string? KeptPictureHash(string path) => KeptHash(path, AttachmentStore.ImagesFolder);

    /// <summary>The content hash of a file kept by a chat's store (…\files\&lt;16 hex&gt;\name), or null for any other path.</summary>
    public static string? KeptFileHash(string path) => KeptHash(path, AttachmentStore.FilesFolder);

    private static string? KeptHash(string path, string folder)
    {
        var parts = path.Split('\\', '/');
        if (parts.Length < 3) return null;
        var hash = parts[^2];
        return hash.Length == 16 && hash.All(char.IsAsciiHexDigit)
               && string.Equals(parts[^3], folder, StringComparison.OrdinalIgnoreCase)
            ? hash
            : null;
    }

    /// <summary>The last part of a path, whichever separators it uses.</summary>
    private static string FileNameOf(string path) => path[(path.LastIndexOfAny(['\\', '/']) + 1)..];
}
