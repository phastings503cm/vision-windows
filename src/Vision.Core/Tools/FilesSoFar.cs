namespace Vision.Core;

// MARK: - The files a long call has changed so far
//
// A subagent works for a long time inside one tool call. What it changed belongs to the chat like the chat's own changes (the
// Changed Files panel, the editor's reload, the turn's checkpoint) — also when it gave up, failed, or was stopped half way, when
// no outcome comes back with a list. So each change is noted as it is made: the agent tool keeps its own list per subagent, and
// passes every change on to the engine's (ToolContext.FilesSoFar), which reads it when it stops waiting for the call. The same
// as Vision for macOS (FilesSoFar and MergedFileChanges in AgentTool.swift).

/// <summary>Changes to files with each file once: where it was first touched, with what the changes to it come to.</summary>
public sealed class MergedFileChanges
{
    private readonly List<FileChange> _all = [];
    private readonly Dictionary<string, int> _places = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The files, each once, in the order they were first touched.</summary>
    public IReadOnlyList<FileChange> All => _all;

    public void Add(IEnumerable<FileChange> changes)
    {
        foreach (var change in changes)
        {
            var path = Key(change.Path);
            if (_places.TryGetValue(path, out var place))
                _all[place] = _all[place] with { Kind = Merged(_all[place].Kind, change.Kind) };
            else
            {
                _places[path] = _all.Count;
                _all.Add(change);
            }
        }
    }

    /// <summary>What a file amounts to after <paramref name="first"/> and then <paramref name="next"/> (the same rules as the
    /// changed-files panel's).</summary>
    internal static FileChangeKind Merged(FileChangeKind first, FileChangeKind next) => (first, next) switch
    {
        (_, FileChangeKind.Deleted) => FileChangeKind.Deleted,
        (FileChangeKind.Created, _) => FileChangeKind.Created,   // new, and edited since
        (FileChangeKind.Deleted, _) => FileChangeKind.Modified,  // deleted and written again: replaced
        _ => FileChangeKind.Modified,
    };

    private static string Key(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd('\\', '/');
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }
}

/// <summary>The files a call that is still running has changed so far, each once (<see cref="ToolContext.FilesSoFar"/>). Safe to
/// note into from several subagents at once.</summary>
public sealed class FilesSoFar
{
    private readonly Lock _lock = new();
    private readonly MergedFileChanges _changes = new();

    public IReadOnlyList<FileChange> All
    {
        get
        {
            lock (_lock) return _changes.All.ToList();
        }
    }

    public void Note(IReadOnlyList<FileChange> files)
    {
        if (files.Count == 0) return;
        lock (_lock) _changes.Add(files);
    }
}
