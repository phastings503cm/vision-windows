namespace Vision.Core;

// MARK: - The Changed Files panel's rows: the turns' checkpoints and the chat's own records, one row per file
//
// Two sources know what a chat changed. Its records (one FileEdit per file on each tool call's row in the log) are there as long
// as the chat is, but tell only what the call said. The checkpoints hold each file as it was before and after, whoever changed
// it: a subagent, a command, Claude Code. So a checkpoint is asked first, for what became of the file, its lines and its diff;
// a file changed and put back, or rewound, isn't listed. The records speak for what no checkpoint knows: turns older than the
// checkpoints that are kept, and work done outside a turn's own.

public static class ChangedFiles
{
    /// <summary>The rows of a whole chat, or with <paramref name="prompt"/> (its id and when it was sent) of what it changed since,
    /// the most recently touched first. <paramref name="told"/> are the chat's records of the same span, oldest first;
    /// <paramref name="running"/> is the turn at work now. Reads the store and the disk: never on the UI thread.</summary>
    public static IReadOnlyList<ChangedFile> Rows(CheckpointStore store, string chatId, TurnRecorder? running, IReadOnlyList<FileEditRecord> told,
                                                  (string Id, DateTimeOffset SentAt)? prompt = null)
    {
        var all = CheckpointSpan.Turns(store, chatId, running);
        var turns = (prompt is { } since ? CheckpointSpan.Since(all, since.Id, since.SentAt) : all).ToList();
        var records = new Dictionary<string, List<FileEditRecord>>(StringComparer.Ordinal);
        foreach (var record in told)
        {
            var path = FileEdits.Resolve(record.Edit.Path, null); // (one spelling of its separators)
            var key = FileEdits.Key(path);
            if (!records.TryGetValue(key, out var list)) records[key] = list = [];
            list.Add(record with { Edit = record.Edit with { Path = path } });
        }

        var known = Known(turns, running?.TurnId);
        // A background agent of an earlier prompt that ended in this one is told of here, and what it did is in that turn's record.
        var earlier = all.Except(turns).Where(t => !t.IsRewind).Select(turn =>
        {
            var copy = turn.Clone();
            copy.Files.RemoveAll(f => !f.IsLate || known.ContainsKey(KeyOf(f.Path)) || !records.ContainsKey(KeyOf(f.Path)));
            return copy;
        }).Where(t => t.Files.Count > 0).ToList();
        if (earlier.Count > 0) known = Known(turns = [.. earlier, .. turns], running?.TurnId);
        // What was changed again after the last turn that has it (by an agent still at work, a chat's task) is what is there now.
        var again = known.Where(k => !k.Value.Last.IsLate && records.GetValueOrDefault(k.Key)?.Any(r => r.At > k.Value.Until) == true).Select(k => new CheckpointFile
        {
            Path = k.Value.Last.Path, Before = k.Value.Last.After, After = k.Value.Last.After, By = k.Value.Last.By, Skipped = k.Value.Last.Skipped, Late = true,
        }).ToList();
        if (again.Count > 0) turns.Add(new TurnCheckpoint { Id = "again", ChatId = chatId, Files = again });

        var rows = new List<ChangedFile>();
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var change in CheckpointSpan.Changes(store, turns))
        {
            var key = KeyOf(change.File.Path);
            if (known.TryGetValue(key, out var span) && listed.Add(key)) rows.Add(Row(change, span, records.GetValueOrDefault(key) ?? []));
        }
        var folders = known.Values.SelectMany(k => FoldersOf(k.Last.Path)).ToHashSet(StringComparer.Ordinal);
        foreach (var (key, list) in records)
        {
            // A file the checkpoints know but don't list came out as it went in: only what was done before them is left to tell.
            var rest = listed.Contains(key) ? [] : known.TryGetValue(key, out var span) ? list.Where(r => r.At < span.From).ToList() : list;
            // (A folder a command names: its files are known one by one.)
            if (rest.Count > 0 && !folders.Contains(key)) rows.AddRange(FileEdits.Summarize(rest, null));
        }
        return rows.OrderByDescending(r => r.LastAt).ThenBy(r => r.Path, StringComparer.Ordinal).ToList();
    }

    private static string KeyOf(string path) => FileEdits.Key(FileEdits.Resolve(path, null));

    private static IEnumerable<string> FoldersOf(string path)
    {
        for (var folder = Path.GetDirectoryName(path); !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder)) yield return KeyOf(folder);
    }

    /// <summary>What a span's checkpoints have of one file: from the start of the first turn that touched it to the end of the last,
    /// they say what became of it, and the records of that time aren't counted a second time.</summary>
    private sealed class Span(DateTimeOffset from, CheckpointFile file)
    {
        public DateTimeOffset From { get; } = from;
        public DateTimeOffset Until { get; set; }
        public CheckpointFile Last { get; set; } = file;
        /// <summary>The last turn that worked on it, a rewind aside; <see cref="AtWork"/>: it still does.</summary>
        public (DateTimeOffset From, DateTimeOffset Until, bool AtWork) Turn { get; set; }
    }

    private static Dictionary<string, Span> Known(IReadOnlyList<TurnCheckpoint> turns, string? running)
    {
        var known = new Dictionary<string, Span>(StringComparer.Ordinal);
        foreach (var turn in turns)
        {
            // (Saved times are whole seconds.)
            var from = DateTimeOffset.FromUnixTimeSeconds(turn.StartedAt.ToUnixTimeSeconds());
            var until = turn.Id == running ? DateTimeOffset.MaxValue : turn.UpdatedAt.AddSeconds(1);
            foreach (var file in turn.Files)
            {
                var key = KeyOf(file.Path);
                if (!known.TryGetValue(key, out var span))
                {
                    if (turn.IsRewind) continue;
                    known[key] = span = new Span(from, file);
                }
                span.Last = file;
                if (until > span.Until) span.Until = until;
                if (!turn.IsRewind) span.Turn = (from, turn.UpdatedAt, turn.Id == running);
            }
        }
        return known;
    }

    private static ChangedFile Row(SpanChange change, Span span, IReadOnlyList<FileEditRecord> records)
    {
        var file = change.File;
        var told = FileEdits.Summarize(records, null).FirstOrDefault();
        var before = FileEdits.Summarize(records.Where(r => r.At < span.From), null).FirstOrDefault();
        // What it held before couldn't be told: whether it was there at all, the call knows better.
        var operation = file is { Before: null, Skipped: not null } && told is not null ? told.Operation : file.Change switch
        {
            CheckpointChange.Created => FileEditOperation.Created,
            CheckpointChange.Deleted => FileEditOperation.Deleted,
            _ => FileEditOperation.Modified,
        };
        if (before is not null) operation = FileEdits.Merged(before.Operation, operation);
        // Lines are counted from the contents; without them (too large to keep) there is what the calls said.
        var counted = file.Skipped is null || file.Added + file.Removed > 0;
        return new ChangedFile(FileEdits.Resolve(file.Path, null), operation,
            file.Binary ? null : counted ? file.Added + (before?.Added ?? 0) : told?.Added,
            file.Binary ? null : counted ? file.Removed + (before?.Removed ?? 0) : told?.Removed,
            Math.Max(told?.Touches ?? 0, change.Turns), told is not null && told.LastAt >= span.Turn.From ? told.LastAt : LastWritten(file.Path, span))
        {
            Recorded = file,
        };
    }

    /// <summary>When a file no call was told to have changed did, as near as can be said: when it was last written, if that was
    /// in the turn.</summary>
    private static DateTimeOffset LastWritten(string path, Span span)
    {
        var (from, until, atWork) = span.Turn;
        try
        {
            var written = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
            if (written >= from && written <= (atWork ? DateTimeOffset.UtcNow : span.Until)) return written.ToLocalTime();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Its turn's time does.
        }
        return (atWork ? from : until).ToLocalTime();
    }
}
