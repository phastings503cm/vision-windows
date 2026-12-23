using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vision.Core;

// MARK: - Who is changing which file
//
// Several agents can work in one folder at the same time: a fan-out of subagents, a background agent next to the chat's own,
// two chats on one project. Telling them to keep out of each other's files isn't enough, so the harness sees to it: a file a
// subagent begins to change is its own until it ends, and anyone else who tries to write it is told who has it and what to do
// instead. A task may also reserve what it is going to change before it starts. The same object knows who is at work in which
// folder, for the git commands that would change the folder under them.
//
// Reading is always allowed. The chat's own agent holds nothing: it only has to ask. A claim belongs to the task, not to one
// attempt at it, and goes when the task ends, however it ends (see AgentTool.RunCoreAsync). The same rules as Vision for macOS
// (WorkspaceClaims.swift); paths are compared as Windows compares them — either slash, any case.

/// <summary>Who is asking for a file, or has it.</summary>
public sealed record Claimant(string Id, string Name, string? Chat = null, bool IsSubagent = true);

/// <summary>A file a tool did not change because another agent had it.</summary>
public sealed record RefusedFile(string Path, string Holder)
{
    /// <summary>Tells the same file apart from others whatever it is called.</summary>
    internal string Key { get; init; } = "";
}

// MARK: - What is claimed

/// <summary>A file, a folder with what is in it, or a glob, in a form two of which can be compared: absolute, one kind of
/// slash, and in lower case (Windows and Mac volumes ignore case).</summary>
public sealed class ClaimPath : IEquatable<ClaimPath>
{
    internal enum PartKind { Name, Wild, AnyDepth }

    internal readonly record struct Part(PartKind Kind, string Text = "")
    {
        public static Part Named(string text) => new(PartKind.Name, text);
        public static Part Wildcard(string text) => new(PartKind.Wild, text);
        public static readonly Part Any = new(PartKind.AnyDepth);
    }

    /// <summary>As messages name it: relative to the project when it is inside it, a glob as it was given.</summary>
    public string Shown { get; }
    internal string Key { get; }
    internal IReadOnlyList<Part> Parts { get; }
    internal bool IsLiteral { get; }
    /// <summary>It stands for what is inside it as well: a folder, or a glob that ends in <c>*</c>.</summary>
    internal bool CoversContents { get; }

    private ClaimPath(string shown, string key, IReadOnlyList<Part> parts, bool isLiteral, bool coversContents)
    {
        Shown = shown;
        Key = key;
        Parts = parts;
        IsLiteral = isLiteral;
        CoversContents = coversContents;
    }

    /// <summary>One file or folder a tool is about to change.</summary>
    public static ClaimPath Of(string path, string workspace) => Literal(path, workspace, null);

    private static ClaimPath Literal(string path, string workspace, bool? isFolder)
    {
        var key = KeyOf(path);
        var isWorkspace = key == KeyOf(workspace);
        var shown = isWorkspace ? FolderName(workspace) : Display(path, workspace);
        return new ClaimPath(shown, key, Names(key).Select(Part.Named).ToList(), true, isFolder ?? Directory.Exists(path));
    }

    private static string FolderName(string folder)
    {
        var trimmed = folder.TrimEnd('\\', '/');
        var cut = trimmed.LastIndexOfAny(['\\', '/']);
        var name = cut >= 0 ? trimmed[(cut + 1)..] : trimmed;
        return name + (Separator(folder) == '\\' ? "\\" : "/");
    }

    /// <summary>What a task says it will change: a path, a folder, or a glob. Something that contains the whole project
    /// ("C:\", "..") is taken to mean the project. Null when it says nothing.</summary>
    public static ClaimPath? Reserving(string raw, string workspace)
    {
        var text = raw.Trim();
        if (text.Length == 0) return null;
        // On a Windows drive, "/" (like "\") is the top of the drive the project is on.
        if (FileEdits.IsWindowsRooted(workspace) && text.StartsWith('/') && !text.StartsWith("//", StringComparison.Ordinal)) text = "\\" + text[1..];
        if (!text.Any(IsWildcard))
        {
            var path = Literal(FileEdits.Resolve(text, workspace), workspace, text.EndsWith('/') || text.EndsWith('\\') ? true : null);
            return path.Contains(workspace) ? Literal(workspace, workspace, true) : path;
        }
        // "*.css", with no folder in it, means files of that name anywhere, as it does for the glob tool.
        var full = Resolved(FileEdits.Resolve(text.Contains('/') || text.Contains('\\') ? text : "**/" + text, workspace));
        var pieces = Names(full).Where(p => p != ".").ToList();
        var first = pieces.FindIndex(piece => piece.Any(IsWildcard));
        if (first < 0) first = pieces.Count;
        var parts = new List<Part>();
        foreach (var name in pieces.Take(first)) parts.Add(Part.Named(Folded(name)));
        foreach (var piece in pieces.Skip(first))
        {
            var name = Folded(piece);
            if (!name.Any(IsWildcard))
            {
                parts.Add(Part.Named(name));
            }
            else if (name.StartsWith("**", StringComparison.Ordinal))
            {
                parts.Add(Part.Any);
                // `**.ts` crosses folders and then matches a name.
                var rest = name.TrimStart('*');
                if (rest.Length > 0) parts.Add(Part.Wildcard("*" + rest));
            }
            else
            {
                parts.Add(Part.Wildcard(name));
            }
        }
        var spelled = string.Join("/", parts.Select(p => p.Kind == PartKind.AnyDepth ? "**" : p.Text));
        var last = pieces.Count > 0 ? pieces[^1] : "";
        return new ClaimPath(text, RootOf(full) + spelled, parts, false, last.All(c => c == '*'));
    }

    private static bool IsWildcard(char c) => c is '*' or '?';

    /// <summary>The files a model named, in whatever shape it sent them: a list, one string, a list inside a string, names
    /// separated by commas or lines, <c>{a,b}</c> choices.</summary>
    public static IReadOnlyList<string> Names(JsonNode? value)
    {
        var list = new List<string>();
        switch (value)
        {
            case JsonArray items:
                foreach (var item in items)
                {
                    if (item is JsonValue v && v.TryGetValue<string>(out var text)) list.AddRange(Separated(text));
                    else if (item is JsonObject entry
                             && (entry["path"] ?? entry["file_path"] ?? entry["file"]) is JsonValue p && p.TryGetValue<string>(out var path))
                        list.Add(path);
                }
                break;
            case JsonValue single when single.TryGetValue<string>(out var text):
                if (text.TrimStart().StartsWith('['))
                {
                    try
                    {
                        if (JsonNode.Parse(text) is JsonArray inner) return Names(inner);
                    }
                    catch (JsonException)
                    {
                        // Not a list after all: read it as names.
                    }
                }
                list.AddRange(Separated(text));
                break;
        }
        return list.SelectMany(n => ExpandingBraces(n))
            .Select(n => n.Trim().Trim('"', '\'', '`').Trim())
            .Where(n => n.Length > 0)
            .ToList();
    }

    /// <summary><paramref name="text"/> cut at line breaks and at commas that aren't inside braces.</summary>
    private static List<string> Separated(string text)
    {
        var output = new List<string>();
        var current = new StringBuilder();
        var depth = 0;
        foreach (var c in text)
        {
            if (c is '\n' or '\r' || (c == ',' && depth == 0))
            {
                output.Add(current.ToString());
                current.Clear();
                continue;
            }
            if (c == '{') depth++;
            if (c == '}') depth = Math.Max(0, depth - 1);
            current.Append(c);
        }
        output.Add(current.ToString());
        return output;
    }

    /// <summary><c>src/{a,b}.ts</c> as the two names it stands for.</summary>
    private static IEnumerable<string> ExpandingBraces(string text, int depth = 0)
    {
        var open = text.IndexOf('{');
        var close = open < 0 ? -1 : text.IndexOf('}', open);
        if (depth >= 3 || open < 0 || close < 0 || !text[open..close].Contains(',')) return [text];
        var head = text[..open];
        var tail = text[(close + 1)..];
        var choices = text[(open + 1)..close].Split(',').Take(16);
        return choices.SelectMany(choice => ExpandingBraces(head + choice + tail, depth + 1));
    }

    // MARK: Comparing

    /// <summary>Whether the two can name one file.</summary>
    internal bool Overlaps(ClaimPath other)
    {
        if (IsLiteral && other.IsLiteral) return Key == other.Key || IsInside(other.Key, Key) || IsInside(Key, other.Key);
        return Meet(CoversContents ? [.. Parts, Part.Any] : Parts, other.CoversContents ? [.. other.Parts, Part.Any] : other.Parts);
    }

    /// <summary>Whether <paramref name="folder"/> is this folder or somewhere inside it.</summary>
    internal bool Contains(string folder)
    {
        var key = KeyOf(folder);
        return IsLiteral && (Key == key || IsInside(key, Key));
    }

    /// <summary>Whether it stands for everything in <paramref name="folder"/>: the folder itself, one around it, or a glob that
    /// any name fits.</summary>
    internal bool CoversAll(string folder)
    {
        if (IsLiteral) return Contains(folder);
        // A file right in the folder whose name nobody had in mind.
        IReadOnlyList<Part> unlikely = [.. Names(KeyOf(folder)).Select(Part.Named), Part.Named("\u0001.\u0001")];
        return Meet(CoversContents ? [.. Parts, Part.Any] : Parts, unlikely);
    }

    /// <summary>Whether anything it stands for can be inside <paramref name="folderKey"/> (a key).</summary>
    internal bool IsWithin(string folderKey)
    {
        if (IsLiteral) return Key == folderKey || IsInside(Key, folderKey);
        return Meet(Parts, [.. Names(folderKey).Select(Part.Named), Part.Any]);
    }

    internal static bool IsInside(string path, string folder) =>
        path != folder && path.StartsWith(folder.EndsWith('/') ? folder : folder + "/", StringComparison.Ordinal);

    /// <summary>Whether some path fits both. Worked out from the ends, so a glob with several <c>**</c> costs no more than
    /// others.</summary>
    private static bool Meet(IReadOnlyList<Part> a, IReadOnlyList<Part> b)
    {
        var can = new bool[a.Count + 1, b.Count + 1];
        for (var i = a.Count; i >= 0; i--)
        {
            for (var j = b.Count; j >= 0; j--)
            {
                if (i == a.Count && j == b.Count) can[i, j] = true;
                else if (i < a.Count && a[i].Kind == PartKind.AnyDepth) can[i, j] = can[i + 1, j] || (j < b.Count && can[i, j + 1]);
                else if (j < b.Count && b[j].Kind == PartKind.AnyDepth) can[i, j] = can[i, j + 1] || (i < a.Count && can[i + 1, j]);
                else if (i < a.Count && j < b.Count) can[i, j] = can[i + 1, j + 1] && SameName(a[i], b[j]);
            }
        }
        return can[0, 0];
    }

    private static bool SameName(Part a, Part b) => (a.Kind, b.Kind) switch
    {
        (PartKind.Name, PartKind.Name) => a.Text == b.Text,
        (PartKind.Wild, PartKind.Name) => Fits(a.Text, true, b.Text, false),
        (PartKind.Name, PartKind.Wild) => Fits(a.Text, false, b.Text, true),
        (PartKind.Wild, PartKind.Wild) => Fits(a.Text, true, b.Text, true),
        _ => true,
    };

    /// <summary>Whether some name fits both; <c>*</c> and <c>?</c> are wildcards only where the flag says so.</summary>
    private static bool Fits(string a, bool wildA, string b, bool wildB)
    {
        var can = new bool[a.Length + 1, b.Length + 1];
        for (var i = a.Length; i >= 0; i--)
        {
            for (var j = b.Length; j >= 0; j--)
            {
                if (i == a.Length && j == b.Length) can[i, j] = true;
                else if (i < a.Length && wildA && a[i] == '*') can[i, j] = can[i + 1, j] || (j < b.Length && can[i, j + 1]);
                else if (j < b.Length && wildB && b[j] == '*') can[i, j] = can[i, j + 1] || (i < a.Length && can[i + 1, j]);
                else if (i < a.Length && j < b.Length)
                {
                    var same = a[i] == b[j] || (wildA && a[i] == '?') || (wildB && b[j] == '?');
                    can[i, j] = same && can[i + 1, j + 1];
                }
            }
        }
        return can[0, 0];
    }

    // MARK: Paths

    /// <summary>An absolute path in the form claims are compared in: "c:/users/me/app/src/a.ts", "/home/me/app".</summary>
    internal static string KeyOf(string path) => Folded(Resolved(path));

    private static string Folded(string text) => text.Normalize(NormalizationForm.FormC).ToLowerInvariant();

    private static List<string> Names(string key) => key.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();

    /// <summary>What comes before the first name of a key: "/" for a POSIX path, "//" for a share, nothing for a drive
    /// (its letter is the first name).</summary>
    private static string RootOf(string resolved) =>
        resolved.StartsWith("//", StringComparison.Ordinal) ? "//" : resolved.StartsWith('/') ? "/" : "";

    /// <summary><paramref name="path"/> absolute, "." and ".." taken out, with forward slashes.</summary>
    internal static string Resolved(string path)
    {
        var full = path;
        if (!FileEdits.IsWindowsRooted(full) && !full.StartsWith('/'))
        {
            try
            {
                full = Path.GetFullPath(full);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Kept as given.
            }
        }
        full = FileEdits.Normalize(full).Replace('\\', '/');
        return full.Length > 1 && full.EndsWith('/') && !full.EndsWith(":/", StringComparison.Ordinal) ? full.TrimEnd('/') : full;
    }

    /// <summary><paramref name="path"/> as messages name it.</summary>
    internal static string Display(string path, string? workspace) => FileEdits.DisplayPath(path, workspace);

    private static char Separator(string path) =>
        FileEdits.IsWindowsRooted(path) || (!path.StartsWith('/') && path.Contains('\\')) ? '\\' : '/';

    /// <summary>The working tree a folder belongs to: the nearest folder upwards with a <c>.git</c>, else the folder itself.</summary>
    internal static string TreeKey(string folder)
    {
        var start = Resolved(folder);
        var current = start;
        for (var guard = 0; guard < 256; guard++)
        {
            var dotGit = current.TrimEnd('/') + "/.git";
            if (Directory.Exists(dotGit) || File.Exists(dotGit)) return Folded(current);
            var trimmed = current.TrimEnd('/');
            var cut = trimmed.LastIndexOf('/');
            if (cut <= 0) break;
            var parent = trimmed[..cut];
            if (parent.EndsWith(':')) parent += "/";
            if (parent == current || parent.Length == 0) break;
            current = parent;
        }
        return Folded(start);
    }

    public bool Equals(ClaimPath? other) =>
        other is not null && Key == other.Key && IsLiteral == other.IsLiteral && CoversContents == other.CoversContents;

    public override bool Equals(object? obj) => Equals(obj as ClaimPath);

    public override int GetHashCode() => HashCode.Combine(Key, IsLiteral, CoversContents);

    public override string ToString() => Shown;
}

/// <summary>Something asked for that another agent has.</summary>
public sealed record ClaimConflict(ClaimPath Asked, ClaimPath Held, Claimant Holder)
{
    /// <summary>The holder isn't at work: it waits for a model server.</summary>
    public bool HolderWaits { get; init; }

    /// <summary>The more exact of the two, for messages: the file, when the other one is a glob or a folder.</summary>
    public ClaimPath File =>
        !Asked.IsLiteral ? (Held.IsLiteral ? Held : Asked)
        : Held.IsLiteral && ClaimPath.IsInside(Held.Key, Asked.Key) ? Held : Asked;

    public RefusedFile Refused => new(File.Shown, Holder.Name) { Key = File.Key };
}

/// <summary>Whether to wait for something another agent has.</summary>
public enum ClaimWaiting
{
    Never,
    /// <summary>Only when this claimant was refused it before, by the same holder: the first answer says no at once, so the
    /// agent can do something else meanwhile.</summary>
    WhenAskedAgain,
    /// <summary>For a task that hasn't begun: it has no slot on a server that anybody could be waiting for.</summary>
    Always,
}

// MARK: - The claims

/// <summary>Which agents are at work, where, and what each may change alone. Thread-safe; one per app, shared by every chat.</summary>
public sealed class WorkspaceClaims
{
    /// <summary>An agent at work, as other agents are told about it.</summary>
    public sealed record AtWork(Claimant Claimant, string Task, bool IsBackground, IReadOnlyList<string> Files);

    private sealed class Entry(Claimant claimant, string tree, bool isBackground, string task)
    {
        public Claimant Claimant { get; } = claimant;
        public string Tree { get; } = tree;
        public bool IsBackground { get; } = isBackground;
        public string Task { get; } = task;
        public List<ClaimPath> Held { get; } = [];
        /// <summary>It waits for a model server (<see cref="WaitsForServer"/>).</summary>
        public bool Waits { get; set; }
    }

    private readonly record struct Refusal(string Asker, string Holder, string Key);

    /// <summary>One claimant parked in <see cref="TakeAsync"/>, woken by a release, its deadline, or its own cancellation.</summary>
    private sealed class Waiter(string asker, IReadOnlySet<string> holders)
    {
        public string Asker { get; } = asker;
        public IReadOnlySet<string> Holders { get; } = holders;
        public TaskCompletionSource Woken { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Lock _lock = new();
    /// <summary>In the order they started.</summary>
    private readonly List<Entry> _entries = [];
    private readonly HashSet<Refusal> _refusals = [];
    private readonly List<Waiter> _waiters = [];
    /// <summary>The files agents had when they ended, and the last one that had each, by the file's key (see
    /// <see cref="LastHolder"/>).</summary>
    private readonly Dictionary<string, Claimant> _past = new(StringComparer.Ordinal);
    /// <summary>How many of those are remembered; past this it starts again.</summary>
    private const int PastLimit = 5_000;
    /// <summary>The longest one call waits for a file.</summary>
    public static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(45);
    private readonly TimeSpan _patience;

    public WorkspaceClaims() : this(LongestWait) { }

    /// <summary>(A test waits less.)</summary>
    public WorkspaceClaims(TimeSpan patience) => _patience = patience;

    // MARK: Agents

    /// <summary><paramref name="claimant"/> starts to work in <paramref name="workspace"/>. Whoever calls this calls
    /// <see cref="End"/> when it is over, however it ends.</summary>
    public void Begin(Claimant claimant, string workspace, bool background = false, string task = "")
    {
        var tree = ClaimPath.TreeKey(workspace);
        lock (_lock)
        {
            if (_entries.Any(e => e.Claimant.Id == claimant.Id)) return;
            _entries.Add(new Entry(claimant, tree, background, task));
        }
    }

    /// <summary><paramref name="claimant"/> is done: everything it had is free again. Doing it twice is harmless.</summary>
    public void End(Claimant claimant)
    {
        List<Waiter> wake;
        lock (_lock)
        {
            var index = _entries.FindIndex(e => e.Claimant.Id == claimant.Id);
            if (index < 0) return;
            var entry = _entries[index];
            _entries.RemoveAt(index);
            _refusals.RemoveWhere(r => r.Asker == claimant.Id || r.Holder == claimant.Id);
            if (_past.Count > PastLimit) _past.Clear();
            foreach (var path in entry.Held.Where(p => p.IsLiteral && !p.CoversContents)) _past[path.Key] = entry.Claimant;
            wake = [.. _waiters];
        }
        foreach (var waiter in wake) waiter.Woken.TrySetResult();
    }

    /// <summary>Say that <paramref name="claimant"/> waits for a model server, or that it has one now. While it waits, no agent
    /// at work waits for a file it has: that can take an hour, and the one that asks may sit on the very slot it is waiting
    /// for.</summary>
    public void WaitsForServer(Claimant claimant, bool waits)
    {
        List<Waiter> wake = [];
        lock (_lock)
        {
            if (_entries.FirstOrDefault(e => e.Claimant.Id == claimant.Id) is not { } entry) return;
            entry.Waits = waits;
            // Those who were waiting already look again.
            if (waits) wake = _waiters.Where(w => w.Holders.Contains(claimant.Id)).ToList();
        }
        foreach (var waiter in wake) waiter.Woken.TrySetResult();
    }

    /// <summary>The last subagent that had this file and is done since; null when none had it.</summary>
    public Claimant? LastHolder(string path)
    {
        var key = ClaimPath.KeyOf(path);
        lock (_lock) return _past.GetValueOrDefault(key);
    }

    /// <summary>Every agent at work, in the order they started.</summary>
    public IReadOnlyList<AtWork> Working
    {
        get
        {
            lock (_lock) return _entries.Select(Described).ToList();
        }
    }

    /// <summary>The other subagents of the same chat.</summary>
    public IReadOnlyList<AtWork> Others(Claimant claimant)
    {
        lock (_lock)
            return _entries.Where(e => e.Claimant.Id != claimant.Id && e.Claimant.IsSubagent && e.Claimant.Chat == claimant.Chat)
                .Select(Described).ToList();
    }

    private static AtWork Described(Entry entry) => new(entry.Claimant, entry.Task, entry.IsBackground, entry.Held.Select(p => p.Shown).ToList());

    /// <summary>Who else is at work in the working tree that <paramref name="folder"/> belongs to: subagents, and for a subagent
    /// also the chats' own agents — except the one that is waiting for it. Nobody when there is no such folder (yet).</summary>
    public IReadOnlyList<Claimant> OthersWorkingIn(Claimant claimant, string folder)
    {
        if (!Directory.Exists(folder)) return [];
        var tree = ClaimPath.TreeKey(folder);
        lock (_lock)
        {
            var runsBeside = _entries.FirstOrDefault(e => e.Claimant.Id == claimant.Id)?.IsBackground ?? false;
            return _entries.Where(entry =>
            {
                if (entry.Claimant.Id == claimant.Id) return false;
                if (!entry.Claimant.IsSubagent && !(claimant.IsSubagent && (entry.Claimant.Chat != claimant.Chat || runsBeside))) return false;
                return entry.Tree == tree || entry.Held.Any(p => p.IsWithin(tree));
            }).Select(e => e.Claimant).ToList();
        }
    }

    // MARK: Files

    /// <summary>What of <paramref name="paths"/> others have now.</summary>
    public IReadOnlyList<ClaimConflict> Conflicts(IReadOnlyList<ClaimPath> paths, Claimant claimant)
    {
        if (paths.Count == 0) return [];
        lock (_lock) return ConflictsLocked(paths, claimant);
    }

    /// <summary>Take <paramref name="paths"/>, all or none; what stands in the way (nothing = they are its own now). A chat's
    /// own agent, and a subagent that has ended, only find out whether they are free.</summary>
    public IReadOnlyList<ClaimConflict> TakeNow(IReadOnlyList<ClaimPath> paths, Claimant claimant)
    {
        if (paths.Count == 0) return [];
        lock (_lock)
        {
            var conflicts = ConflictsLocked(paths, claimant);
            if (conflicts.Count == 0) HoldLocked(paths, claimant);
            return conflicts;
        }
    }

    /// <summary>Like <see cref="TakeNow"/>, waiting a bounded while for what another agent has: until it is free, the time is
    /// up, or <paramref name="cancellationToken"/> is cancelled. Two agents that would wait for each other don't.</summary>
    public async Task<IReadOnlyList<ClaimConflict>> TakeAsync(IReadOnlyList<ClaimPath> paths, Claimant claimant,
                                                              ClaimWaiting waiting = ClaimWaiting.WhenAskedAgain,
                                                              CancellationToken cancellationToken = default)
    {
        if (paths.Count == 0) return [];
        var deadline = DateTimeOffset.UtcNow + _patience;
        while (true)
        {
            Waiter? waiter = null;
            TimeSpan left;
            lock (_lock)
            {
                var conflicts = ConflictsLocked(paths, claimant);
                if (conflicts.Count == 0)
                {
                    HoldLocked(paths, claimant);
                    return [];
                }
                var asked = conflicts.Select(c => new Refusal(claimant.Id, c.Holder.Id, c.Asked.Key)).ToList();
                var mayWait = waiting switch
                {
                    ClaimWaiting.Never => false,
                    ClaimWaiting.WhenAskedAgain => asked.Any(_refusals.Contains) && !conflicts.Any(c => c.HolderWaits),
                    _ => true,
                };
                var holders = conflicts.Select(c => c.Holder.Id).ToHashSet(StringComparer.Ordinal);
                left = deadline - DateTimeOffset.UtcNow;
                if (!mayWait || left <= TimeSpan.Zero || cancellationToken.IsCancellationRequested || IsWaitedForLocked(claimant.Id, holders))
                {
                    _refusals.UnionWith(asked);
                    return conflicts;
                }
                waiter = new Waiter(claimant.Id, holders);
                _waiters.Add(waiter);
            }
            try
            {
                await waiter.Woken.Task.WaitAsync(left, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Looked at once more: the time is up then.
            }
            catch (OperationCanceledException)
            {
                // Looked at once more: it is refused then.
            }
            finally
            {
                lock (_lock) _waiters.Remove(waiter);
            }
        }
    }

    /// <summary>How many calls are waiting for a file (for tests).</summary>
    internal int WaitingCount
    {
        get
        {
            lock (_lock) return _waiters.Count;
        }
    }

    private List<ClaimConflict> ConflictsLocked(IReadOnlyList<ClaimPath> paths, Claimant claimant)
    {
        var found = new List<ClaimConflict>();
        foreach (var path in paths)
        {
            foreach (var entry in _entries)
            {
                if (entry.Claimant.Id == claimant.Id) continue;
                if (entry.Held.FirstOrDefault(h => h.Overlaps(path)) is not { } held) continue;
                found.Add(new ClaimConflict(path, held, entry.Claimant) { HolderWaits = entry.Waits });
                break;
            }
        }
        return found;
    }

    private void HoldLocked(IReadOnlyList<ClaimPath> paths, Claimant claimant)
    {
        if (!claimant.IsSubagent || _entries.FirstOrDefault(e => e.Claimant.Id == claimant.Id) is not { } entry) return;
        foreach (var path in paths)
        {
            if (!entry.Held.Any(h => h.Key == path.Key && h.CoversContents == path.CoversContents)) entry.Held.Add(path);
        }
    }

    /// <summary>Whether one of <paramref name="holders"/> is itself waiting for <paramref name="asker"/>, directly or through
    /// others.</summary>
    private bool IsWaitedForLocked(string asker, IReadOnlySet<string> holders)
    {
        var seen = new HashSet<string>(holders, StringComparer.Ordinal);
        var queue = new Stack<string>(holders);
        while (queue.TryPop(out var next))
        {
            foreach (var waiter in _waiters.Where(w => w.Asker == next))
            {
                if (waiter.Holders.Contains(asker)) return true;
                foreach (var holder in waiter.Holders)
                    if (seen.Add(holder)) queue.Push(holder);
            }
        }
        return false;
    }
}
