namespace Vision.Core;

// MARK: - Chats that went
//
// A chat that was deleted keeps nothing in memory afterwards: a turn that finishes after the delete, or a row recorded for it
// late, doesn't bring it back (the same as Vision for macOS's ConversationLog, which keeps nothing for a chat with no row). The
// chat files that couldn't be read at launch are named in UnreadableFiles (ConversationLog.Files.cs).

public sealed partial class ConversationLog
{
    /// <summary>Chats deleted this session (until one is stored again under the same id: an undo, a restore). Guarded by
    /// <see cref="_state"/>.</summary>
    private readonly HashSet<string> _deleted = new(StringComparer.Ordinal);

    /// <summary>Whether <paramref name="id"/> was deleted this session (and not stored again since).</summary>
    public bool WasDeleted(string id)
    {
        lock (_state) return _deleted.Contains(id);
    }
}
