using System.Security.Cryptography;
using System.Text;

namespace Vision.Core;

// MARK: - What waits unsent in the prompt box (Vision for macOS 0.26: PromptBox.swift)
//
// Each chat keeps what was typed in its box and not sent. A new chat nobody has used doesn't: it goes when the user leaves it,
// so its text belongs to where they were typing instead — the mode and the project — and is there again in the next new chat
// there (NewChatBox). The first thing done in the chat makes the text the chat's. The words are on disk a moment after typing
// stops (DraftStore), with pictures, files and folders as lines that name them by path; while the app runs the cards themselves
// are kept in memory, so they come back as cards (PromptBoxStore).

/// <summary>What waits unsent in a prompt box: the words, and the pictures, files and folders above them.</summary>
public sealed record PromptBox
{
    public static PromptBox Empty { get; } = new();

    public string Text { get; init; } = "";

    /// <summary>Pictures and files attached to the next message (their bytes).</summary>
    public IReadOnlyList<MessageAttachment> Attachments { get; init; } = [];

    /// <summary>Files and folders linked to the next message by their path (a folder ends with a separator).</summary>
    public IReadOnlyList<LinkedPath> Links { get; init; } = [];

    public bool HasCards => Attachments.Count > 0 || Links.Count > 0;

    public bool IsEmpty => Text.Length == 0 && !HasCards;

    /// <summary>Several boxes in one: their words in the order given with a blank line between, the same words once, and every
    /// card once. A single text stays exactly as it was typed.</summary>
    public static PromptBox Joined(IEnumerable<PromptBox> boxes)
    {
        var words = new List<string>();
        var text = "";
        var attachments = new List<MessageAttachment>();
        var links = new List<LinkedPath>();
        foreach (var box in boxes)
        {
            var trimmed = box.Text.Trim();
            if (trimmed.Length > 0 && !words.Contains(trimmed, StringComparer.Ordinal))
            {
                words.Add(trimmed);
                text = words.Count == 1 ? box.Text : string.Join("\n\n", words);
            }
            foreach (var item in box.Attachments)
            {
                if (!attachments.Any(a => SameAttachment(a, item))) attachments.Add(item);
            }
            foreach (var link in box.Links)
            {
                if (!links.Any(l => SameLink(l, link))) links.Add(link);
            }
        }
        return new PromptBox { Text = text, Attachments = attachments, Links = links };
    }

    /// <summary>The same picture or file: the same kind, name and bytes.</summary>
    public static bool SameAttachment(MessageAttachment a, MessageAttachment b) =>
        ReferenceEquals(a, b) || (a.Kind == b.Kind && a.Name == b.Name && a.Data.AsSpan().SequenceEqual(b.Data));

    /// <summary>The same link: a picture line or a path link, to the same path in any case (a folder with or without its closing
    /// separator).</summary>
    public static bool SameLink(LinkedPath a, LinkedPath b) =>
        a.IsImage == b.IsImage && string.Equals(a.Bare, b.Bare, StringComparison.OrdinalIgnoreCase);
}

/// <summary>The box the new chats of one mode and project share: what was typed in one that went is there in the next, and never
/// in another project's or another mode's.</summary>
public static class NewChatBox
{
    /// <summary>What every such key starts with. A chat's own box is kept under its id (a GUID), which never does. (No dots: the
    /// key is a file name in the drafts folder, where "&lt;name&gt;.&lt;kind&gt;.txt" files are something else.)</summary>
    public const string Prefix = "newchats-";

    /// <summary>The key the box is kept under, beside the chats' own. The project is its folder's path, hashed (the key names a
    /// file); two folders with the same name in different places stay apart. Agent threads work in the agent's own folder: there
    /// is one box for them.</summary>
    public static string Key(bool isAgent, bool inCode, string? project)
    {
        if (isAgent) return Prefix + "agent";
        var mode = inCode ? "code" : "chat";
        return Folder(Home(project)) is { } path ? $"{Prefix}{mode}-{Hash(path)}" : $"{Prefix}{mode}-none";
    }

    /// <summary>Whether <paramref name="key"/> is a box new chats share (not a chat's own).</summary>
    public static bool IsKey(string key) => key.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>Where older text waits that turned up while the box itself was on screen (the clean-up at launch): what is on
    /// screen would write over it. The next new chat there brings the two together.</summary>
    public static string Beside(string key) => key + "-more";

    /// <summary>A project's folder as one path, however it was opened (with a separator at the end, through a link to it); null
    /// without a project. A folder on a network share is taken as it is: looking it up could hold the caller for the share's
    /// whole timeout.</summary>
    public static string? Folder(string? project)
    {
        if (string.IsNullOrWhiteSpace(project)) return null;
        string full;
        try
        {
            full = Path.GetFullPath(project);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return project;
        }
        if (!PromptPaths.IsNetwork(full))
        {
            try
            {
                var info = new DirectoryInfo(full);
                if (info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is { } target) full = target.FullName;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Taken as it was opened.
            }
        }
        var trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        // A drive or the root keeps its own separator ("C:\", "/").
        return trimmed.Length == 0 || (trimmed.Length == 2 && trimmed[1] == ':') ? full : trimmed;
    }

    /// <summary>The project a new chat in <paramref name="folder"/> is about: for a worktree the app made, its repository. The
    /// worktree is removed when its chat is finished, and text kept under it would be out of reach then.</summary>
    private static string? Home(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || PromptPaths.IsNetwork(folder)) return folder;
        try
        {
            return GitWorktrees.RepositoryOfWorktree(folder) is { } repo && Directory.Exists(repo) ? repo : folder;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return folder;
        }
    }

    /// <summary>A path as 16 hex characters, in any case (Windows paths are).</summary>
    private static string Hash(string path) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToLowerInvariant())))[..16];
}
