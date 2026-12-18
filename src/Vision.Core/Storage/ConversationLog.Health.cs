namespace Vision.Core;

// MARK: - Chats that couldn't be read, and chats that went
//
// A chat file the log can't read at launch is skipped (never touched), and now also named, so the app can say which chats
// aren't in the sidebar and where their files are. A chat that was deleted keeps nothing in memory afterwards: a turn that
// finishes after the delete, or a row recorded for it late, doesn't bring it back (the same as Vision for macOS's
// ConversationLog, which keeps nothing for a chat with no row).

public sealed partial class ConversationLog
{
    private readonly List<string> _unreadable = [];
    /// <summary>Chats deleted this session (until one is stored again under the same id: an undo, a restore).</summary>
    private readonly HashSet<string> _deleted = new(StringComparer.Ordinal);

    /// <summary>The chat files (full paths) that couldn't be read when the log was opened. They are left as they are.</summary>
    public IReadOnlyList<string> UnreadableFiles => _unreadable;

    /// <summary>Whether <paramref name="id"/> was deleted this session (and not stored again since).</summary>
    public bool WasDeleted(string id) => _deleted.Contains(id);
}
