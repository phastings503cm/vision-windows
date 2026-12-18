using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vision.Core;

// MARK: - The chat archive
//
// Chats kept on disk after they leave the sidebar: %APPDATA%\Vision\archive\, a JSON file per chat (the same format as a live
// one) with a readable Markdown copy beside it. Archiving moves the file (the log writes it first); the row shows at once,
// and the file is read back for its Markdown copy off the UI thread. Restoring moves it back — a worktree chat whose worktree
// is gone reopens in the project it came from — and Delete Forever removes it. The index is built at launch from each file's
// header; search reads titles, then message text and tool output, kept lowercased per file once read. The same steps and words
// as Vision for macOS (ChatArchive.swift).

/// <summary>One chat in the archive, without its timeline.</summary>
/// <param name="Project">The project's folder name (a worktree chat files under its repository).</param>
/// <param name="StartedAt">When the chat began; null for an older file whose rows carry no time.</param>
/// <param name="File">The chat's file in the archive.</param>
public sealed record ArchivedChat(string Id, string Title, string? Project, string? Branch, string? Reason, DateTimeOffset ArchivedAt,
                                  DateTimeOffset UpdatedAt, DateTimeOffset? StartedAt, string File);

public sealed class ChatArchive
{
    private readonly Lock _lock = new();
    private List<ArchivedChat> _chats = [];
    /// <summary>Bumped on every change to the list, so a scan that finishes after an archive or restore doesn't overwrite it with
    /// what the folder held before.</summary>
    private int _edits;
    private Task _pendingWrite = Task.CompletedTask;

    /// <param name="directory">Where archived chats are kept (the app: the data folder's <c>archive</c>).</param>
    public ChatArchive(string directory)
    {
        Directory = directory;
        try
        {
            System.IO.Directory.CreateDirectory(directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Nothing can be archived until it can be made; the app runs on.
        }
    }

    public string Directory { get; }

    /// <summary>Raised (on any thread) when the list changes.</summary>
    public event Action? Changed;

    /// <summary>Every archived chat, newest archived first.</summary>
    public IReadOnlyList<ArchivedChat> Chats
    {
        get
        {
            lock (_lock) return _chats.ToList();
        }
    }

    /// <summary>The Markdown copies still being written (tests wait on them).</summary>
    public Task PendingWrite
    {
        get
        {
            lock (_lock) return _pendingWrite;
        }
    }

    private string FileOf(string id) => Path.Combine(Directory, id + ".json");
    private string MarkdownOf(string id) => Path.Combine(Directory, id + ".md");

    private void Edit(Action<List<ArchivedChat>> change)
    {
        lock (_lock)
        {
            change(_chats);
            _edits++;
        }
        Changed?.Invoke();
    }

    // MARK: The index

    /// <summary>Read the index afresh, off the calling thread (an archive can get big). A scan that finishes after the list
    /// changed reads the folder again rather than lose the change.</summary>
    public async Task LoadAsync()
    {
        while (true)
        {
            int started;
            lock (_lock) started = _edits;
            var chats = await Task.Run(() => Scan(Directory)).ConfigureAwait(false);
            lock (_lock)
            {
                if (_edits != started) continue;
                _chats = chats.ToList();
                _edits++;
            }
            Changed?.Invoke();
            return;
        }
    }

    private static IReadOnlyList<ArchivedChat> Scan(string directory)
    {
        string[] files;
        try
        {
            files = System.IO.Directory.GetFiles(directory, "*.json");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
        return files.Select(Header).OfType<ArchivedChat>().OrderByDescending(c => c.ArchivedAt).ToList();
    }

    /// <summary>Just what the index needs from a chat file: its session row and when its first row happened — not the message
    /// text and tool output.</summary>
    private static ArchivedChat? Header(string path) =>
        // The log's own reading of a chat file's header: its start comes from its first row (sealed runs included) when the
        // session has none. A file this build can't read is left out of the list, never touched.
        ConversationLog.ReadHeader(path) is { Id.Length: > 0 } session ? Row(session, null, path) : null;

    /// <summary>The archive's row for a chat: its project is the folder name of its repository (a worktree chat) or its folder.</summary>
    public static ArchivedChat Row(LogSession session, DateTimeOffset? firstAt, string file)
    {
        var projectPath = session.Worktree?.RepoPath ?? session.Cwd;
        string? project = null;
        if (projectPath is { Length: > 0 } && !PlainChat.IsScratch(projectPath))
            project = Path.GetFileName(projectPath.TrimEnd('\\', '/'));
        return new ArchivedChat(session.Id, session.Title, project is { Length: > 0 } ? project : null, session.Worktree?.Branch,
            session.ArchiveReason, session.ArchivedAt ?? session.UpdatedAt, session.UpdatedAt,
            TranscriptStamp.Known(session.StartedAt ?? firstAt), file);
    }

    // MARK: Archive, restore, delete

    /// <summary>Move chat <paramref name="id"/> out of <paramref name="log"/> and into the archive, recording
    /// <paramref name="reason"/>. The log writes the chat's last changes and moves its file on its writer; this waits for that
    /// one chat to arrive, so the caller lets go of it only once its file is here. Its row is in the list at once; its readable
    /// copy is written off this thread. Null when the log has no such chat or its file couldn't be moved (it then stays in the
    /// log, nothing lost). Call it where the log is used (the UI thread).</summary>
    public ArchivedChat? Archive(string id, ConversationLog log, string reason)
    {
        if (log.Session(id) is not { } live) return null;
        // (A chat without a start time takes its first row's: its timeline is read only then.)
        var firstAt = live.StartedAt is null ? log.ReadRows(id)?.FirstOrDefault()?.At : null;
        var target = FileOf(id);
        var source = log.StoredPath(id);
        // A chat archived before (and restored since) mustn't be searched by its old text.
        Texts.TryRemove(target, out _);
        if (log.ReleaseForArchive(id, Directory, reason) is not { } move) return null;
        // This chat's own last write and move (the writer does them in order; it is quick). One that takes longer than this goes
        // on its way, as on the Mac: a move that then fails leaves the file with the live chats, taken back in.
        try
        {
            move.Wait(TimeSpan.FromSeconds(30));
        }
        catch (AggregateException)
        {
            // Counted as not moved below.
        }
        if (move.IsCompleted && !(move.IsCompletedSuccessfully && move.Result))
        {
            // The file stays with the live chats (the archive's stamp taken off again), so nothing is lost.
            log.TakeBack(source);
            return null;
        }
        if (!move.IsCompleted)
            _ = move.ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully && t.Result) return;
                log.TakeBack(source);
                Edit(chats => chats.RemoveAll(c => c.Id == id && c.File == target));
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        // The row goes in now, from the session the log held (stamped with the archive's time and reason as it went).
        var row = Row(live, firstAt, target);
        Edit(chats =>
        {
            chats.RemoveAll(c => c.Id == id);
            chats.Insert(0, row);
        });
        lock (_lock)
        {
            var previous = _pendingWrite;
            _pendingWrite = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                WriteMarkdown(id, target);
            });
        }
        return row;
    }

    /// <summary>The readable copy beside an archived chat's file.</summary>
    private void WriteMarkdown(string id, string target)
    {
        try
        {
            if (ConversationLog.ReadFile(target) is not { } file) return;
            var copy = MarkdownOf(id);
            File.WriteAllText(copy + ".tmp", ChatExport.Markdown(file.Session, file.Rows), TextUtil.Utf8NoBom);
            File.Move(copy + ".tmp", copy, overwrite: true);
            // Restored or deleted while the copy was being written: it goes too.
            if (!File.Exists(target)) File.Delete(copy);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The chat's own file is what counts; the copy is a convenience.
        }
    }

    /// <summary>Move an archived chat back into <paramref name="log"/>. Returns its session row — repointed at its project when its
    /// worktree no longer exists — or null when it can't be read or written back.</summary>
    public LogSession? Restore(string id, ConversationLog log)
    {
        WaitForWrites();
        var source = FileOf(id);
        var target = Path.Combine(log.StorageDirectory, id + ".json");
        try
        {
            // Every stored field kept: only the archive's own and a gone worktree's are changed.
            if (JsonNode.Parse(File.ReadAllText(source)) is not JsonObject file || file["session"] is not JsonObject session) return null;
            session.Remove("archivedAt");
            session.Remove("archiveReason");
            if (session["worktree"] is JsonObject worktree && worktree["worktreePath"]?.GetValue<string>() is { } path
                && !System.IO.Directory.Exists(path))
            {
                if (worktree["repoPath"]?.GetValue<string>() is { Length: > 0 } repo) session["cwd"] = repo;
                session.Remove("worktree");
            }
            System.IO.Directory.CreateDirectory(log.StorageDirectory);
            File.WriteAllText(target + ".tmp", file.ToJsonString(), TextUtil.Utf8NoBom);
            File.Move(target + ".tmp", target, overwrite: true);
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException
                                          or FormatException)
        {
            return null;
        }
        if (log.Adopt(target) is not { } row) return null;
        // The output kept beside the file goes back with it.
        var blobs = ConversationLog.BlobsFolder(source);
        if (System.IO.Directory.Exists(blobs))
        {
            try
            {
                var liveBlobs = ConversationLog.BlobsFolder(target);
                if (System.IO.Directory.Exists(liveBlobs)) System.IO.Directory.Delete(liveBlobs, recursive: true);
                System.IO.Directory.Move(blobs, liveBlobs);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Left in the archive's folder; the chat's own rows are back.
            }
        }
        RemoveFiles(id);
        Edit(chats => chats.RemoveAll(c => c.Id == id));
        return row;
    }

    /// <summary>Remove an archived chat for good: its file, its readable copy and its kept output.</summary>
    public void DeleteForever(string id)
    {
        WaitForWrites();
        RemoveFiles(id);
        Edit(chats => chats.RemoveAll(c => c.Id == id));
    }

    /// <summary>A readable copy may still be being written: let it land before the chat's files move or go (it is quick).</summary>
    private void WaitForWrites()
    {
        try
        {
            PendingWrite.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // A copy that failed has nothing more to wait for.
        }
    }

    private void RemoveFiles(string id)
    {
        var file = FileOf(id);
        Texts.TryRemove(file, out _);
        foreach (var path in new[] { file, MarkdownOf(id) })
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Left for the next try.
            }
        }
        try
        {
            if (System.IO.Directory.Exists(ConversationLog.BlobsFolder(file))) System.IO.Directory.Delete(ConversationLog.BlobsFolder(file), recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Left for the next try.
        }
    }

    // MARK: Reading and searching

    /// <summary>The readable transcript of an archived chat.</summary>
    public static string Transcript(ArchivedChat chat) =>
        ConversationLog.ReadFile(chat.File) is { } file
            ? ChatExport.Markdown(file.Session, file.Rows)
            : $"This chat's file couldn't be read: {chat.File}";

    /// <summary>Archived chats' lowercased message text by file, filled by searches. An archived file doesn't change; a
    /// restored, deleted or archived-again one drops out.</summary>
    private static readonly ConcurrentDictionary<string, string> Texts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Chats whose title (or project, or branch) or text contains every word of <paramref name="query"/>. Stops early,
    /// with what it has, when <paramref name="cancellationToken"/> is cancelled; a chat's text is read and lowercased once, then
    /// kept for later searches.</summary>
    public static IReadOnlyList<ArchivedChat> Search(string query, IReadOnlyList<ArchivedChat> chats, CancellationToken cancellationToken = default)
    {
        var words = query.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return chats;
        var found = new List<ArchivedChat>();
        foreach (var chat in chats)
        {
            if (cancellationToken.IsCancellationRequested) break;
            var fields = string.Join(" ", chat.Title, chat.Project ?? "", chat.Branch ?? "").ToLowerInvariant();
            if (words.All(fields.Contains))
            {
                found.Add(chat);
                continue;
            }
            if (TextOf(chat.File) is not { } text) continue;
            if (words.All(text.Contains)) found.Add(chat);
        }
        return found;
    }

    /// <summary>The same, off the calling thread.</summary>
    public static Task<IReadOnlyList<ArchivedChat>> SearchAsync(string query, IReadOnlyList<ArchivedChat> chats, CancellationToken cancellationToken = default) =>
        Task.Run(() => Search(query, chats, cancellationToken), CancellationToken.None);

    /// <summary>Whether a chat's text is already kept (tests).</summary>
    internal static bool IsCached(string file) => Texts.ContainsKey(file);

    private static string? TextOf(string file)
    {
        if (Texts.TryGetValue(file, out var cached)) return cached;
        if (ConversationLog.ReadFile(file) is not { } read) return null;
        var text = string.Join(" ", read.Rows.SelectMany(r => new[] { r.Text, r.Output }).Where(t => !string.IsNullOrEmpty(t)))
            .ToLowerInvariant();
        Texts[file] = text;
        return text;
    }
}
