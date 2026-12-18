using System.Collections.ObjectModel;
using Fold = Vision.Core.TranscriptFolding.Fold;

namespace Vision.Core.Tests;

/// <summary>Ported from ChatResponsivenessTests.swift (Transcript layout) and TranscriptWindowTests.swift (pages of folded
/// lines): every run of finished tool calls folds into one line, and a page of the transcript counts those lines and starts only
/// where a window can start.</summary>
public sealed class TranscriptFoldingTests
{
    /// <summary>A transcript row: a message, a tool call (finished, running, failed, a skill, one with pictures), a to-do list, or
    /// a message still waiting for the agent.</summary>
    internal sealed record Row(string Id, string Kind = "message", string Name = "read_file", bool Ok = true)
    {
        public override string ToString() => Id;
    }

    private static Row Message(string id) => new(id);
    private static Row Tool(string id, string name = "read_file", bool ok = true) => new(id, "tool", name, ok);
    private static Row Running(string id) => new(id, "running");
    private static Row Skill(string id) => new(id, "tool", "use_skill");
    private static Row Pictures(string id) => new(id, "pictures");

    /// <summary>The app's rule (ChatView's ToolRunFolder): pictures stand alone, a running call hides, a skill stands alone, any
    /// other finished call folds.</summary>
    internal static Fold FoldOf(Row row) => row.Kind switch
    {
        "pictures" => Fold.Tool,
        "running" => Fold.InFlight,
        "tool" when row.Name == "use_skill" => Fold.Tool,
        "tool" => Fold.Folds,
        _ => Fold.Row,
    };

    private static IReadOnlyList<TranscriptFolding.Item<Row>> Layout(IEnumerable<Row> rows, Func<Row, bool>? keepOut = null) =>
        TranscriptFolding.Items(rows, FoldOf, r => r.Id, keepOut);

    private static string Summary(IEnumerable<Row> calls) =>
        ToolRunSummary.Sentence(calls.Select(c => (c.Name, "x", c.Ok)).ToList());

    // MARK: Folding

    [Fact]
    public void EveryRunOfFinishedToolsFoldsIntoOneLine()
    {
        var items = Layout([Message("m1"), Tool("t1"), Tool("t2", "grep"), Tool("t3"), Message("m2"), Tool("t4")]);
        Assert.Equal(["m1", "tools-t1", "m2", "tools-t4"], items.Select(i => i.Id)); // even a single call is a line, not a card
        Assert.Equal(["t1", "t2", "t3"], items[1].Group!.Select(r => r.Id));
    }

    [Fact]
    public void FailedCallsFoldRunningOnesHideAndSkillsAndPicturesStandAlone()
    {
        var items = Layout([Tool("a"), Tool("bad", ok: false), Running("live"), Tool("c"), Skill("s"), Pictures("pic"), Tool("d")]);
        Assert.Equal(["tools-a", "s", "pic", "tools-d"], items.Select(i => i.Id));
        Assert.Equal(["a", "bad", "c"], items[0].Group!.Select(r => r.Id)); // a call still running doesn't break the line it sits in
    }

    [Fact]
    public void ACardTheUserOpenedStaysOutOfTheRunThatFolds()
    {
        Row[] rows = [Message("m"), Tool("a"), Tool("b"), Tool("c")];
        Assert.Equal(["m", "tools-a", "b", "tools-c"], Layout(rows, r => r.Id == "b").Select(i => i.Id));
        Assert.Equal(["m", "tools-a"], Layout(rows).Select(i => i.Id));
    }

    [Fact]
    public void AGroupKeepsItsIdentityAsCallsJoinIt()
    {
        Assert.Equal("tools-t1", Layout([Message("m"), Tool("t1"), Running("t2")])[^1].Id);
        Assert.Equal("tools-t1", Layout([Message("m"), Tool("t1"), Tool("t2")])[^1].Id);
    }

    [Fact]
    public void ToolRowsOfOneRunSitCloserThanConversationTurns()
    {
        var items = Layout([Message("m1"), Tool("t1"), Skill("s"), Message("m2")]);
        Assert.Equal([0, TranscriptFolding.RowGap, TranscriptFolding.ToolGap, TranscriptFolding.RowGap], items.Select(i => i.Gap));
        Assert.Equal([false, true, true, false], items.Select(i => i.IsTool));
    }

    [Fact]
    public void TheGroupSummaryReadsAsASentence()
    {
        Assert.Equal("Ran 2 commands, read a file, 1 failed",
            Summary([Tool("1", "run_shell_command"), Tool("2", "read_file"), Tool("3", "run_shell_command", ok: false)]));
        Assert.Equal("Read a file", Summary([Tool("1")]));
    }

    // MARK: Pages of folded lines

    private static Func<Row, bool> InRun => r => TranscriptFolding.InRun(FoldOf(r));
    private static Func<Row, bool> FixedStart => r => r.Kind is "todos" or "waiting";

    private static TranscriptWindow<Row> Window(ObservableCollection<Row> rows) =>
        new(rows, inRun: InRun, fixedStart: FixedStart);

    private static List<Row> Messages(int count, string prefix = "m") => Enumerable.Range(0, count).Select(i => Message($"{prefix}{i}")).ToList();

    private static List<Row> Tools(int count, string prefix) => Enumerable.Range(0, count).Select(i => Tool($"{prefix}{i}")).ToList();

    /// <summary>Turns of a prompt, <paramref name="tools"/> finished calls and an answer, <paramref name="turns"/> times.</summary>
    private static List<Row> ToolTurns(int turns, int tools)
    {
        var rows = new List<Row>();
        for (var turn = 0; turn < turns; turn++)
        {
            rows.Add(Message($"u{turn}"));
            rows.AddRange(Tools(tools, $"t{turn}-"));
            rows.Add(Message($"a{turn}"));
        }
        return rows;
    }

    /// <summary>The window's lines are exactly the last lines of the whole chat's layout: no run cut in two, every line known by
    /// the same id.</summary>
    private static void AssertSuffixOfTheWholeLayout(IReadOnlyList<Row> rows, TranscriptWindow<Row> window)
    {
        var whole = Layout(rows).Select(i => i.Id).ToList();
        var shown = Layout(window.Items).Select(i => i.Id).ToList();
        Assert.Equal(whole.Skip(whole.Count - shown.Count), shown);
    }

    [Fact]
    public void APageOfFoldedToolCallsStillCoversAScreenful()
    {
        // 30 calls a turn fold into one line: 50 rows would be about five lines.
        var rows = new ObservableCollection<Row>(ToolTurns(60, tools: 30));
        using var window = Window(rows);
        Assert.True(window.Lines >= TranscriptPaging.PageSize, $"{window.Lines} lines"); // enough lines for a tall screen
        Assert.True(window.Items.Count <= TranscriptPaging.MaxPageEntries + TranscriptPaging.BoundarySlack);
        Assert.True(window.Items.Count > TranscriptPaging.MaxRows); // far more rows than lines, and none let go for it
        Assert.True(window.IsLive);
        AssertSuffixOfTheWholeLayout(rows, window);
    }

    [Fact]
    public void APageNeverGrowsPastItsCapHoweverFewLinesItMakes()
    {
        // One endless run of tool calls: a single folded line, thousands of calls long.
        var rows = new ObservableCollection<Row>([Message("u"), .. Tools(5_000, "t")]);
        using var window = Window(rows);
        Assert.InRange(window.Items.Count, TranscriptPaging.MaxPageEntries, TranscriptPaging.MaxPageEntries + TranscriptPaging.BoundarySlack);
    }

    [Fact]
    public void TheWindowStartsWhereARunOfToolCallsStarts()
    {
        // A page back from the end lands in the middle of a run of 40 calls.
        var rows = new ObservableCollection<Row>([.. Messages(400, "a"), .. Tools(40, "run"), .. Messages(TranscriptPaging.PageSize - 1, "b")]);
        Assert.False(TranscriptWindow<Row>.CanStart(rows, rows.Count - TranscriptPaging.PageSize, InRun, FixedStart)); // the plain cut is mid-run
        using var window = Window(rows);
        Assert.Equal("run0", window.Items[0].Id); // the run comes in whole, as one line known by its first call
        Assert.Equal("tools-run0", Layout(window.Items)[0].Id);
        AssertSuffixOfTheWholeLayout(rows, window);
    }

    [Fact]
    public void TheWindowNeverStartsAtARowThatMoves()
    {
        var list = Messages(400);
        var cut = list.Count - TranscriptPaging.PageSize;
        list[cut] = new Row("todos", "todos");
        list[cut - 1] = new Row("waiting", "waiting");
        var rows = new ObservableCollection<Row>(list);
        Assert.False(TranscriptWindow<Row>.CanStart(rows, cut, InRun, FixedStart));
        Assert.False(TranscriptWindow<Row>.CanStart(rows, cut - 1, InRun, FixedStart));
        using var window = Window(rows);
        Assert.Equal(cut - 2, window.Start);
    }

    [Fact]
    public void AnEarlierPageStartsAtARunBoundaryToo()
    {
        var rows = new ObservableCollection<Row>(ToolTurns(40, tools: 25));
        using var window = Window(rows);
        while (window.LoadEarlier() > 0)
        {
            Assert.True(window.CanStart(window.Start), $"starts at {window.Start}");
            AssertSuffixOfTheWholeLayout(rows, window);
        }
        Assert.Equal(0, window.Start);
        Assert.True(window.IsLive);
    }

    [Fact]
    public void TheCapCountsLinesNotRows()
    {
        var rows = new ObservableCollection<Row>(ToolTurns(200, tools: 30));
        using var window = Window(rows);
        for (var i = 0; i < 8; i++)
        {
            window.LoadEarlier();
            Assert.True(window.Lines <= TranscriptPaging.MaxRows, $"{window.Lines} lines");
            Assert.True(window.CanStart(window.Start));
        }
        // Past the cap, the newest lines let go (the window no longer reaches the end), never more than the cap is shown.
        Assert.False(window.IsLive);
        Assert.True(window.Items.Count > TranscriptPaging.MaxRows); // thousands of calls folded into a few lines
        // Back down: newer pages come in at the bottom, and the oldest go from where a window can start.
        while (window.LoadLater() > 0)
        {
            Assert.True(window.Lines <= TranscriptPaging.MaxRows + TranscriptPaging.PageSize, $"{window.Lines} lines");
            Assert.True(window.CanStart(window.Start));
        }
        Assert.True(window.IsLive);
        AssertSuffixOfTheWholeLayout(rows, window);
    }

    [Fact]
    public void TrimmingTheTopCutsWhereAWindowCanStart()
    {
        var rows = new ObservableCollection<Row>(ToolTurns(3, tools: 5));
        using var window = Window(rows);
        foreach (var row in ToolTurns(400, tools: 7)) rows.Add(row with { Id = "late-" + row.Id });
        Assert.True(window.IsLive);
        Assert.True(window.TrimTop(TranscriptPaging.MaxRows) > 0);
        Assert.True(window.CanStart(window.Start));
        Assert.InRange(window.Lines, TranscriptPaging.MaxRows, TranscriptPaging.MaxRows + 1);
        AssertSuffixOfTheWholeLayout(rows, window);
    }

    [Fact]
    public void AJumpStartsWhereARunStarts()
    {
        var rows = new ObservableCollection<Row>([.. Messages(500, "a"), .. Tools(30, "run"), .. Messages(800, "b")]);
        using var window = Window(rows);
        // The row jumped to sits just after a long run: its context reaches back to the run's start, not into its middle.
        Assert.True(window.ShowAround(535));
        Assert.Equal("run0", window.Items[0].Id);
        Assert.Contains(rows[535], window.Items);
        Assert.True(window.Lines >= TranscriptPaging.PageSize);
    }

    [Fact]
    public void ARowGoingBetweenTwoRunsMovesTheWindowBackToTheJoinedRunsStart()
    {
        var rows = new ObservableCollection<Row>([.. Messages(300, "a"), .. Tools(20, "x"), Message("between"), .. Tools(20, "run"), .. Messages(TranscriptPaging.PageSize - 1, "b")]);
        using var window = Window(rows);
        Assert.Equal("run0", window.Items[0].Id);
        // The row between the runs goes (an empty reply dropped): the two runs are one line now, which the window starts inside.
        rows.RemoveAt(320);
        Assert.Equal("x0", window.Items[0].Id); // back to where that run starts
        Assert.Equal(rows.Skip(window.Start).Take(window.Items.Count), window.Items);
        AssertSuffixOfTheWholeLayout(rows, window);
    }

    [Fact]
    public void WithNothingToFoldEveryRowIsALine()
    {
        var rows = new ObservableCollection<Row>(Messages(300));
        using var window = new TranscriptWindow<Row>(rows);
        Assert.Equal(TranscriptPaging.PageSize, window.Items.Count);
        Assert.Equal(window.Items.Count, window.Lines);
        Assert.Equal(TranscriptPaging.PageSize, TranscriptWindow<Row>.CountLines(rows.Take(TranscriptPaging.PageSize), null));
        Assert.Equal(3, TranscriptWindow<Row>.CountLines([Message("m"), Tool("a"), Running("b"), Tool("c"), Message("n")], InRun));
    }
}
