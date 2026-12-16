namespace Vision.Core;

// MARK: - The changed-files panel: every file the agent created, edited or deleted
//
// Vision for macOS works the files out from the tool calls (ChatMeta.swift / FileEdits.swift). Windows already records them
// exactly, turn by turn, in its checkpoints (see TurnRecorder): each turn's record lists the files it changed with their content
// before and after and the lines added and removed. A shell command's changes are the files it names (ShellTargets, the Mac's
// reading) and, in a git repository, its tracked files' changes; Claude Code's are what its permission questions and tool
// results say (ClaudeCodeCheckpoints). So the panel is the chat's checkpoints added up — for the latest prompt's turn or for the
// whole chat — and a row's diff runs from what the file held before the first of those turns to what the last one left.
//
// A rewind is the person's doing, not the agent's: rewinds are never rows, and a turn that was rewound is left out (its changes
// were put back) — unless its rewind was rewound in turn.

/// <summary>Which turns the panel adds up.</summary>
public enum ChangedFilesScope { LatestPrompt, WholeChat }

/// <summary>One row of the changed-files panel: a file and everything done to it in the chosen span.</summary>
/// <param name="Change">What the span did to it overall: created (and maybe edited since), edited, or deleted.</param>
/// <param name="Added">Lines added, summed over the turns (0 for a binary file).</param>
/// <param name="Removed">Lines removed, summed over the turns.</param>
/// <param name="Turns">How many turns touched it.</param>
/// <param name="LastAt">When the last of them ended (or, for the running turn, now).</param>
/// <param name="Before">Hash of what it held before the first turn (null: it didn't exist).</param>
/// <param name="After">Hash of what the last turn left (null: deleted).</param>
/// <param name="Skipped">Why its content wasn't kept, when it wasn't (too large, unreadable): no diff then.</param>
/// <param name="Late">The last change came after its turn had ended: what is on disk now stands for what it left.</param>
/// <param name="Live">The last change is the running turn's (<see cref="TurnCheckpoint.Running"/>): what is on disk now is what it
/// left so far — <paramref name="After"/> names no kept object.</param>
/// <param name="Counted">Some turn counted its lines; false when none could (what it held before wasn't kept).</param>
public sealed record ChangedFile(string Path, CheckpointChange Change, int Added, int Removed, bool Binary, int Turns,
                                 DateTimeOffset LastAt, string? Before, string? After, string? Skipped = null, bool Late = false,
                                 bool Live = false, bool Counted = true)
{
    /// <summary>"+12 −3", "binary", or nothing when the lines weren't counted.</summary>
    public string Counts => Binary ? "binary" : Counted ? $"+{Added} −{Removed}" : "";

    /// <summary>"A", "M" or "D" — the badge.</summary>
    public string Letter => Change switch { CheckpointChange.Created => "A", CheckpointChange.Deleted => "D", _ => "M" };

    /// <summary>"Created", "Edited" or "Deleted".</summary>
    public string Label => Change switch { CheckpointChange.Created => "Created", CheckpointChange.Deleted => "Deleted", _ => "Edited" };

    /// <summary>The row as one checkpoint file spanning its turns, for <see cref="CheckpointRewind.Diff"/>.</summary>
    public CheckpointFile AsCheckpointFile() =>
        new() { Path = Path, Before = Before, After = After, Skipped = Skipped, Binary = Binary, Added = Added, Removed = Removed, Late = Late ? true : null };
}

public static class ChangedFiles
{
    /// <summary>A chat's turns that changed files: the ones saved and, while a turn runs, that turn measured as it is now (see
    /// <see cref="TurnRecorder.Measure"/>). Reads records and files: call it off the UI thread.</summary>
    public static IReadOnlyList<TurnCheckpoint> Turns(CheckpointStore store, string chatId, TurnRecorder? running = null)
    {
        var turns = store.List(chatId).ToList();
        // Read after the records: a turn that has ended by now is either among them or about to be (its own refresh follows), so
        // it never counts twice.
        if (running is { IsFinished: false } && running.Measure() is { Changed.Count: > 0 } live) turns.Add(live);
        return turns;
    }

    /// <summary>The panel's rows for a chat: <see cref="Turns"/>, in <paramref name="scope"/>, added up.</summary>
    public static IReadOnlyList<ChangedFile> For(CheckpointStore store, string chatId, TurnRecorder? running, ChangedFilesScope scope,
                                                 string? latestPromptId, DateTimeOffset? latestPromptAt) =>
        Summarize(InScope(Turns(store, chatId, running), scope, latestPromptId, latestPromptAt));

    /// <summary>The agent's turns <paramref name="scope"/> covers. The latest prompt's are its own turn (a turn's id is its prompt's)
    /// and the harness's own turns ("auto-…") that began after it was sent; the whole chat's are all of them. Rewinds are the
    /// person's doing and never count, and a turn that was rewound is left out — its changes were put back — unless the rewind was
    /// rewound in turn.</summary>
    public static IReadOnlyList<TurnCheckpoint> InScope(IEnumerable<TurnCheckpoint> turns, ChangedFilesScope scope,
                                                        string? latestPromptId, DateTimeOffset? latestPromptAt)
    {
        var all = turns.ToList();
        var rewinds = all.Where(IsRewind).ToList();
        var agents = all.Where(t => !IsRewind(t) && !StillRewound(t, rewinds)).ToList();
        if (scope == ChangedFilesScope.WholeChat) return agents;
        if (latestPromptId is null && latestPromptAt is null) return [];
        // (A second's slack: a record keeps its times to the whole second.)
        return agents.Where(t => t.Id == latestPromptId
                                 || (latestPromptAt is { } at && IsAutomatic(t) && t.StartedAt >= at.AddSeconds(-1))).ToList();
    }

    /// <summary>A rewind, recorded as a turn of its own.</summary>
    public static bool IsRewind(TurnCheckpoint turn) => turn.Id.StartsWith("rewind-", StringComparison.Ordinal);

    /// <summary>A turn the harness started by itself (background agents finished).</summary>
    private static bool IsAutomatic(TurnCheckpoint turn) => turn.Id.StartsWith("auto-", StringComparison.Ordinal);

    /// <summary>The turn was rewound and its rewind still stands: the rewind recorded when it was marked rewound (within a couple
    /// of seconds: records keep whole seconds) wasn't itself rewound since. Without the rewind's record (it changed nothing, or was
    /// pruned), the mark stands.</summary>
    private static bool StillRewound(TurnCheckpoint turn, IReadOnlyList<TurnCheckpoint> rewinds)
    {
        if (turn.RewoundAt is not { } at) return false;
        var rewind = rewinds.Where(r => Math.Abs((r.StartedAt - at).TotalSeconds) <= 2).MinBy(r => Math.Abs((r.StartedAt - at).TotalSeconds));
        return rewind?.RewoundAt is null || rewind.RewoundAt < at;
    }

    /// <summary>One row per file, the most recently touched first. Turns may come in any order; they are added up oldest first.</summary>
    public static IReadOnlyList<ChangedFile> Summarize(IEnumerable<TurnCheckpoint> turns)
    {
        var rows = new Dictionary<string, ChangedFile>(TurnRecorder.PathComparer);
        foreach (var turn in turns.OrderBy(t => t.StartedAt))
        {
            foreach (var file in turn.Changed)
            {
                if (!rows.TryGetValue(file.Path, out var row))
                {
                    rows[file.Path] = new ChangedFile(file.Path, file.Change, file.Added, file.Removed, file.Binary, 1, turn.UpdatedAt,
                        file.Before, file.After, file.Skipped, file.IsLate, turn.Running, file.Counted);
                    continue;
                }
                rows[file.Path] = row with
                {
                    Change = Merged(row.Change, file.Change),
                    Added = row.Added + file.Added,
                    Removed = row.Removed + file.Removed,
                    Binary = row.Binary || file.Binary,
                    Turns = row.Turns + 1,
                    LastAt = turn.UpdatedAt > row.LastAt ? turn.UpdatedAt : row.LastAt,
                    After = file.After,
                    Skipped = file.Skipped ?? row.Skipped,
                    Late = file.IsLate,
                    Live = turn.Running,
                    Counted = row.Counted || file.Counted,
                };
            }
        }
        return rows.Values.OrderByDescending(r => r.LastAt).ThenBy(r => r.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>What a file amounts to after <paramref name="first"/> and then <paramref name="next"/> (the Mac's rule).</summary>
    public static CheckpointChange Merged(CheckpointChange first, CheckpointChange next) => (first, next) switch
    {
        (_, CheckpointChange.Deleted) => CheckpointChange.Deleted,
        (CheckpointChange.Created, _) => CheckpointChange.Created, // new in this span, edited since
        _ => CheckpointChange.Modified,                            // edited; or deleted and written again: replaced
    };

    /// <summary>"4 files · +120 −35" — the panel's totals line (binary files, and files whose lines weren't counted, count as files,
    /// not lines).</summary>
    public static string Totals(IReadOnlyList<ChangedFile> rows)
    {
        var text = $"{rows.Count} file{(rows.Count == 1 ? "" : "s")}";
        var counted = rows.Where(r => !r.Binary && r.Counted).ToList();
        if (counted.Count > 0) text += $" · +{counted.Sum(r => r.Added)} −{counted.Sum(r => r.Removed)}";
        return text;
    }

    /// <summary>What the panel says when there is nothing to list.</summary>
    public static string Empty(ChangedFilesScope scope, bool hasChat) =>
        !hasChat ? "No chat open."
        : scope == ChangedFilesScope.LatestPrompt ? "The latest prompt hasn't changed any files."
        : "No files changed in this chat yet.";

    /// <summary>The empty panel's second line: what shows up here.</summary>
    public const string Explanation =
        "Files the agent writes, edits or deletes appear here — with its file tools, with commands that name the file, and with any " +
        "command in a git repository.";

    /// <summary>The row's unified diff across its turns, or a sentence saying why there is none. A row the running turn changed
    /// last is compared with what the file holds now.</summary>
    public static string Diff(CheckpointStore store, ChangedFile row, string? root = null) =>
        CheckpointRewind.Diff(store, row.AsCheckpointFile(), root, current: row.Live);
}
