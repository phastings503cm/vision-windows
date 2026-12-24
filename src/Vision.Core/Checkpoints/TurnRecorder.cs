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
    /// <summary>Files that couldn't be kept as they were when last read, though what they held before the turn is: they may be smaller
    /// again by the end.</summary>
    private readonly HashSet<string> _skippedNow = new(PathComparer);
    /// <summary>A file's time moves in steps (about 16 ms on Windows): one written this shortly before it was read may be written
    /// again and look the same.</summary>
    private static readonly TimeSpan ClockStep = TimeSpan.FromMilliseconds(100);
    /// <summary>A tool that said it was about to write a file has done so by then.</summary>
    private static readonly TimeSpan ToolsWrite = TimeSpan.FromMilliseconds(500);
    /// <summary>How far a file server's clock may be behind.</summary>
    private static readonly TimeSpan ServerClock = TimeSpan.FromMinutes(5);
    private readonly Lock _lock = new();
    /// <summary>One reading of the files' state at a time (taken before <see cref="_lock"/>, never after).</summary>
    private readonly Lock _reading = new();
    private bool _finished;
    /// <summary>One spelling for the files of a project opened through a link (<see cref="ClaudeCodePaths.AsOpened"/>).</summary>
    private readonly Lazy<Func<string, string>?> _asOpened;
    private string? _repoRoot;
    private bool _repoLooked;
    private GitConversion? _conversion;
    private string? _indexFile;
    /// <summary>The commit checked out before the turn's first command.</summary>
    private string? _firstHead;
    /// <summary>Files known only by a commit made while a command ran: the command's, or somebody else's.</summary>
    private readonly HashSet<string> _committed = new(PathComparer);

    public static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <param name="title">The turn's title (see <see cref="TurnCheckpoint.TitleOf"/>).</param>
    public TurnRecorder(CheckpointStore store, string chatId, string turnId, string? workspace, string title, DateTimeOffset? at = null)
    {
        _store = store;
        _files = new Dictionary<string, CheckpointFile>(PathComparer);
        _read = new Dictionary<string, (long, DateTime, bool)>(PathComparer);
        var started = at ?? DateTimeOffset.Now;
        _turn = new TurnCheckpoint { Id = turnId, ChatId = chatId, Workspace = workspace, Title = title, StartedAt = started, UpdatedAt = started };
        _asOpened = new Lazy<Func<string, string>?>(() => ClaudeCodePaths.AsOpened(workspace));
        store.Track(this);
    }

    public string TurnId => _turn.Id;
    internal string ChatId => _turn.ChatId;
    /// <summary>Tells the turn apart from every other one.</summary>
    internal string Key => $"{_turn.ChatId}/{_turn.Id}";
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
        if (Spelled(path) is not { } full) return;
        _store.NoteWriter(this, full, new HeldFile(Look(full).Hash, null));
        lock (_lock)
        {
            if (_files.TryGetValue(full, out var known) && !LeftAsItWas(known)) return;
        }
        if (Directory.Exists(full)) return;
        var was = EarliestHeld(full) ?? Keep(full);
        Add(new CheckpointFile { Path = full, Before = was.Hash, After = was.Hash, By = by, Skipped = was.Skipped, KeptAt = was.At, Link = was.Link });
    }

    /// <summary>A call is about to run that may change these files: keep them as they are now. They join the turn only once they
    /// have changed (<see cref="AfterShell"/>, or the end of the turn if that comes first); until then the call is open.</summary>
    public ShellSnapshot Hold(IEnumerable<string> paths, string by) => Open(new ShellSnapshot { Named = Held(paths), By = by });

    /// <summary>Before a shell command: the repository's changed files as they are now, and with <paramref name="command"/> the files it
    /// names (<see cref="ShellTargets"/>). Null when that is nothing: a folder that isn't in a git repository (or git isn't there, or
    /// too much is already changed to keep), and a command that names no files.</summary>
    public ShellSnapshot? BeforeShell(string workspace, ShellCommandLine? command = null)
    {
        var root = RepoRoot(workspace);
        var began = DateTime.UtcNow;
        var listing = new Lazy<GitListing?>(() => root is null ? null : GitFiles.Listing(root));
        // Whether git finds what the command changes. Where it can't, the folders it names are kept file by file as well.
        var git = command is { Background: true } || listing.Value is not { } all || all.Changed.Count > GitFiles.MaxDirtyFiles ? null : all;
        var by = command?.By ?? "";
        var named = Held(command is null ? [] : ShellTargets.Of(command with { Folder = Spelled(command.Folder) ?? command.Folder }, () => listing.Value, git is not null));
        if (git is null) return named.Count == 0 ? null : Open(new ShellSnapshot { Within = root, Head = root is null ? null : GitFiles.Head(root), Named = named, By = by });
        var dirty = new Dictionary<string, HeldFile>(PathComparer);
        foreach (var full in git.Changed) Keep(full, dirty, named);
        var head = GitFiles.Head(git.Root);
        lock (_lock) _firstHead ??= head;
        return Open(new ShellSnapshot { Git = git, Within = git.Root, Head = head, Conversion = Conversion(git.Root), Index = GitFiles.ReadIndex(IndexFile(git.Root)), Dirty = dirty, Named = named, By = by, TakenAtUtc = began });
    }

    /// <summary>After a shell command: every file git lists whose content moved since <paramref name="before"/>, and every file it
    /// named that did, is one it changed (unless this turn already kept it, or another turn is known to have written to it before the
    /// command did: two chats may work in one folder). Returns the changes found, for the editor and the chat's file chips.
    /// <paramref name="stillRunning"/>: its call answered, but the command goes on in the background; the files it names stay held.</summary>
    public IReadOnlyList<FileChange> AfterShell(ShellSnapshot? before, string by, bool stillRunning = false)
    {
        if (before is null) return [];
        var log = new Lazy<IReadOnlyList<(string, string)>>(() => HeadLog(before));
        var elsewhere = new Lazy<GitMove?>(() => Moved(before, log.Value));
        var found = NamedChanges(before, by, elsewhere);
        foreach (var change in found) _store.NoteWriter(this, change.Path, before.Named[change.Path]);
        if (!stillRunning) Close(before);
        var changed = before.Git is null ? null : GitFiles.Status(before.Git.Root);
        var committed = changed is not null ? GitFiles.Committed(before, log.Value, _firstHead) : [];
        if (_store.CommandEnds(before)) committed = []; // (another turn's ran there too: nobody can say whose they are)
        if (before.Git is not { } git || changed is null) return found;
        var candidates = new HashSet<string>(before.Dirty.Keys, PathComparer);
        foreach (var (_, relative) in changed)
            if (!relative.EndsWith('/') && GitFiles.Full(git.Root, relative) is { } full) candidates.Add(full); // (a folder is a repository of its own)
        candidates.UnionWith(committed);
        var moved = elsewhere.Value;
        // (What they held is known: no need to ask git, unless it wrote them anew.)
        candidates.ExceptWith(before.Looked.Where(full => moved?.Files.Contains(full) != true));
        lock (_lock) candidates.ExceptWith(_files.Keys);

        // Another turn wrote to it meanwhile, and had found it as it was before the command: not the command's doing. (What it found
        // changed, the command had changed by then, and what was written again after it the command may have: without it here that
        // change would be in neither turn. With it, Finish has a rewind ask.)
        bool IsAnothers(string full, string? was) => _store.FirstWritten(full, before.TakenAtUtc, except: this) is { } other
            && (other.Held is null || other.Held.Hash == was) && !WrittenAgain(full);
        bool WrittenAgain(string full) => _store.LastWritten(full, except: this) is { } last
            && Stamp(full).Written > last + (IsOnShare(git.Root) ? ServerClock : ToolsWrite);

        void Changed(string full, string? was, string? skipped, DateTimeOffset keptAt, string? link = null)
        {
            var now = Look(full).Hash;
            if (was == now || (link is not null && LinkAt(full) == link) || IsAnothers(full, was)) return;
            if (!before.Dirty.ContainsKey(full) && committed.Contains(full))
                lock (_lock) _committed.Add(full);
            Add(new CheckpointFile { Path = full, Before = was, After = was, By = by, Skipped = skipped, KeptAt = keptAt, Link = link });
            found.Add(new FileChange(full, was is null ? FileChangeKind.Created : now is null ? FileChangeKind.Deleted : FileChangeKind.Modified));
            // (Of two turns' commands at work at once either may have done it: both list it, and the one that is done last asks before
            // it puts the file back, see Finish.)
            if (_store.FirstWritten(full, before.TakenAtUtc, except: this, sure: false) is null) _store.NoteWriter(this, full, new HeldFile(was, skipped), sure: false);
        }

        // git couldn't say what it held: recorded, but never touched by a rewind.
        void Unknown(string full)
        {
            if (_store.FirstWritten(full, before.TakenAtUtc, except: this) is not null) return;
            var now = Look(full).Hash;
            Add(new CheckpointFile { Path = full, Before = null, After = now, By = by, Skipped = GitCouldntSay });
            found.Add(new FileChange(full, now is null && !Path.Exists(full) ? FileChangeKind.Deleted : FileChangeKind.Modified));
        }

        foreach (var full in candidates)
            if (before.Dirty.TryGetValue(full, out var kept) && !kept.IsUnknown) Changed(full, kept.Hash, kept.Skipped, kept.At, kept.Link);
        candidates.ExceptWith(before.Dirty.Keys);
        // (One that holds what it held before all that isn't changed: `git checkout feature && git checkout main -- file`.)
        if (moved is not null && candidates.Where(moved.Files.Contains).ToList() is { Count: > 0 } others)
            candidates.ExceptWith(GitFiles.Commit(before)?.Unchanged(others) ?? new HashSet<string>());
        if (candidates.Count == 0) return found;

        // Not listed before the command: a clean file then, which held what the commit has — or one git left out — or none at all.
        var began = FileTimeOf(before.TakenAtUtc, git.Root);
        var commit = GitFiles.Commit(before, moved);
        // (After a reset, or in the middle of a rebase, nobody can say which of two commits' files the command found.)
        bool EitherOfTwo(string full) => moved is { Written: false } && moved.Files.Contains(full);
        bool WasThere(string full) => commit is null || commit.Has(full) || git.LeftOut(full) || commit.InSubmodule(full) || (EitherOfTwo(full) && Path.Exists(full));
        // One that was there, still is, and hasn't been written to isn't the command's doing, whatever git makes of it now: it was
        // taken out of the index, or git compares it in another way (line endings, LFS), or was told to look at it after all
        // (`git update-index --assume-unchanged`: it may hold something else than the commit).
        var touched = GitFiles.Touched(before, compare: commit is not null && before.Conversion?.AttributeSource == true);
        // (Without git's word on it, the file's own times: on a share they may be minutes off.)
        bool HeldTheCommits(string full) => commit?.Has(full) == true && !EitherOfTwo(full)
            && (commit.BroughtIn(full) || (touched?.Contains(full) ?? WrittenSince(full, began)));
        // (The index also knows what is another file now when the commit is gone: the repository was made anew.)
        candidates.RemoveWhere(full => WasThere(full) && !HeldTheCommits(full) && touched?.Contains(full) != true && !WrittenSince(full, before.TakenAtUtc - ClockStep));
        // Any file, also one that isn't a candidate: another than before the command, or new.
        bool MayBeAnother(string full) => WrittenSince(full, began) || (before.Dirty.TryGetValue(full, out var held) ? held.Hash != Look(full).Hash
            : !WasThere(full) || touched?.Contains(full) == true);
        var unchanged = commit?.Unchanged(candidates) ?? new HashSet<string>();
        // (Git makes the same of a file with other line endings, or of a notebook with other outputs: its length tells.)
        bool IsAnotherLength(string full) => HeldTheCommits(full) && commit!.Size(full) is > 0 and var size && (uint)Stamp(full).Length != size;
        var asked = new List<string>();
        foreach (var full in candidates.Where(WasThere))
        {
            if (unchanged.Contains(full) && !IsAnotherLength(full)) continue; // the command only made git list it
            if (commit is null || !HeldTheCommits(full)) Unknown(full); // (it may have held anything)
            else if (!commit.IsLink(full)) asked.Add(full);
            else if (LinkAt(full) is null) Unknown(full); // (what git has says where it led: no file's content to put back)
        }
        foreach (var (full, content) in commit?.Contents(asked, MayBeAnother) ?? [])
        {
            if (content is null) Unknown(full);
            else if (content.LongLength > CheckpointStore.MaxFileBytes) Changed(full, CheckpointStore.Hash(content), TooLarge(content.LongLength), before.TakenAtUtc);
            else Changed(full, Put(content), null, before.TakenAtUtc);
        }
        // (New ones last: what the command took away is known by then.)
        foreach (var full in candidates.Where(full => !WasThere(full))) Changed(full, null, MovedHere(full, git.Root) ? WasElsewhere : null, before.TakenAtUtc);
        return found;
    }

    /// <summary>A file that is new to git, but older than the turn: it was moved here (a copy, or a file unpacked, is made anew). When
    /// the turn doesn't put it back where it was — git ignored it there, or it came from outside the project — it is the only one there
    /// is, and a rewind mustn't delete it.</summary>
    private bool MovedHere(string full, string root)
    {
        try
        {
            var file = new FileInfo(full);
            var began = FileTimeOf(_turn.StartedAt.UtcDateTime, root);
            if (!file.Exists || file.CreationTimeUtc >= began || file.LastWriteTimeUtc >= began || Look(full).Hash is not { } hash) return false;
            lock (_lock) return !_files.Values.Any(f => f.Before == hash && f.Skipped is null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>What was written after <paramref name="at"/> has a time from this on: a moment earlier, or minutes on a share, where it is
    /// the server's clock that says when.</summary>
    private static DateTime FileTimeOf(DateTime at, string root) => at - (IsOnShare(root) ? ServerClock : ClockStep);

    private static bool IsOnShare(string folder)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (folder.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        try
        {
            return new DriveInfo(folder).DriveType == DriveType.Network;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            return true;
        }
    }

    /// <summary>Made or written to since <paramref name="at"/> by the file's own times, or gone. (A copy, or a file unpacked, may have
    /// kept an older date: of the files git had, its index tells, see <see cref="GitFiles.Touched"/>.)</summary>
    internal static bool WrittenSince(string full, DateTime at)
    {
        try
        {
            var file = new FileInfo(full);
            // (No file, but there all the same: a link to a folder. git lists it like a file.)
            var isFolder = !file.Exists && new DirectoryInfo(full).LinkTarget is not null;
            return (!file.Exists && !isFolder) || file.CreationTimeUtc >= at || file.LastWriteTimeUtc >= at;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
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
        Close(before);
        _store.CommandEnds(before);
    }

    private void Close(ShellSnapshot before)
    {
        lock (_lock) _open.Remove(before);
    }

    /// <summary>A call that was let go of runs now, its files still as they were kept.</summary>
    public void Resume(ShellSnapshot before)
    {
        if (before.Git is not null) _store.CommandBegins(this, before);
        lock (_lock)
            if (before.Named.Count > 0 && !_open.Contains(before)) _open.Add(before);
    }

    /// <summary>A change Vision heard of only once it was made. A file it created can still be removed again; of one it changed,
    /// <paramref name="was"/> is the text the tool says it held: enough to show the change, not to put the file back byte for byte.</summary>
    public void Reported(string path, string by, bool created, string? was = null)
    {
        if (Spelled(path) is not { } full) return;
        _store.NoteWriter(this, full, null);
        lock (_lock)
        {
            if (_files.ContainsKey(full)) return;
        }
        if (!File.Exists(full)) return;
        var file = EarliestHeld(full) is { } held ? new CheckpointFile { Path = full, Before = held.Hash, Skipped = held.Skipped, KeptAt = held.At }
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
            foreach (var file in files)
            {
                TakeAfter(file, keep: true);
                if (file is not { Unchanged: false, Skipped: null, KeptAt: { } kept }) continue;
                // (What another turn wrote to it since is in there too, and would go with it: a rewind asks first. As it does for what was
                // committed: a program in the background or the person may have done that while the command ran.)
                var anothers = _store.FirstWritten(file.Path, kept.UtcDateTime, except: this, sure: false) is not null;
                lock (_lock)
                    if (anothers || _committed.Contains(file.Path)) file.Late = true;
            }
        }
        TurnCheckpoint snapshot = null!;
        TrySave(() => _store.End(this, () =>
        {
            lock (_lock)
            {
                _turn.UpdatedAt = at ?? DateTimeOffset.Now;
                _turn.Files = _files.Values.OrderBy(f => f.Path, PathComparer).Select(f => f.Clone()).ToList();
                return snapshot = _turn.Clone();
            }
        }));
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
            if (Spelled(path) is { } full && !Directory.Exists(full)) Keep(full, held);
        return held;
    }

    /// <summary>Keep a file as it is now — and when it is a link, the file it leads to as well, by its own name: that is the one that
    /// changes when the link is written to.</summary>
    private void Keep(string full, Dictionary<string, HeldFile> held, IReadOnlyDictionary<string, HeldFile>? known = null)
    {
        if (held.ContainsKey(full)) return;
        var kept = held[full] = known?.GetValueOrDefault(full) ?? Keep(full);
        if (kept.Link is not null && Target(full) is { } target && !Directory.Exists(target)) held.TryAdd(target, known?.GetValueOrDefault(target) ?? Keep(target));
    }

    private string? Target(string link)
    {
        try
        {
            return File.ResolveLinkTarget(link, returnFinalTarget: true) is { } target ? Spelled(target.FullName) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Where the symbolic link at <paramref name="full"/> leads, as it says it; null when there is none.</summary>
    internal static string? LinkAt(string full)
    {
        try
        {
            var file = new FileInfo(full);
            return file.Attributes.HasFlag(FileAttributes.ReparsePoint) ? file.LinkTarget : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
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

    /// <summary>What HEAD's log says when the command may have moved it (it can't without git writing a new index).</summary>
    private IReadOnlyList<(string, string)> HeadLog(ShellSnapshot before) =>
        before.Within is { } root && IndexFile(root) is { } index && Stamp(index).Written != before.Index?.WrittenUtc ? GitFiles.HeadLog(root) : [];

    private GitMove? Moved(ShellSnapshot before, IReadOnlyList<(string, string)> log) =>
        log.Count == 0 ? null : GitFiles.Moved(before, log, halfway: IndexFile(before.Within!) is { } index && GitFiles.Halfway(index));

    /// <param name="elsewhere">Where the command took HEAD, when that is asked for elsewhere too.</param>
    private List<FileChange> NamedChanges(ShellSnapshot before, string by, Lazy<GitMove?>? elsewhere = null)
    {
        elsewhere ??= new Lazy<GitMove?>(() => Moved(before, HeadLog(before)));
        var found = new List<FileChange>();
        foreach (var (full, held) in before.Named)
        {
            var now = Look(full);
            if (now.Hash == held.Hash || held.IsUnknown) continue;
            if (held.Link is not null && LinkAt(full) == held.Link) continue; // (the file it leads to changed)
            if (elsewhere.Value?.Files.Contains(full) == true) continue; // (a checkout brought in another first: git is asked what it held, or nobody)
            var was = EarliestHeld(full) ?? held;
            Add(new CheckpointFile { Path = full, Before = was.Hash, After = was.Hash, By = by, Skipped = was.Skipped, KeptAt = was.At, Link = was.Link });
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
        file.KeptAt ??= DateTimeOffset.Now;
        lock (_lock)
        {
            if (!_files.TryAdd(file.Path, file))
            {
                var known = _files[file.Path];
                if (!LeftAsItWas(known)) return;
                (known.KeptAt, file) = (file.KeptAt, known);
            }
            // A background agent of a turn that is already over: it joins the turn, what it leaves unknown.
            if (late = _finished) file.Late = true;
        }
        if (!late) return;
        // The saved record may say more by now than this copy of it (that the turn was rewound), and is gone when its chat was deleted.
        TrySave(() =>
        {
            _store.AddLate(Snapshot, file, DateTimeOffset.Now);
            return true;
        });
    }

    /// <summary>The turn is over and had left the file as it found it (changed and put back, or not changed yet): what changes it now
    /// changes it after all.</summary>
    private bool LeftAsItWas(CheckpointFile file) => _finished && file is { Unchanged: true, Skipped: null };

    /// <param name="save">Says whether it wrote anything.</param>
    private void TrySave(Func<bool> save)
    {
        try
        {
            if (save()) _store.NoteWriteLanded();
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
        var fromBefore = _skippedNow.Remove(file.Path) ? null : file.Skipped;
        var skipped = fromBefore ?? (now.Bytes is null && now.Hash is not null ? now.Skipped : null);
        if (fromBefore is null && skipped is not null) _skippedNow.Add(file.Path);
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
        return new HeldFile(now.Bytes is { } bytes ? Put(bytes) : now.Hash, now.Skipped) { Link = LinkAt(full) };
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

    /// <summary>A command moved a file here from where git didn't know of it.</summary>
    public const string WasElsewhere = "it was moved here from a place that wasn't kept";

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

    /// <summary>Asked for once, before the turn's first command: one that changes git's settings leaves the files as they are.</summary>
    private GitConversion? Conversion(string root)
    {
        lock (_lock)
        {
            if (_conversion is not null) return _conversion;
        }
        var conversion = GitFiles.Conversion(root);
        lock (_lock) return _conversion ??= conversion;
    }

    /// <summary>Asked for once: it stays where it is.</summary>
    private string? IndexFile(string root)
    {
        lock (_lock)
        {
            if (_indexFile is not null) return _indexFile;
        }
        var file = GitFiles.IndexFile(root);
        lock (_lock) return _indexFile ??= file;
    }

    /// <summary>The full path, in the project's own spelling when the project was opened through a link.</summary>
    private string? Spelled(string path) => FullPath(path) is { } full ? _asOpened.Value?.Invoke(full) ?? full : null;

    internal static string? FullPath(string path)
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
