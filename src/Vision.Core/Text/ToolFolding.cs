namespace Vision.Core;

// MARK: - Folding finished tool calls (Vision for macOS 0.22)
//
// A long agent run reads as its prose, not as a wall of near-identical cards: a run of finished tool calls between two
// messages folds into one quiet line, "Used 9 tools · Read ×4 · Edit ×3 · Run ×2", that opens to the cards. The call still
// running, a failed one, a skill and one that captured pictures stay on their own.

public static class ToolFolding
{
    /// <summary>The fewest finished calls in a row that fold into one line (two stay as they are: folding saves nothing).</summary>
    public const int MinimumRun = 3;

    /// <summary>The runs that fold, as (first index, count): each a stretch of at least <see cref="MinimumRun"/> foldable
    /// rows in a row. Anything that is not foldable (a message, a plan, a running or failed call) ends a run.</summary>
    public static List<(int Start, int Count)> Runs(IReadOnlyList<bool> foldable)
    {
        var runs = new List<(int, int)>();
        var start = -1;
        for (var i = 0; i <= foldable.Count; i++)
        {
            if (i < foldable.Count && foldable[i])
            {
                if (start < 0) start = i;
                continue;
            }
            if (start >= 0 && i - start >= MinimumRun) runs.Add((start, i - start));
            start = -1;
        }
        return runs;
    }

    /// <summary>"Used 9 tools · Read ×4 · Edit ×3 · Run ×2": the calls' labels counted, the commonest first (ties in the
    /// order they first ran).</summary>
    public static string Summary(IEnumerable<string> labels)
    {
        var order = new List<string>();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var label in labels)
        {
            if (!counts.TryGetValue(label, out var count)) order.Add(label);
            counts[label] = count + 1;
        }
        var total = counts.Values.Sum();
        var parts = order
            .Select((label, index) => (label, index))
            .OrderByDescending(p => counts[p.label])
            .ThenBy(p => p.index)
            .Select(p => counts[p.label] > 1 ? $"{p.label} ×{counts[p.label]}" : p.label);
        return string.Join(" · ", parts.Prepend($"Used {total} tool{(total == 1 ? "" : "s")}"));
    }
}
