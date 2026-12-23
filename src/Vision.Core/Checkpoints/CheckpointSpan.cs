using System.Collections.Concurrent;

namespace Vision.Core;

// MARK: - What several turns changed, taken together
//
// A file's change over a span of turns runs from what it held before the first of them touched it to what the last one left:
// one row per file, however often it was edited. Rewinds count as steps of that road but never make a row by themselves, so a
// turn that is rewound cancels out, stays listed where the rewind left a file alone, and counts again once the rewind is itself
// rewound. Reads the store (and the disk): never on the UI thread.

/// <summary>One file's change over a span of turns.</summary>
/// <param name="File">From before the first turn that touched it to after the last (<see cref="CheckpointRewind.Diff"/> shows it).</param>
/// <param name="At">When the last turn that touched it was at work.</param>
/// <param name="Turns">How many turns touched it.</param>
public sealed record SpanChange(CheckpointFile File, DateTimeOffset At, int Turns);

public static class CheckpointSpan
{
    /// <summary>A chat's turns that touched files, oldest first: the saved ones, and <paramref name="running"/> as it stands now.</summary>
    public static IReadOnlyList<TurnCheckpoint> Turns(CheckpointStore store, string chatId, TurnRecorder? running = null)
    {
        var turns = store.Touched(chatId).ToList();
        if (running is not null && turns.All(t => t.Id != running.TurnId))
        {
            running.TakeStock(keep: false);
            var now = running.Snapshot;
            now.UpdatedAt = DateTimeOffset.Now;
            // (What it has made of a file so far isn't in the store before its end: it is what is there now, as with a late one.)
            foreach (var file in now.Files.Where(f => f.After is { } after && !store.Has(after))) file.Late = true;
            if (now.Files.Count > 0) turns.Add(now);
        }
        // (Saved times are whole seconds: a rewind in the same second as its turn comes after it, and one that was rewound itself
        // before the rewind that did it.)
        return turns.OrderBy(t => t.StartedAt.ToUnixTimeSeconds()).ThenBy(t => t.IsRewind).ThenBy(t => t.IsRewind && !t.IsRewound).ToList();
    }

    /// <summary>The turns from the one <paramref name="promptId"/> began (a turn has its prompt's id) to the newest, those the chat
    /// started by itself after it included. A prompt whose turn touched nothing has no record: then only those the chat started by
    /// itself after <paramref name="sentAt"/>.</summary>
    public static IReadOnlyList<TurnCheckpoint> Since(IReadOnlyList<TurnCheckpoint> turns, string promptId, DateTimeOffset sentAt)
    {
        var known = turns.Any(t => t.Id == promptId);
        return (known ? turns.SkipWhile(t => t.Id != promptId)
            : turns.Where(t => (t.Id.StartsWith(TurnCheckpoint.AutoPrefix, StringComparison.Ordinal) || t.IsRewind)
                               && t.StartedAt.ToUnixTimeSeconds() >= sentAt.ToUnixTimeSeconds())).ToList();
    }

    /// <summary>What <paramref name="turns"/> (oldest first) come to, one row per file, the most recently touched first.</summary>
    public static IReadOnlyList<SpanChange> Changes(CheckpointStore store, IReadOnlyList<TurnCheckpoint> turns)
    {
        var rows = new Dictionary<string, Road>(TurnRecorder.PathComparer);
        // A file's steps follow each other as they were made: a background agent of an early turn may have come to it after a later
        // turn had. (In whole seconds, as times are saved; within one, what was changed after its turn comes last.)
        var steps = turns.SelectMany(turn => turn.Changed.Select(file => (Turn: turn, File: file)))
            .OrderBy(s => (s.File.KeptAt ?? (s.File.IsLate ? s.Turn.UpdatedAt : s.Turn.StartedAt)).ToUnixTimeSeconds()).ThenBy(s => s.File.IsLate);
        foreach (var (turn, file) in steps)
        {
            if (!rows.TryGetValue(file.Path, out var road))
            {
                if (turn.IsRewind) continue; // it put back what a turn before this span had done
                rows[file.Path] = road = new Road(file);
            }
            road.Last = file;
            road.Rewound |= turn.IsRewound;
            if (turn.IsRewind) continue;
            road.By = file.By;
            road.At = turn.UpdatedAt;
            road.Turns++;
        }
        return rows.Values.Select(road => Change(store, road)).OfType<SpanChange>().OrderByDescending(c => c.At).ThenBy(c => c.File.Path, TurnRecorder.PathComparer).ToList();
    }

    private sealed class Road(CheckpointFile first)
    {
        public CheckpointFile First { get; } = first;
        public CheckpointFile Last { get; set; } = first;
        public string By { get; set; } = first.By;
        public DateTimeOffset At { get; set; }
        public int Turns { get; set; }
        public bool Rewound { get; set; }
    }

    private static SpanChange? Change(CheckpointStore store, Road road)
    {
        var (first, last) = (road.First, road.Last);
        var file = new CheckpointFile
        {
            Path = first.Path, Before = first.Before, After = last.After, By = road.By, Skipped = first.Skipped ?? last.Skipped, Late = last.Late,
        };
        // What a turn left unknown (it was still at work after its end) is what is there now. And a rewind that found a file back
        // to what it was before the turn, by somebody else's hand, had nothing to record.
        (byte[]? Bytes, string? Hash, string? Skipped) now = default;
        if (last.IsLate || road.Rewound)
        {
            now = TurnRecorder.Look(file.Path);
            if (now.Hash == file.Before && (now.Hash is not null || (first.Skipped is null && now.Skipped is null))) return null;
        }
        if (last.IsLate)
        {
            file.Skipped ??= now.Skipped;
            if (now is { Hash: null, Skipped: null }) (file.After, file.Late) = (null, null); // deleted
        }
        if (file.Unchanged) return null;
        if (ReferenceEquals(first, last) && !last.IsLate && file.Skipped is null)
        {
            (file.Added, file.Removed, file.Binary) = (last.Added, last.Removed, last.Binary);
        }
        else if (!last.IsLate || now.Skipped is null) // (one that can't be read now has nothing to count)
        {
            var key = (file.Before ?? "", (last.IsLate ? now.Hash : file.After) ?? "");
            if (!Counted.TryGetValue(key, out var counts))
            {
                counts = Count(file.Before is { } b ? store.Get(b) : [], last.IsLate ? now.Bytes ?? [] : file.After is { } a ? store.Get(a) : []);
                if (Counted.Count > 5_000) Counted.Clear();
                Counted[key] = counts;
            }
            (file.Added, file.Removed, file.Binary) = counts;
        }
        return new SpanChange(file, road.At, road.Turns);
    }

    /// <summary>Contents never change under their hash: a pair is compared once.</summary>
    private static readonly ConcurrentDictionary<(string Before, string After), (int Added, int Removed, bool Binary)> Counted = new();

    private static (int Added, int Removed, bool Binary) Count(byte[]? before, byte[]? after)
    {
        if (before is null || after is null) return (0, 0, false); // not kept: nothing to count
        if (FileText.Decode(before)?.Text is not { } old || FileText.Decode(after)?.Text is not { } text) return (0, 0, true);
        var (added, removed) = LineDiff.Count(old, text);
        return (added, removed, false);
    }
}
