namespace Vision.Core;

// MARK: - What subagents changed, and what they had to leave
//
// A subagent's report ends with the files it changed and the ones it was refused because another agent had them, so the main
// agent knows what to look at and what is left for it (Vision for macOS 0.26: "The report says which files were changed or
// refused").

/// <summary>How the main agent is told which files its subagents changed, and which they had to leave.</summary>
public static class SubagentFiles
{
    /// <summary>"a, b, c and 4 more"</summary>
    public static string Listed(IReadOnlyList<string> names, int limit) =>
        string.Join(", ", names.Take(limit)) + (names.Count > limit ? $" and {names.Count - limit} more" : "");

    /// <summary>"Files changed: a.ts, b.ts (new), c.ts (deleted)"; null when there are none.</summary>
    public static string? Changed(IReadOnlyList<FileChange> files, string? workspace)
    {
        if (files.Count == 0) return null;
        var names = files.Select(file =>
        {
            var path = ClaimPath.Display(file.Path, workspace);
            return file.Kind switch
            {
                FileChangeKind.Created => path + " (new)",
                FileChangeKind.Deleted => path + " (deleted)",
                _ => path,
            };
        }).ToList();
        return "Files changed: " + Listed(names, 40);
    }

    /// <summary>Both lines, as far as there is something to say.</summary>
    public static string Notes(IReadOnlyList<FileChange> changed, IReadOnlyList<RefusedFile> refused, string? workspace)
    {
        var lines = new List<string>();
        if (Changed(changed, workspace) is { } line) lines.Add(line);
        if (refused.Count > 0)
        {
            var names = refused.Select(r => $"{r.Path} (“{r.Holder}” had it)").ToList();
            lines.Add($"Not changed, because another agent had them at the time: {Listed(names, 40)}. See to those yourself.");
        }
        return string.Join("\n", lines);
    }

    /// <summary>The files several changes amount to, each once, in the order they were first touched.</summary>
    public static IReadOnlyList<FileChange> Merged(IEnumerable<IReadOnlyList<FileChange>> lists)
    {
        var merged = new MergedFileChanges();
        foreach (var list in lists) merged.Add(list);
        return merged.All;
    }
}

/// <summary>What a subagent did, over every attempt at its task: whether anything was changed (which a retry must know about),
/// which files, and which it was refused because another agent had them. Thread-safe: a background subagent's is read while it
/// works.</summary>
/// <param name="caller">Told of every change as it is made (<see cref="ToolContext.FilesSoFar"/>): the caller may stop waiting
/// before there is an outcome. Not for a subagent in the background, which outlives the call that started it.</param>
public sealed class SubagentTrace(FilesSoFar? caller = null)
{
    private readonly Lock _lock = new();
    private readonly MergedFileChanges _changes = new();
    private readonly List<RefusedFile> _refusals = [];
    private volatile bool _mutated;

    /// <summary>A call that may change things really ran.</summary>
    public bool Mutated
    {
        get => _mutated;
        set => _mutated = value;
    }

    /// <summary>The files it changed, each once, in the order it first touched them — also when it failed half way.</summary>
    public IReadOnlyList<FileChange> Files
    {
        get
        {
            lock (_lock) return _changes.All;
        }
    }

    /// <summary>The files it was refused and didn't get to change later either, each once, with who had it last.</summary>
    public IReadOnlyList<RefusedFile> Refused
    {
        get
        {
            lock (_lock)
            {
                if (_refusals.Count == 0) return [];
                var changed = _changes.All.Select(f => ClaimPath.KeyOf(f.Path)).ToHashSet(StringComparer.Ordinal);
                return _refusals.Where(r => !changed.Contains(r.Key)).ToList();
            }
        }
    }

    public void Note(IEnumerable<FileChange> files)
    {
        var list = files as IReadOnlyList<FileChange> ?? files.ToList();
        if (list.Count == 0) return;
        lock (_lock) _changes.Add(list);
        caller?.Note(list);
    }

    public void NoteRefused(IReadOnlyList<RefusedFile> files)
    {
        if (files.Count == 0) return;
        lock (_lock)
        {
            foreach (var file in files)
            {
                var known = _refusals.FindIndex(r => r.Key == file.Key);
                if (known >= 0) _refusals[known] = file;
                else _refusals.Add(file);
            }
        }
    }
}

/// <summary>The files one run has read or written: writing a whole file over one a finished subagent worked on is refused
/// until the run has looked at it (see <see cref="ClaimGate.UnseenWork"/>).</summary>
public sealed class SeenFiles
{
    private readonly Lock _lock = new();
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    public void Note(string path)
    {
        var key = ClaimPath.KeyOf(path);
        lock (_lock) _seen.Add(key);
    }

    public bool HasSeen(string path)
    {
        var key = ClaimPath.KeyOf(path);
        lock (_lock) return _seen.Contains(key);
    }
}
