namespace Vision.Core;

// MARK: - New chats nobody used: the platform-neutral parts (Vision for macOS 0.26: AppTransport+NewChats.swift)
//
// New Chat makes a chat before anything is said in it. One the user leaves without doing anything in it goes again, and so do
// the ones an earlier run left behind, at the next launch (the app's AgentHost.NewChats.cs). These are the rules that need no app:
// whether a title is still the one New Chat gave, whether a chat's own folder holds something, and moving what a box names out
// of a chat's attachments before the chat goes.

public static class NewChats
{
    /// <summary>Whether a title is still the one New Chat gave ("New chat", an Agent thread's "Agent"): a name the user typed,
    /// even "New chat", is theirs, and so is one an automation or a task gave. (A chat stored before where its title came from was
    /// kept has no <paramref name="source"/>.)</summary>
    public static bool IsPlaceholderTitle(string title, TitleSource? source, bool isAgent)
    {
        if (source is not (null or TitleSource.Auto)) return false;
        var trimmed = title.Trim();
        return trimmed.Length == 0 || trimmed == "New chat" || (isAgent && trimmed == "Agent");
    }

    /// <summary>Files Explorer leaves in a folder by itself: they don't make it one the user put something in.</summary>
    private static readonly HashSet<string> ShellFiles = new(StringComparer.OrdinalIgnoreCase) { "desktop.ini", "Thumbs.db", ".DS_Store" };

    /// <summary>Whether a chat's own folder has anything in it: the user may have put a file there. A folder that can't be listed
    /// counts as having some.</summary>
    public static bool HoldsFiles(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return false;
            return Directory.EnumerateFileSystemEntries(folder).Any(entry => !ShellFiles.Contains(Path.GetFileName(entry)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return true;
        }
    }

    /// <summary>A box's text with every picture and file it names inside <paramref name="from"/> (a chat's attachments, which go
    /// with the chat) copied to the same place inside <paramref name="to"/> (the box it goes to) and named there. A file that isn't
    /// there, or can't be copied, keeps its line as it was.</summary>
    public static string MoveKeptFiles(string text, string from, string to)
    {
        if (text.Length == 0 || !PromptPaths.MayName(text)) return text;
        string root;
        try
        {
            root = Path.GetFullPath(from).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return text;
        }
        foreach (var link in PromptPaths.Referenced(text))
        {
            try
            {
                var full = Path.GetFullPath(link.Path);
                if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) continue;
                var target = Path.Combine(to, full[root.Length..]);
                if (!File.Exists(target))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(full, target);
                }
                text = text.Replace(link.Path, target, StringComparison.Ordinal);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // Its line stays as it was.
            }
        }
        return text;
    }
}
