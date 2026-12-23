namespace Vision.Core;

// MARK: - Recording a turn's checkpoint
//
// The file tools call BeforeChange just before they write; a shell command (and a local MCP server's tool that isn't
// read-only) takes a git snapshot before it runs and hands it back after, with the files its command line names (git says
// nothing about ignored files, nor outside a repository). Claude Code's own tools hold the files they name the same way
// (ClaudeCodeCheckpoints). The first time a turn touches a file, the file as it was is kept; later touches in the same turn
// change nothing (the checkpoint is "before the turn", not "before each step"). Finish takes each file's state at the end of
// the turn and saves the record. Subagents write through their parent turn's recorder, so their edits rewind with it; a
// background agent, or a command, still at work after the turn ended adds to it, marked as changed after the turn.

/// <summary>Where a chat's engine finds the recorder of the turn running now (the engine is built once and reused).</summary>
public sealed class CheckpointSlot
{
    private TurnRecorder? _current;

    public TurnRecorder? Current
    {
        get => Volatile.Read(ref _current);
        set => Volatile.Write(ref _current, value);
    }
}

/// <summary>Records the files one turn changes. Thread-safe: subagents running side by side share it.</summary>
public sealed class TurnRecorder
{
    private readonly CheckpointStore _store;
    private readonly TurnCheckpoint _turn;
    private readonly Dictionary<string, CheckpointFile> _files;
    /// <summary>Calls at work now, oldest first, with the files each one names as they were before it.</summary>
    private readonly List<ShellSnapshot> _open = [];
    /// <summary>What each file looked like when its state was last read, and whether its content was kept then: one that looks the
    /// same isn't read again.</summary>
    private readonly Dictionary<string, (long Length, DateTime Written, bool Kept)> _read;
    /// <summary>A file's time moves in steps (about 16 ms on Windows): one written this shortly before it was read may be written
    /// again and look the same.</summary>
    private static readonly TimeSpan ClockStep = TimeSpan.FromMilliseconds(100);
    private readonly Lock _lock = new();
    /// <summary>One reading of the files' state at a time (taken before <see cref="_lock"/>, never after).</summary>
    private readonly Lock _reading = new();
    private bool _finished;
    private string? _repoRoot;
    private bool _repoLooked;

    public static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <param name="title">The turn's title (see <see cref="TurnCheckpoint.TitleOf"/>).</param>
    public TurnRecorder(CheckpointStore store, string chatId, string turnId, string? workspace, string title, DateTimeOffset? at = null)
    {
        _store = store;
        _files = new Dictionary<string, CheckpointFile>(PathComparer);
        _read = new Dictionary<string, (long, DateTime, bool)>(PathComparer);
        var started = at ?? DateTimeOffset.Now;
        _turn = new TurnCheckpoint { Id = turnId, ChatId = chatId, Workspace = workspace, Title = title, StartedAt = started, UpdatedAt = started };
        store.Track(this, live: true);
    }

    public string TurnId => _turn.Id;
    public CheckpointStore Store => _store;

    /// <summary>How many files the turn has touched so far.</summary>
    public int Count
    {
        get
        {
            lock (_lock) return _files.Count;
        }
    }

    /// <summary>Nothing touched so far, and no call at work that names a file.</summary>
    public bool IsEmpty
    {
        get
        {
            lock (_lock) return _files.Count == 0 && _open.Count == 0;
        }
    }

    /// <summary>A tool is about to change <paramref name="path"/>: keep it as it is now, unless this turn already did.</summary>
    public void BeforeChange(string path, string by)
    {
        if (FullPath(path) is not { } full) return;
        lock (_lock)
        {
            if (_files.ContainsKey(full)) return;
        }
        if (Directory.Exists(full)) return;
        var was = EarliestHeld(full) ?? Keep(full);
        Add(new CheckpointFile { Path = full, Before = was.Hash, After = was.Hash, By = by, Skipped = was.Skipped });
    }

    /// <summary>A call is about to run that may change these files: keep them as they are now. They join the turn only once they
    /// have changed (<see cref="AfterShell"/>, or the end of the turn if that comes first); until then the call is open.</summary>
    public ShellSnapshot Hold(IEnumerable<string> paths, string by) => Open(new ShellSnapshot { Named = Held(paths), By = by });

    /// <summary>Before a shell command: the repository's changed tracked files as they are now, and with <paramref name="command"/>
    /// the files it names (<see cref="ShellTargets"/>). Null when that is nothing: a folder that isn't in a git repository (or git
    /// isn't there, or too much is already changed to keep), and a command that names no files.</summary>
    public ShellSnapshot? BeforeShell(string workspace, ShellCommandLine? command = null)
    {
        var root = RepoRoot(workspace);
        var named = Held(command is null ? [] : ShellTargets.Of(command, root));
        var by = command?.By ?? "";
        if (root is null || command is { Background: true } || GitFiles.ChangedTracked(root) is not { } changed || changed.Count > GitFiles.MaxDirtyFiles)
            return named.Count == 0 ? null : Open(new ShellSnapshot { Named = named, By = by });
        var dirty = new Dictionary<string, HeldFile>(PathComparer);
        foreach (var relative in changed)
        {
            if (Full(root, relative) is not { } full) continue;
            dirty[full] = named.GetValueOrDefault(full) ?? Keep(full);
        }
        return Open(new ShellSnapshot { RepoRoot = root, Dirty = dirty, Named = named, By = by });
    }

    /// <summary>After a shell command: every tracked file whose status or content moved since <paramref name="before"/>, and every
    /// file it named that did, is one it changed (unless this turn already kept it). Returns the changes found, for the editor and
    /// the chat's file chips. <paramref name="stillRunning"/>: its call answered, but the command goes on in the background; the
    /// files it names stay held.</summary>
    public IReadOnlyList<FileChange> AfterShell(ShellSnapshot? before, string by, bool stillRunning = false)
    {
        if (before is null) return [];
        var found = NamedChanges(before, by);
        if (!stillRunning) Release(before);
        if (before.RepoRoot is not { } root || GitFiles.Status(root) is not { } changed) return found;
        var candidates = new HashSet<string>(before.Dirty.Keys, PathComparer);
        var relativeOf = new Dictionary<string, string>(PathComparer);
        var untracked = new HashSet<string>(PathComparer);
        foreach (var (status, relative) in changed)
        {
            if (Full(root, relative) is not { } full) continue;
            candidates.Add(full);
            relativeOf[full] = relative;
            if (status == "??") untracked.Add(full);
        }
        candidates.ExceptWith(before.Named.Keys); // (what they held is known: no need to ask git)
        foreach (var full in candidates)
        {
            lock (_lock)
            {
                if (_files.ContainsKey(full)) continue;
            }
            var now = Look(full).Hash;
            string? was;
            string? skipped = null;
            if (before.Dirty.TryGetValue(full, out var kept))
            {
                if (kept.IsUnknown) continue;
                (was, skipped) = (kept.Hash, kept.Skipped);
            }
            else
            {
                // Clean before the command: what git has is what it was — or, when git has nothing, the command created it.
                var relative = relativeOf.GetValueOrDefault(full) ?? Path.GetRelativePath(root, full).Replace('\\', '/');
                var content = untracked.Contains(full) ? null : GitFiles.IndexContent(root, relative);
                if (content is null && !untracked.Contains(full))
                {
                    // git couldn't say what it held: recorded, but never touched by a rewind.
                    Add(new CheckpointFile { Path = full, Before = null, After = now, By = by, Skipped = GitCouldntSay });
                    found.Add(new FileChange(full, now is null ? FileChangeKind.Deleted : FileChangeKind.Modified));
                    continue;
                }
                if (content is null) was = null;
                else if (content.LongLength > CheckpointStore.MaxFileBytes)
                {
                    was = CheckpointStore.Hash(content);
                    skipped = TooLarge(content.LongLength);
                }
                else
                {
                    was = Put(content);
                }
            }
            if (was == now) continue;
            Add(new CheckpointFile { Path = full, Before = was, After = was, By = by, Skipped = skipped });
            found.Add(new FileChange(full, was is null ? FileChangeKind.Created : now is null ? FileChangeKind.Deleted : FileChangeKind.Modified));
        }
        return found;
    }

    /// <summary>A command that went on in the background has ended: what it changed of the files it names joins the turn (marked, when
    /// the turn is over already).</summary>
    public IReadOnlyList<FileChange> AfterBackground(ShellSnapshot before)
    {
        var found = NamedChanges(before, before.By);
        Release(before);
        return found;
    }

    /// <summary>The call won't run after all (it was refused), or not before somebody has said so: what changes in its files meanwhile
    /// isn't its doing.</summary>
    public void Release(ShellSnapshot before)
    {
        lock (_lock) _open.Remove(before);
    }

    /// <summary>A call that was let go of runs now, its files still as they were kept.</summary>
    public void Resume(ShellSnapshot before)
    {
        lock (_lock)
            if (before.Named.Count > 0 && !_open.Contains(before)) _open.Add(before);
    }

    /// <summary>A change Vision heard of only once it was made. A file it created can still be removed again; of one it changed,
    /// <paramref name="was"/> is the text the tool says it held: enough to show the change, not to put the file back byte for byte.</summary>
    public void Reported(string path, string by, bool created, string? was = null)
    {
        if (FullPath(path) is not { } full) return;
        lock (_lock)
        {
            if (_files.ContainsKey(full)) return;
        }
        if (!File.Exists(full)) return;
        var file = EarliestHeld(full) is { } held ? new CheckpointFile { Path = full, Before = held.Hash, Skipped = held.Skipped }
            : created ? new CheckpointFile { Path = full }
            : new CheckpointFile { Path = full, Before = was is null ? null : Put(TextUtil.Utf8NoBom.GetBytes(was)), Skipped = HeardLate };
        file.By = by;
        file.After = file.Before;
        Add(file);
    }

    /// <summary>Bring the record up to date while the turn runs: what the calls at work have changed so far joins it, and each file's
    /// state is read. <see cref="Finish"/> does the same but leaves a file alone that hasn't moved since, so doing this first, off
    /// the UI thread, spares that thread the reading.</summary>
    /// <param name="keep">Put the files' contents in the store, as the end of the turn does. Without it, for a look at the turn as it
    /// stands, only their hashes and lines are noted: each step of a long turn would leave a copy nothing ever needs.</param>
    public void TakeStock(bool keep = true)
    {
        lock (_reading)
        {
            lock (_lock)
            {
                if (_finished) return;
            }
            TakeOpen();
            List<CheckpointFile> files;
            lock (_lock) files = _files.Values.ToList();
            foreach (var file in files) TakeAfter(file, keep);
        }
    }

    /// <summary>The turn is over: take each file's state now, count the lines, save the record. Null when the turn changed nothing
    /// (a file changed and put back counts as nothing, though the record keeps that it was).</summary>
    public TurnCheckpoint? Finish(DateTimeOffset? at = null)
    {
        lock (_reading)
        {
            TakeOpen();
            List<CheckpointFile> files;
            lock (_lock)
            {
                _finished = true;
                files = _files.Values.ToList();
            }
            foreach (var file in files) TakeAfter(file, keep: true);
        }
        TurnCheckpoint snapshot;
        lock (_lock)
        {
            _turn.UpdatedAt = at ?? DateTimeOffset.Now;
            _turn.Files = _files.Values.OrderBy(f => f.Path, PathComparer).Select(f => f.Clone()).ToList();
            snapshot = _turn.Clone();
        }
        _store.Track(this, live: false);
        if (snapshot.Files.Count > 0) TrySave(snapshot);
        return snapshot.Changed.Count == 0 ? null : snapshot;
    }

    /// <summary>The turn as recorded so far.</summary>
    public TurnCheckpoint Snapshot
    {
        get
        {
            lock (_lock)
            {
                var copy = _turn.Clone();
                copy.Files = _files.Values.Select(f => f.Clone()).ToList();
                return copy;
            }
        }
    }

    /// <summary>The contents held for calls at work now (a prune leaves them alone).</summary>
    internal IReadOnlyList<string> HeldHashes
    {
        get
        {
            lock (_lock) return _open.SelectMany(s => s.Named.Values).Select(h => h.Hash).OfType<string>().ToList();
        }
    }

    // MARK: Helpers

    private Dictionary<string, HeldFile> Held(IEnumerable<string> paths)
    {
        var held = new Dictionary<string, HeldFile>(PathComparer);
        foreach (var path in paths)
            if (FullPath(path) is { } full && !Directory.Exists(full)) held[full] = Keep(full);
        return held;
    }

    private ShellSnapshot Open(ShellSnapshot snapshot)
    {
        Resume(snapshot);
        return snapshot;
    }

    /// <summary>What a file held before the first call at work now that names it — a command in the background may have changed it
    /// already, without the turn having noticed.</summary>
    private HeldFile? EarliestHeld(string full)
    {
        lock (_lock)
        {
            foreach (var snapshot in _open)
                if (snapshot.Named.TryGetValue(full, out var held)) return held;
            return null;
        }
    }

    private List<FileChange> NamedChanges(ShellSnapshot before, string by)
    {
        var found = new List<FileChange>();
        foreach (var (full, held) in before.Named)
        {
            var now = Look(full);
            if (now.Hash == held.Hash || held.IsUnknown) continue;
            var was = EarliestHeld(full) ?? held;
            Add(new CheckpointFile { Path = full, Before = was.Hash, After = was.Hash, By = by, Skipped = was.Skipped });
            // (One that can't be read just now is still there.)
            found.Add(new FileChange(full, held.Hash is null ? FileChangeKind.Created
                : now is { Hash: null, Skipped: null } ? FileChangeKind.Deleted : FileChangeKind.Modified));
        }
        return found;
    }

    /// <summary>The turn ends (or is looked at) while calls are at work: what they have changed so far is the turn's.</summary>
    private void TakeOpen()
    {
        List<ShellSnapshot> open;
        lock (_lock) open = [.. _open];
        foreach (var snapshot in open) NamedChanges(snapshot, snapshot.By);
    }

    private void Add(CheckpointFile file)
    {
        bool late;
        lock (_lock)
        {
            if (!_files.TryAdd(file.Path, file)) return;
            late = _finished;
        }
        if (!late) return;
        // A background agent of a turn that is already over: it joins the turn, what it leaves unknown.
        file.Late = true;
        TurnCheckpoint snapshot;
        lock (_lock)
        {
            _turn.UpdatedAt = DateTimeOffset.Now;
            _turn.Files = _files.Values.OrderBy(f => f.Path, PathComparer).Select(f => f.Clone()).ToList();
            snapshot = _turn.Clone();
        }
        TrySave(snapshot);
    }

    private void TrySave(TurnCheckpoint turn)
    {
        try
        {
            _store.Save(turn);
            _store.NoteWriteLanded();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The turn just can't be rewound later — and the app says so (CheckpointStore.WriteFailed).
            _store.ReportWriteFailure(ex);
        }
    }

    private void TakeAfter(CheckpointFile file, bool keep)
    {
        if (file.IsLate) return;
        var stamp = Stamp(file.Path);
        lock (_lock)
        {
            if (_read.TryGetValue(file.Path, out var known) && (known.Length, known.Written) == stamp && (known.Kept || !keep)) return;
        }
        var settled = DateTime.UtcNow - stamp.Written > ClockStep;
        var now = Look(file.Path);
        var after = keep && now.Bytes is { } bytes ? Put(bytes) : now.Hash;
        // (One that can't be read just now can still be put back.)
        var skipped = file.Skipped ?? (now.Bytes is null && now.Hash is not null ? now.Skipped : null);
        var (binary, added, removed) = (false, 0, 0);
        if (skipped is null)
        {
            var before = file.Before is { } b ? _store.Get(b) : [];
            var beforeText = before is null ? null : FileText.Decode(before)?.Text;
            var afterText = now.Bytes is null ? "" : FileText.Decode(now.Bytes)?.Text;
            if (beforeText is null || afterText is null) binary = true;
            else (added, removed) = LineDiff.Count(beforeText, afterText);
        }
        lock (_lock)
        {
            (file.After, file.Skipped, file.Binary, file.Added, file.Removed) = (after, skipped, binary, added, removed);
            // (Unreadable just now, or only just written: looked at again next time.)
            if (settled && (now.Skipped is null || now.Hash is not null)) _read[file.Path] = (stamp.Length, stamp.Written, keep);
            else _read.Remove(file.Path);
        }
    }

    private static (long Length, DateTime Written) Stamp(string full)
    {
        try
        {
            var info = new FileInfo(full);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc) : (-1, default);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (-1, default);
        }
    }

    /// <summary>What is at <paramref name="full"/> now, its content put in the store.</summary>
    private HeldFile Keep(string full)
    {
        var now = Look(full);
        return new HeldFile(now.Bytes is { } bytes ? Put(bytes) : now.Hash, now.Skipped);
    }

    /// <summary>What is at <paramref name="full"/> now: its content and hash (null when there is no file), or why it can't be kept. A
    /// file too large to keep isn't read: its size and date stand in for its hash, which is enough to tell that it changed.</summary>
    internal static (byte[]? Bytes, string? Hash, string? Skipped) Look(string full)
    {
        try
        {
            var info = new FileInfo(full);
            if (!info.Exists) return default;
            if (info.Length > CheckpointStore.MaxFileBytes)
                return (null, CheckpointStore.Hash(TextUtil.Utf8NoBom.GetBytes($"{info.Length} {info.LastWriteTimeUtc.Ticks}")), TooLarge(info.Length));
            var bytes = File.ReadAllBytes(full);
            return (bytes, CheckpointStore.Hash(bytes), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, null, "it couldn't be read");
        }
    }

    private static string TooLarge(long bytes) => $"too large to keep ({AttachmentFormat.Bytes(bytes)})";

    /// <summary>A shell command changed a file git couldn't give the earlier content of (the Mac's words).</summary>
    public const string GitCouldntSay = "git couldn't say what it held before";

    /// <summary>A tool of Claude Code's changed it before Vision could keep it.</summary>
    public const string HeardLate = "Vision heard of the change only once it was made";

    private string Put(byte[] bytes)
    {
        try
        {
            return _store.Put(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _store.ReportWriteFailure(ex);
            return CheckpointStore.Hash(bytes);
        }
    }

    internal static byte[]? ReadOrNull(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private string? RepoRoot(string workspace)
    {
        lock (_lock)
        {
            if (_repoLooked) return _repoRoot;
        }
        var root = GitFiles.RepoRoot(workspace);
        lock (_lock)
        {
            _repoLooked = true;
            _repoRoot = root;
        }
        return root;
    }

    private static string? Full(string root, string relative) => FullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));

    private static string? FullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
