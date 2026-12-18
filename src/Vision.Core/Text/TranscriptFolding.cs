namespace Vision.Core;

// MARK: - Runs of tool calls folded into one line
//
// Vision for macOS 0.23 (TranscriptLayout in ChatView.swift). How the transcript lays its rows out: every run of finished tool
// calls folds into one quiet line ("Ran 2 commands, edited a file ›") that opens to the calls; a call still running is not drawn
// (the working line under the transcript names it) and doesn't break the run it sits in — when it finishes it joins the same
// line; a skill and a call that captured pictures stand on their own (they have something to show); messages break runs. Rows
// of one run of work sit closer together than the turns of the conversation. A pure function of the rows, so every rule is
// unit-tested; the app projects its transcript window through it (ToolRunFolder).

/// <summary>How the transcript folds runs of tool calls into one line, and the space between its rows.</summary>
public static class TranscriptFolding
{
    /// <summary>The fewest finished tool calls in a row that fold into one line: one. Even a single call reads as a line of prose
    /// ("Ran a command ›"), not a box.</summary>
    public const int MinimumGroup = 1;
    /// <summary>The space between two tool rows of the same run of work.</summary>
    public const double ToolGap = 4;
    /// <summary>The space between the turns of the conversation.</summary>
    public const double RowGap = 18;
    /// <summary>A folded line is known by its first call: "tools-" + that call's id.</summary>
    public const string GroupPrefix = "tools-";

    /// <summary>How a row takes part in folding.</summary>
    public enum Fold
    {
        /// <summary>Not a tool call (a message, a to-do list, a note): it breaks a run.</summary>
        Row,
        /// <summary>A tool call that stands on its own (a skill, a call with pictures): it breaks a run, but sits close to tool rows.</summary>
        Tool,
        /// <summary>A finished tool call, worked or not: it folds into the run it is in.</summary>
        Folds,
        /// <summary>A call still running: not drawn, and it doesn't break the run it sits in.</summary>
        InFlight,
    }

    /// <summary>One row of the folded transcript: a row as it is, or a run of finished tool calls shown as one line.</summary>
    /// <param name="Id">The row's id, or the line's ("tools-" + its first call's id).</param>
    /// <param name="Row">The row itself; null for a folded line.</param>
    /// <param name="Group">The calls a folded line holds, in order; null for a row.</param>
    /// <param name="Gap">The space above the row: <see cref="ToolGap"/> between two tool rows, <see cref="RowGap"/> otherwise, 0
    /// for the first.</param>
    /// <param name="IsTool">A tool row: a folded line, or a tool call standing on its own.</param>
    public sealed record Item<T>(string Id, T? Row, IReadOnlyList<T>? Group, double Gap, bool IsTool) where T : class
    {
        public bool IsGroup => Group is not null;
    }

    /// <summary>The folded rows of <paramref name="rows"/>. <paramref name="keepOut"/>: tool calls whose card the user opened on its
    /// own, which stay on their own rather than fold into a run under the reader.</summary>
    public static IReadOnlyList<Item<T>> Items<T>(IEnumerable<T> rows, Func<T, Fold> fold, Func<T, string> id,
                                                 Func<T, bool>? keepOut = null) where T : class
    {
        var items = new List<Item<T>>();
        var run = new List<T>();
        var previousIsTool = false;

        void Append(string itemId, T? row, IReadOnlyList<T>? group, bool isTool)
        {
            var gap = items.Count == 0 ? 0 : isTool && previousIsTool ? ToolGap : RowGap;
            items.Add(new Item<T>(itemId, row, group, gap, isTool));
            previousIsTool = isTool;
        }

        void Flush()
        {
            if (run.Count == 0) return;
            if (run.Count >= MinimumGroup)
            {
                // Known by its first call: the line keeps its place (and whether it is open) as more calls join it.
                Append(GroupPrefix + id(run[0]), null, run.ToList(), isTool: true);
            }
            else
            {
                foreach (var row in run) Append(id(row), row, null, isTool: true);
            }
            run.Clear();
        }

        foreach (var row in rows)
        {
            var kind = fold(row);
            if (kind == Fold.Folds && keepOut?.Invoke(row) != true)
            {
                run.Add(row);
            }
            else if (kind == Fold.InFlight)
            {
                continue;
            }
            else
            {
                Flush();
                Append(id(row), row, null, isTool: kind is Fold.Tool or Fold.Folds);
            }
        }
        Flush();
        return items;
    }

    /// <summary>A row that takes part in a run for paging: a finished call that folds, or one still running inside the run. A
    /// window never starts between two of them (the line would be cut in two, and change its identity when the page above came
    /// in).</summary>
    public static bool InRun(Fold fold) => fold is Fold.Folds or Fold.InFlight;
}
