namespace Vision.Core;

// MARK: - Handing a chat to the archive, and taking it back
//
// The archive (ChatArchive) keeps a chat's file as it is, in a folder of its own. The log hands a chat's file over on its writer
// (its last changes written first: ReleaseForArchive and MoveChat in ConversationLog.Files.cs), and takes a file back in when a
// chat is restored, or when the move failed so nothing is lost (Adopt, TakeBack). The same steps as Vision for macOS
// (ConversationLog.releaseForArchive / adopt).

public sealed partial class ConversationLog
{
    /// <summary>The folder of output kept beside a chat's file (<c>&lt;id&gt;.blobs</c>), when there is one.</summary>
    public static string BlobsFolder(string chatFile) => ChatBlobs.Directory(chatFile);

    /// <summary>Mark a chat archived: now, for <paramref name="reason"/> (with <see cref="_state"/> held). Written with the chat's
    /// last changes as it goes.</summary>
    private void StampArchived(string id, string? reason)
    {
        if (reason is null || !_rows.TryGetValue(id, out var row)) return;
        row.ArchivedAt = DateTimeOffset.Now;
        row.ArchiveReason = reason;
    }

    /// <summary>A chat whose move to the archive failed: its file is still in this log's folder. Take it back in, without the
    /// archive's stamp. Null when the file can't be read.</summary>
    public LogSession? TakeBack(string path)
    {
        if (Adopt(path) is not { } session) return null;
        lock (_state)
        {
            if (_rows.TryGetValue(session.Id, out var row) && (row.ArchivedAt is not null || row.ArchiveReason is not null))
            {
                row.ArchivedAt = null;
                row.ArchiveReason = null;
                Persist(session.Id);
            }
        }
        return session;
    }

    /// <summary>A chat file's session row as the log reads it (any folder; its start filled in from its first row when it has
    /// none). Null when it can't be read.</summary>
    public static LogSession? ReadHeader(string path) => Header(path);

    /// <summary>A chat file as the log reads it (any folder): its session row and its rows, with output kept in blobs and rows
    /// kept in sealed runs read back in. Null when it can't be read — a damaged file, or one another program wrote in a shape
    /// this build doesn't know.</summary>
    public static (LogSession Session, IReadOnlyList<LogItemRow> Rows)? ReadFile(string path)
    {
        if (Header(path) is not { } session) return null;
        if (ReadRows(path, session.Id) is not { } rows) return null;
        return (session, rows);
    }
}
