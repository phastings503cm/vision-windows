namespace Vision.Core;

// MARK: - Pages that count folded lines (Vision for macOS 0.23, TranscriptWindow.pageStart / canStart)
//
// Every run of finished tool calls folds into one line (TranscriptFolding), so a page of 50 rows could be a handful of lines —
// less than a screenful. With runs to fold (the window was given `inRun`), a page counts lines: it reaches back until it holds
// a page of lines, or MaxPageEntries rows however few lines they make, and then on back to where a window can start — never
// inside a run (the line would be cut in two, and change its identity when the page above came in), and never at a row that
// moves (a to-do list, a message still waiting for the agent) — at most BoundarySlack rows further. The cap (MaxRows) counts
// lines too, and the oldest rows let go leave the window starting where a window can start. Without `inRun` every row is a
// line and every rule is the one the window always had.

public sealed partial class TranscriptWindow<T>
{
    private readonly Func<T, bool>? _inRun;
    private readonly Func<T, bool>? _fixedStart;

    /// <summary>The lines the window shows: each run of tool calls counts once (every row is a line when nothing folds).</summary>
    public int Lines => CountLines(Items, _inRun);

    /// <summary>Whether a window can start at the source's row <paramref name="index"/>.</summary>
    public bool CanStart(int index) => CanStart(_source, index, _inRun, _fixedStart);

    /// <summary>Where the page that ends just before <paramref name="end"/> starts.</summary>
    public int PageStart(int end) =>
        PageStart(_source, end, _pageSize, _inRun, _fixedStart);

    // MARK: The rules, on any list of rows

    /// <summary>How many lines <paramref name="run"/> rows of one run make: one once they fold.</summary>
    private static int Folded(int run) => run >= TranscriptFolding.MinimumGroup ? 1 : run;

    /// <summary>The lines <paramref name="rows"/> make, each run of tool calls once.</summary>
    public static int CountLines(IEnumerable<T> rows, Func<T, bool>? inRun)
    {
        var lines = 0;
        var run = 0;
        foreach (var row in rows)
        {
            if (inRun?.Invoke(row) == true)
            {
                run++;
                continue;
            }
            lines += Folded(run) + 1;
            run = 0;
        }
        return lines + Folded(run);
    }

    /// <summary>Whether a window can start at <paramref name="index"/>: not inside a run of tool calls that fold into one line,
    /// and not at a row that moves.</summary>
    public static bool CanStart(IReadOnlyList<T> rows, int index, Func<T, bool>? inRun, Func<T, bool>? fixedStart)
    {
        if (index <= 0 || index >= rows.Count) return true;
        var row = rows[index];
        if (fixedStart?.Invoke(row) == true) return false;
        return !(inRun?.Invoke(row) == true && inRun(rows[index - 1]));
    }

    /// <summary>Where the page that ends just before <paramref name="end"/> starts: back from it until the page holds
    /// <paramref name="pageLines"/> lines (or <see cref="TranscriptPaging.MaxPageEntries"/> rows), then on back to where a window
    /// can start (giving up past <see cref="TranscriptPaging.MaxPageEntries"/> + <see cref="TranscriptPaging.BoundarySlack"/>).</summary>
    public static int PageStart(IReadOnlyList<T> rows, int end, int pageLines, Func<T, bool>? inRun, Func<T, bool>? fixedStart) =>
        StartFor(rows, end, pageLines, TranscriptPaging.MaxPageEntries, 0, inRun, fixedStart,
                 giveUpAt: TranscriptPaging.MaxPageEntries + TranscriptPaging.BoundarySlack);

    /// <summary>Back from <paramref name="end"/> (not below <paramref name="floor"/>) until <paramref name="lines"/> lines or
    /// <paramref name="maxEntries"/> rows are covered, then on back to where a window can start — until <paramref name="giveUpAt"/>
    /// rows, or <see cref="TranscriptPaging.BoundarySlack"/> past the point it was full when that is null, where it cuts.</summary>
    private static int StartFor(IReadOnlyList<T> rows, int end, int lines, int maxEntries, int floor,
                                Func<T, bool>? inRun, Func<T, bool>? fixedStart, int? giveUpAt)
    {
        var index = Math.Min(end, rows.Count);
        floor = Math.Clamp(floor, 0, index);
        var count = 0;
        var shown = 0;
        var run = 0;
        int? fullAt = null;
        while (index > floor)
        {
            index--;
            count++;
            if (inRun?.Invoke(rows[index]) == true) run++;
            else
            {
                shown += Folded(run) + 1;
                run = 0;
            }
            if (fullAt is null && (shown + Folded(run) >= lines || count >= maxEntries)) fullAt = count;
            if (fullAt is not { } at) continue;
            if (CanStart(rows, index, inRun, fixedStart) || count >= (giveUpAt ?? at + TranscriptPaging.BoundarySlack)) return index;
        }
        return floor;
    }

    // MARK: The window's own edges

    private bool InRun(int index) => _inRun?.Invoke(_source[index]) == true;

    /// <summary>The start for a window ending at <paramref name="end"/> that holds at most about <paramref name="lines"/> lines, at
    /// a place a window can start (a few rows more rather than a run cut in two), never below <paramref name="floor"/>.</summary>
    private int LinesStart(int end, int lines, int floor) =>
        StartFor(_source, end, Math.Max(lines, 1), int.MaxValue, floor, _inRun, _fixedStart, giveUpAt: null);

    /// <summary>Just past the last row from <paramref name="start"/> that keeps the lines within <paramref name="lines"/>.</summary>
    private int LinesEnd(int start, int lines)
    {
        var shown = 0;
        var run = 0;
        for (var index = start; index < _source.Count; index++)
        {
            if (InRun(index)) run++;
            else
            {
                shown += Folded(run) + 1;
                run = 0;
            }
            if (shown + Folded(run) > lines) return index;
        }
        return _source.Count;
    }

    /// <summary>Where the page that starts at <paramref name="from"/> ends: a page of lines (or <see cref="TranscriptPaging.MaxPageEntries"/>
    /// rows), and on through the run it ends in, within <see cref="TranscriptPaging.BoundarySlack"/> rows.</summary>
    private int PageEnd(int from)
    {
        var shown = 0;
        var run = 0;
        var count = 0;
        int? fullAt = null;
        for (var index = from; index < _source.Count;)
        {
            var inRun = InRun(index);
            if (inRun) run++;
            else
            {
                shown += Folded(run) + 1;
                run = 0;
            }
            index++;
            count++;
            if (fullAt is null && (shown + Folded(run) >= _pageSize || count >= TranscriptPaging.MaxPageEntries)) fullAt = count;
            if (fullAt is not { } at) continue;
            if (index >= _source.Count || !(inRun && InRun(index)) || count >= at + TranscriptPaging.BoundarySlack) return index;
        }
        return _source.Count;
    }

    /// <summary><paramref name="index"/>, or the nearest place before it where a window can start (within
    /// <see cref="TranscriptPaging.BoundarySlack"/> rows; past that, <paramref name="index"/> itself).</summary>
    private int StartAtOrBefore(int index)
    {
        var floor = Math.Max(0, index - TranscriptPaging.BoundarySlack);
        for (var at = index; at >= floor; at--)
        {
            if (CanStart(at)) return at;
        }
        return index;
    }

    /// <summary>A window left starting inside a run (a row between two runs went, and they met) reaches back to where the run
    /// starts.</summary>
    private void RepairStart()
    {
        if (Start <= 0 || Start >= _source.Count || CanStart(Start)) return;
        var target = StartAtOrBefore(Start);
        for (var index = Start - 1; index >= target; index--) Items.Insert(0, _source[index]);
        Start = target;
    }
}
