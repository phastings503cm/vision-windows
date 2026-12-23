using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vision.Core;

// MARK: - Reading the log: chats listed from small sidecars at launch, timelines read on demand
//
// At launch no timeline is read. Each chat is listed from `<id>.meta` — its session row and the size and date of the chat file
// it was written with — when that still matches the file; a chat without a current sidecar has only its file's header read
// (the session, and each row's required fields, so a file the full read would reject is reported here too), several at once,
// and gets a sidecar. A chat's rows are read when it is opened (`LoadItems`), or read without being kept (`ReadRows`, for
// searches and exports, and for a long chat read off the UI thread). A file that is there but can't be read is listed in
// `UnreadableFiles` and left alone; one that stops reading later is moved aside before anything is written over it.

public sealed partial class ConversationLog
{
    /// <summary>Chat files found at launch that couldn't be read (damaged, or from a build this one doesn't understand). Left
    /// where they are — nothing here writes over a chat it never loaded — and reported: a chat that silently isn't in the
    /// sidebar any more looks exactly like one that was deleted.</summary>
    public IReadOnlyList<string> UnreadableFiles { get; private set; } = [];

    /// <summary>A chat whose file isn't named after it (renamed by hand, copied in): where it is.</summary>
    private readonly Dictionary<string, string> _paths = new(StringComparer.Ordinal);

    private void Open()
    {
        try
        {
            Directory.CreateDirectory(_dir);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // No store: the app still runs, it just can't remember.
            return;
        }
        // Another log open on the same folder (a read-back, a test, a backup's own reader) writes what it is still gathering
        // first, so this one lists what the app has.
        FlushOthersOver(_dir);
        var scan = Scan(_dir);
        foreach (var (path, session) in scan.Sessions)
        {
            _rows[session.Id] = session;
            if (!string.Equals(Path.GetFileNameWithoutExtension(path), session.Id, StringComparison.Ordinal)) _paths[session.Id] = path;
            else _paths.Remove(session.Id);
        }
        UnreadableFiles = scan.Unreadable;
        // A chat listed from its file gets a sidecar, on the writer.
        foreach (var (path, session) in scan.WithoutMeta)
        {
            var copy = session with { };
            _io.Post(() => _slots.CountBytes(WriteMeta(copy, path)));
        }
        Register(this);
    }

    /// <summary>Where the chat's file is (or will be), without looking at the disk.</summary>
    public string StoredPath(string id)
    {
        lock (_state) return FilePath(id);
    }

    /// <summary>Roughly how much there is to read to load the chat: its file and the output kept beside it (0 when there is none).</summary>
    public long StoredSize(string id)
    {
        var path = StoredPath(id);
        long size = 0;
        try
        {
            var file = new FileInfo(path);
            if (file.Exists) size = file.Length;
            var blobs = new DirectoryInfo(ChatBlobs.Directory(path));
            if (blobs.Exists) size += blobs.EnumerateFiles().Sum(f => f.Length);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // What could be measured.
        }
        return size;
    }

    /// <summary>A chat's rows without keeping them: the loaded timeline when there is one (a copy), the rows on their way to
    /// the disk, else read from its file. Null when its file can't be read. For searches, exports and other reads of many chats
    /// that mustn't fill memory with timelines; safe from any thread.</summary>
    public IReadOnlyList<LogItemRow>? ReadRows(string id)
    {
        string path;
        lock (_state)
        {
            if (_items.TryGetValue(id, out var loaded)) return loaded.ToArray();
            if (_unwritten.TryGetValue(id, out var pending)) return pending.Items;
            path = FilePath(id);
        }
        return File.Exists(path) ? ReadRows(path, id) : [];
    }

    /// <summary>A chat's rows, read and decoded from its file (any thread; a long chat is read this way off the UI thread).
    /// Output kept in blobs and rows kept in sealed runs are read back into the rows. Null when the file can't be read — or
    /// when a sealed run is missing: a chat with a gap isn't shown as if it were whole.</summary>
    public static List<LogItemRow>? ReadRows(string path, string sessionId)
    {
        if (ReadChatFile(path) is not { } bytes) return null;
        SessionFile? file;
        try
        {
            file = JsonSerializer.Deserialize<SessionFile>(bytes, Json);
        }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
            return null;
        }
        if (file is null) return null;
        var blobs = ChatBlobs.Directory(path);
        var earlier = file.Sealed is { Count: > 0 } refs ? ChatBlobs.ReadSealed<StoredItem>(refs, blobs, Json) : [];
        if (earlier is null) return null;
        return earlier.Concat(file.Items ?? []).Select(i => ToRow(i, sessionId, blobs)).ToList();
    }

    /// <summary>Take a timeline read off the UI thread as the chat's loaded one — unless the chat got one of its own meanwhile
    /// (a row recorded while the file was being read), which wins. Returns the timeline now held.</summary>
    public IReadOnlyList<LogItemRow> AdoptRead(string id, IReadOnlyList<LogItemRow> read)
    {
        lock (_state)
        {
            if (_items.TryGetValue(id, out var loaded)) return loaded;
            var list = _unwritten.TryGetValue(id, out var pending) ? pending.Items.ToList() : read.ToList();
            if (_rows.ContainsKey(id)) _items[id] = list;
            return list;
        }
    }

    /// <summary>Take a chat file that was put in the folder from outside (a restore, a chat back from the archive) in: listed
    /// from its header. Null when it can't be read.</summary>
    public LogSession? Adopt(string path)
    {
        if (Header(path) is not { } session) return null;
        lock (_state)
        {
            _rows[session.Id] = session;
            _deleted.Remove(session.Id);
            _items.Remove(session.Id);
            _unread.Remove(session.Id);
            if (!string.Equals(Path.GetFileNameWithoutExtension(path), session.Id, StringComparison.Ordinal)) _paths[session.Id] = path;
            else _paths.Remove(session.Id);
        }
        var copy = session with { };
        _io.Post(() => _slots.CountBytes(WriteMeta(copy, path)));
        return session;
    }

    /// <summary>Hand a chat over to an archive folder: its last changes are written and its file, the output kept beside it and
    /// its sidecar are moved into <paramref name="directory"/> on the writer, after that write. The chat is forgotten here at
    /// once. The task says whether the file got there (false: it stayed where it was — <see cref="Adopt"/> or
    /// <see cref="TakeBack"/> takes it back). A <paramref name="reason"/> marks the chat archived (now, for that reason) in the
    /// file that moves. The file is named after the chat in the archive. Null when there is no such chat.</summary>
    public Task<bool>? ReleaseForArchive(string id, string directory, string? reason = null)
    {
        var moved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_state)
        {
            if (!_rows.ContainsKey(id)) return null;
            _due.Remove(id);
            StampArchived(id, reason);
            // Queued before the move, and on the same writer, so the move takes the file with these changes in it.
            Write(id);
            var source = FilePath(id);
            Forget(id);
            var target = Path.Combine(directory, id + ".json");
            _io.Post(() =>
            {
                var done = false;
                try
                {
                    done = MoveChat(source, target);
                }
                finally
                {
                    // Whatever happened, whoever waits on the move hears how it went.
                    _slots.ForgetBlobs(id);
                    moved.TrySetResult(done);
                }
            });
        }
        return moved.Task;
    }

    /// <summary>Move a chat's file, and the folder of output beside it, somewhere else (its sidecar is let go of: the file it
    /// described has moved). False when the file couldn't be moved (it then stays where it was).</summary>
    public static bool MoveChat(string source, string target)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(target))!);
            File.Move(source, target, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        ChatBlobs.TryDelete(MetaPath(source));
        var blobs = ChatBlobs.Directory(source);
        if (Directory.Exists(blobs))
        {
            var targetBlobs = ChatBlobs.Directory(target);
            try
            {
                if (Directory.Exists(targetBlobs)) Directory.Delete(targetBlobs, recursive: true);
                Directory.Move(blobs, targetBlobs);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // The output stays beside where the chat was; the chat reads with notes in its place.
            }
        }
        return true;
    }

    /// <summary>Read a chat's rows from its file (with <see cref="_state"/> held). A write of its rows still on its way: those
    /// rows are what the file is about to hold. A file that is there but can't be read is moved aside before this chat is next
    /// written, never written over.</summary>
    private List<LogItemRow>? ReadItems(string id)
    {
        if (_unwritten.TryGetValue(id, out var pending)) return pending.Items.ToList();
        var path = FilePath(id);
        if (ReadRows(path, id) is { } read) return read;
        // (Only for a chat still here: nothing is written for one that is gone.)
        if (_rows.ContainsKey(id) && File.Exists(path)) _setAsideNext.Add(id);
        // What it holds stays unknown once the file has been set aside too (ConversationLog.NewChats.cs).
        if (_setAsideNext.Contains(id)) _unread.Add(id);
        return null;
    }

    /// <summary>Drop everything held for a chat (with <see cref="_state"/> held).</summary>
    private void Forget(string id)
    {
        _rows.Remove(id);
        _items.Remove(id);
        _unwritten.Remove(id);
        _due.Remove(id);
        _running.Remove(id);
        _lastWrittenBytes.Remove(id);
        _sweepNext.Remove(id);
        _setAsideNext.Remove(id);
        _unread.Remove(id);
        _paths.Remove(id);
    }

    private static LogItemRow ToRow(StoredItem i, string sessionId, string blobs)
    {
        var output = i.Output;
        // A blob that can't be read leaves a short note in its place, naming the blob so later writes keep pointing at it.
        if (output is null && i.OutputBlob is { } blob) output = ChatBlobs.Read(blob, blobs) ?? ChatBlobs.Unavailable(blob);
        return new LogItemRow(sessionId, i.Seq, i.Kind, i.Text, i.ToolName, i.ArgSummary, output, i.IsError, i.At ?? TranscriptStamp.Unknown)
        {
            Attachments = i.Attachments is { Count: > 0 } badges ? badges : null,
            Stats = i.Stats,
            Edits = i.Edits is { Count: > 0 } edits ? edits : null,
            Steered = i.Steered == true,
        };
    }

    private static StoredItem ToStored(LogItemRow i) => new()
    {
        Seq = i.Seq,
        Kind = i.Kind,
        Text = i.Text,
        ToolName = i.ToolName,
        ArgSummary = i.ArgSummary,
        Output = i.Output,
        IsError = i.IsError,
        // A row without a time stays without one (never the placeholder date).
        At = TranscriptStamp.Known(i.At),
        Attachments = i.Attachments is { Count: > 0 } badges ? badges.ToList() : null,
        Stats = i.Stats,
        Edits = i.Edits is { Count: > 0 } edits ? edits.ToList() : null,
        Steered = i.Steered ? true : null,
    };

    /// <summary>A chat file's bytes; null when it isn't there or can't be read. A file that is there but can't be opened is
    /// tried again after a moment: a virus scanner or indexer holding it for an instant shouldn't make a chat look unreadable
    /// (which would set it aside).</summary>
    private static byte[]? ReadChatFile(string path)
    {
        var bytes = ChatBlobs.ReadShared(path);
        if (bytes is null && File.Exists(path))
        {
            Thread.Sleep(50);
            bytes = ChatBlobs.ReadShared(path);
        }
        return bytes;
    }

    // MARK: Listing at launch

    private sealed record ScanResult(List<(string Path, LogSession Session)> Sessions, List<string> Unreadable,
                                     List<(string Path, LogSession Session)> WithoutMeta);

    /// <summary>Every chat in <paramref name="dir"/>: from its sidecar when it has a current one, else from its file (read side
    /// by side on several threads — after an update, every chat is read this way once).</summary>
    private static ScanResult Scan(string dir)
    {
        var sessions = new List<(string, LogSession)>();
        var slow = new List<string>();
        List<string> files;
        try
        {
            files = Directory.EnumerateFiles(dir, "*.json")
                .Where(f => string.Equals(Path.GetExtension(f), ".json", StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            files = [];
        }
        foreach (var file in files)
        {
            if (ReadMeta(file) is { } session) sessions.Add((file, session));
            else slow.Add(file);
        }
        var headers = new LogSession?[slow.Count];
        Parallel.For(0, slow.Count, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, i => headers[i] = Header(slow[i]));
        var unreadable = new List<string>();
        var withoutMeta = new List<(string, LogSession)>();
        for (var i = 0; i < slow.Count; i++)
        {
            if (headers[i] is { } session)
            {
                sessions.Add((slow[i], session));
                withoutMeta.Add((slow[i], session));
            }
            else
            {
                unreadable.Add(slow[i]);
            }
        }
        return new ScanResult(sessions, unreadable, withoutMeta);
    }

    /// <summary>The session row from the chat file itself (its start filled in from the first row when it has none). Null when
    /// the file can't be read.</summary>
    private static LogSession? Header(string path)
    {
        if (ReadChatFile(path) is not { } bytes) return null;
        try
        {
            if (JsonSerializer.Deserialize<HeaderFile>(bytes, Json) is not { Session: { } session } header) return null;
            // A file from before start times were kept: the chat began with its first row, when that has a time.
            if (session.StartedAt is null)
            {
                var first = header.Items?.FirstOrDefault()?.At;
                if (header.Sealed is { Count: > 0 } refs)
                    first = ChatBlobs.ReadSealed<HeaderItem>(refs.Take(1).ToList(), ChatBlobs.Directory(path), Json)?.FirstOrDefault()?.At;
                session.StartedAt = TranscriptStamp.Known(first);
            }
            return session;
        }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Just what listing a chat needs from its file: the session row, and each row's required fields (still checked,
    /// so a file the full read would reject is reported as unreadable here too, rather than listed and then found empty).</summary>
    private sealed class HeaderFile
    {
        public LogSession? Session { get; set; }
        public List<string>? Sealed { get; set; }
        public List<HeaderItem>? Items { get; set; }
    }

    private sealed class HeaderItem
    {
        public int Seq { get; set; }
        public string Kind { get; set; } = "";
        public bool IsError { get; set; }
        [JsonConverter(typeof(LenientDateConverter))]
        public DateTimeOffset? At { get; set; }
    }

    /// <summary>The small file beside a chat's file that holds its session row, and the size and date of the chat file it was
    /// written with: at launch a chat is listed from it unless the chat file changed since (written by an older build, a crash
    /// between the two writes, the data-folder move rewriting its paths).</summary>
    private sealed class Meta
    {
        public LogSession? Session { get; set; }
        public long FileSize { get; set; }
        public DateTimeOffset FileModified { get; set; }
    }

    private static string MetaPath(string chatFile) => Path.ChangeExtension(chatFile, ".meta");

    /// <summary>Write a chat's sidecar for the file as it is now. Returns its size (0 when it couldn't be written: the next
    /// launch reads the chat file instead).</summary>
    private static int WriteMeta(LogSession session, string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) return 0;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Meta
            {
                Session = session,
                FileSize = file.Length,
                FileModified = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero),
            }, Json);
            WriteAtomically(MetaPath(path), bytes);
            return bytes.Length;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return 0;
        }
    }

    /// <summary>The session row from a chat's sidecar, when the sidecar matches the file.</summary>
    private static LogSession? ReadMeta(string path)
    {
        if (ChatBlobs.ReadShared(MetaPath(path)) is not { } bytes) return null;
        try
        {
            if (JsonSerializer.Deserialize<Meta>(bytes, Json) is not { Session: { } session } meta) return null;
            var file = new FileInfo(path);
            if (!file.Exists || file.Length != meta.FileSize) return null;
            if (Math.Abs((file.LastWriteTimeUtc - meta.FileModified.UtcDateTime).TotalMilliseconds) >= 1) return null;
            return session;
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // MARK: Logs open on the same folder

    private static readonly Lock OpenLogsLock = new();
    private static readonly List<WeakReference<ConversationLog>> OpenLogs = [];

    private static void Register(ConversationLog log)
    {
        lock (OpenLogsLock)
        {
            OpenLogs.RemoveAll(w => !w.TryGetTarget(out _));
            OpenLogs.Add(new WeakReference<ConversationLog>(log));
        }
    }

    private static void FlushOthersOver(string dir)
    {
        var key = FolderKey(dir);
        List<ConversationLog> same = [];
        lock (OpenLogsLock)
        {
            foreach (var reference in OpenLogs)
                if (reference.TryGetTarget(out var log) && FolderKey(log._dir) == key) same.Add(log);
        }
        foreach (var log in same) log.Flush(wait: true);
    }

    private static string FolderKey(string dir)
    {
        var full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full;
    }
}
