using System.Text.Json;

namespace Vision.Core;

// MARK: - Handing a chat to the archive, and taking it back
//
// The archive (ChatArchive) keeps a chat's file as it is, in a folder of its own. The log lets go of a chat's file for it
// (written first, with everything still in memory), and takes a file back in when a chat is restored — or when the move
// failed, so nothing is lost. The same steps as Vision for macOS (ConversationLog.releaseForArchive / adopt).

public sealed partial class ConversationLog
{
    /// <summary>The folder of output kept beside a chat's file (<c>&lt;id&gt;.blobs</c>), when there is one.</summary>
    public static string BlobsFolder(string chatFile) => Path.ChangeExtension(chatFile, ".blobs");

    /// <summary>The cached summary beside a chat's file (<c>&lt;id&gt;.meta</c>), when there is one.</summary>
    public static string MetaFile(string chatFile) => Path.ChangeExtension(chatFile, ".meta");

    /// <summary>Mark the chat archived (now, for <paramref name="reason"/>), write it, and move its file — with the output kept
    /// beside it — into <paramref name="directory"/>. The log forgets the chat once it has moved. False when there is no such chat
    /// or the file couldn't be moved: then it stays here, unchanged but for the archive stamp being taken off again.</summary>
    public bool ReleaseForArchive(string id, string directory, string reason)
    {
        if (!_rows.TryGetValue(id, out var row)) return false;
        var (archivedAt, archiveReason) = (row.ArchivedAt, row.ArchiveReason);
        row.ArchivedAt = DateTimeOffset.Now;
        row.ArchiveReason = reason;
        // The move takes the file with everything in memory in it.
        Persist(id);
        var source = FilePath(id);
        var target = Path.Combine(directory, Path.GetFileName(source));
        if (!MoveChat(source, target))
        {
            row.ArchivedAt = archivedAt;
            row.ArchiveReason = archiveReason;
            Persist(id);
            return false;
        }
        _rows.Remove(id);
        _items.Remove(id);
        return true;
    }

    /// <summary>Move a chat's file, and the folder of output beside it, somewhere else (the cached summary is dropped: it is made
    /// again). False when the file couldn't be moved — it then stays where it was. A file held a moment by a virus scanner gets
    /// a second try.</summary>
    public static bool MoveChat(string source, string target)
    {
        if (!File.Exists(source)) return false;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(source, target, overwrite: true);
                break;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 2) return false;
                Thread.Sleep(150);
            }
        }
        try
        {
            if (File.Exists(MetaFile(source))) File.Delete(MetaFile(source));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A stale summary is only a cache.
        }
        var blobs = BlobsFolder(source);
        if (Directory.Exists(blobs))
        {
            try
            {
                var targetBlobs = BlobsFolder(target);
                if (Directory.Exists(targetBlobs)) Directory.Delete(targetBlobs, recursive: true);
                Directory.Move(blobs, targetBlobs);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // The chat's own rows moved; output that stayed behind is still on disk beside the conversations.
            }
        }
        return true;
    }

    /// <summary>Take a chat's file (already in this log's folder) back in: a restored chat, or one whose move to the archive
    /// failed. Returns its session row, or null when the file can't be read.</summary>
    public LogSession? Adopt(string path)
    {
        if (ReadFile(path) is not { } file) return null;
        _rows[file.Session.Id] = file.Session;
        _items[file.Session.Id] = file.Rows.ToList();
        return file.Session;
    }

    /// <summary>A chat file as the log reads it (any folder): its session row and its rows. Null when it can't be read — a
    /// damaged file, or one another program wrote in a shape this build doesn't know.</summary>
    public static (LogSession Session, IReadOnlyList<LogItemRow> Rows)? ReadFile(string path)
    {
        try
        {
            var stored = JsonSerializer.Deserialize<SessionFile>(File.ReadAllText(path), Json);
            if (stored?.Session is not { } session) return null;
            var rows = (stored.Items ?? [])
                .Select(i => new LogItemRow(session.Id, i.Seq, i.Kind, i.Text, i.ToolName, i.ArgSummary, i.Output, i.IsError,
                    i.At ?? TranscriptStamp.Unknown)
                {
                    Attachments = i.Attachments is { Count: > 0 } badges ? badges : null,
                    Stats = i.Stats,
                    Edits = i.Edits is { Count: > 0 } edits ? edits : null,
                    Steered = i.Steered == true,
                })
                .ToList();
            // A file from before start times were kept: the chat began with its first row, when that has a time.
            session.StartedAt ??= TranscriptStamp.Known(rows.FirstOrDefault()?.At);
            return (session, rows);
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }
}
