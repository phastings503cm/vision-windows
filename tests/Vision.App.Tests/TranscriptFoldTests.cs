using System.Collections.ObjectModel;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vision.App.Model;
using Vision.App.Views.Chat;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>Ported from ChatResponsivenessTests.swift (Transcript layout): every run of finished tool calls folds into one quiet
/// line in the transcript, as a projection over its rows that keeps their identity.</summary>
public sealed class TranscriptFoldTests
{
    private static ToolEntryVM Tool(string id, string name = "read_file", bool? ok = true) =>
        new(name, "x", id) { IsOk = ok };

    private static MessageEntryVM Message(string id, MessageRole role = MessageRole.Assistant) => new(role, "hi", id);

    private static BitmapSource Picture() =>
        BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4);

    private static IEnumerable<string> Ids(IEnumerable<object> rows) =>
        rows.Select(r => r switch { ToolRunRow line => line.Id, ChatEntryVM entry => entry.Id, _ => "?" });

    [Fact]
    public void EveryRunOfFinishedToolsFoldsIntoOneLine() => UiThread.Run(() =>
    {
        var rows = new ObservableCollection<ChatEntryVM> { Message("m1", MessageRole.User), Tool("t1"), Tool("t2", "grep"), Tool("t3"), Message("m2"), Tool("t4") };
        using var folder = new ToolRunFolder(rows);
        Assert.Equal(["m1", "tools-t1", "m2", "tools-t4"], Ids(folder.Rows)); // even a single call is a line, not a card
        var line = Assert.IsType<ToolRunRow>(folder.Rows[1]);
        Assert.Equal(["t1", "t2", "t3"], line.Calls.Select(c => c.Id));
        Assert.Equal("Read a file, searched the code", line.Summary);
        Assert.Null(line.ShownCalls); // a shut line lays out no calls
        return Task.CompletedTask;
    });

    [Fact]
    public void FailedCallsFoldRunningOnesHideAndSkillsAndPicturesStandAlone() => UiThread.Run(() =>
    {
        var pictures = Tool("pic", "screenshot");
        pictures.Images.Add(Picture());
        var rows = new ObservableCollection<ChatEntryVM>
        {
            Tool("a"), Tool("bad", ok: false), Tool("live", ok: null), Tool("c"), Tool("s", "use_skill"), pictures, Tool("d"),
        };
        using var folder = new ToolRunFolder(rows);
        Assert.Equal(["tools-a", "s", "pic", "tools-d"], Ids(folder.Rows));
        // A call still running doesn't break the line it sits in, and is found in it.
        var line = Assert.IsType<ToolRunRow>(folder.Rows[0]);
        Assert.Equal(["a", "bad", "c"], line.Calls.Select(c => c.Id));
        Assert.Same(line, folder.RowFor(rows[2]));
        Assert.Equal("Read a file, 1 failed", line.Summary);
        return Task.CompletedTask;
    });

    [Fact]
    public void ToolRowsOfOneRunSitCloserThanConversationTurns() => UiThread.Run(() =>
    {
        var skill = Tool("s", "use_skill");
        var rows = new ObservableCollection<ChatEntryVM> { Message("m1", MessageRole.User), Tool("t1"), skill, Message("m2") };
        using var folder = new ToolRunFolder(rows);
        var line = Assert.IsType<ToolRunRow>(folder.Rows[1]);
        Assert.Equal(TranscriptFolding.ToolGap, line.GapBelow); // a skill follows: the same run of work
        Assert.Equal(ToolEntryVM.TurnGap, skill.GapBelow); // a message follows
        return Task.CompletedTask;
    });

    [Fact]
    public void TheGroupSummaryReadsAsASentence() => UiThread.Run(() =>
    {
        Assert.Equal("Ran 2 commands, read a file, 1 failed",
            ToolRunFolder.SummaryOf([Tool("1", "run_shell_command"), Tool("2", "read_file"), Tool("3", "run_shell_command", ok: false)]));
        Assert.Equal("Read a file", ToolRunFolder.SummaryOf([Tool("1")]));
        return Task.CompletedTask;
    });

    [Fact]
    public void ARunningCallJoinsTheLineWhenItFinishes() => UiThread.Run(() =>
    {
        var chat = new SessionVM("c", "Chat", null);
        chat.AppendMessage(MessageRole.User, "fix it");
        chat.AddFinishedTool("t1", "read_file", "a.cs", "Read", "1 | x", ok: true, DateTimeOffset.Now);
        using var folder = new ToolRunFolder(chat.Entries);
        var line = Assert.IsType<ToolRunRow>(folder.Rows[1]);
        var changes = 0;
        folder.Rows.CollectionChanged += (_, _) => changes++;

        chat.StartTool("t2", "run_shell_command", "dotnet test");
        Assert.Equal(2, folder.Rows.Count); // not drawn while it runs
        Assert.Equal(["t1"], line.Calls.Select(c => c.Id));
        chat.FinishTool("t2", true, "Passed", "ok");
        Assert.Equal(2, folder.Rows.Count);
        Assert.Same(line, folder.Rows[1]); // the same line, one call longer
        Assert.Equal(["t1", "t2"], line.Calls.Select(c => c.Id));
        Assert.Equal("Read a file, ran a command", line.Summary);
        Assert.Equal(0, changes); // the transcript's rows didn't move

        chat.AppendDelta("Done.");
        Assert.Equal(3, folder.Rows.Count);
        Assert.Equal(1, changes); // one row added at the end
        return Task.CompletedTask;
    });

    [Fact]
    public void AGroupKeepsItsIdentityAsCallsJoinIt() => UiThread.Run(() =>
    {
        var rows = new ObservableCollection<ChatEntryVM> { Message("m"), Tool("t1"), Tool("t2", ok: null) };
        using var folder = new ToolRunFolder(rows);
        var line = Assert.IsType<ToolRunRow>(folder.Rows[^1]);
        Assert.Equal("tools-t1", line.Id);
        ((ToolEntryVM)rows[2]).IsOk = true;
        Assert.Same(line, folder.Rows[^1]);
        Assert.Equal("tools-t1", line.Id);
        return Task.CompletedTask;
    });

    [Fact]
    public void AnOpenedLineAndAnOpenedCallStayOpenAsCallsJoin() => UiThread.Run(() =>
    {
        var rows = new ObservableCollection<ChatEntryVM> { Message("m"), Tool("t1"), Tool("t2") };
        using var folder = new ToolRunFolder(rows);
        var line = Assert.IsType<ToolRunRow>(folder.Rows[^1]);
        line.IsExpanded = true;
        Assert.Equal(2, line.ShownCalls!.Count());
        // The reader opens a call inside the line: it stays in the line (it doesn't jump out from under them) and stays open.
        var opened = (ToolEntryVM)rows[1];
        opened.IsExpanded = true;
        rows.Add(Tool("t3"));
        Assert.Same(line, folder.Rows[^1]);
        Assert.True(line.IsExpanded);
        Assert.Equal(["t1", "t2", "t3"], line.Calls.Select(c => c.Id));
        Assert.True(opened.IsExpanded);
        Assert.Same(line, folder.RowFor(opened));
        return Task.CompletedTask;
    });

    [Fact]
    public void ALineMadeAfreshForTheSameFirstCallOpensAgain() => UiThread.Run(() =>
    {
        var first = Tool("t1");
        var rows = new ObservableCollection<ChatEntryVM> { Message("m"), first, Tool("t2") };
        using var folder = new ToolRunFolder(rows);
        ((ToolRunRow)folder.Rows[^1]).IsExpanded = true;
        // The run leaves the window and comes back (a page let go and brought in again).
        rows.RemoveAt(2);
        rows.RemoveAt(1);
        Assert.Single(folder.Rows);
        rows.Add(first);
        var again = Assert.IsType<ToolRunRow>(folder.Rows[^1]);
        Assert.True(again.IsExpanded);
        return Task.CompletedTask;
    });

    [Fact]
    public void PicturesArrivingTakeACallOutOfItsLine() => UiThread.Run(() =>
    {
        var shot = Tool("shot", "screenshot");
        var rows = new ObservableCollection<ChatEntryVM> { Message("m"), Tool("t1"), shot, Tool("t3") };
        using var folder = new ToolRunFolder(rows);
        Assert.Equal(["m", "tools-t1"], Ids(folder.Rows));
        shot.Images.Add(Picture());
        Assert.Equal(["m", "tools-t1", "shot", "tools-t3"], Ids(folder.Rows));
        Assert.Same(shot, folder.RowFor(shot));
        return Task.CompletedTask;
    });

    [Fact]
    public void ADeferredFolderFoldsOncePerChangeOfTheWindow() => UiThread.Run(() =>
    {
        var chat = new SessionVM("c", "Chat", null);
        for (var turn = 0; turn < 40; turn++)
        {
            chat.AppendMessage(MessageRole.User, $"prompt {turn}");
            for (var call = 0; call < 20; call++) chat.AddFinishedTool($"t{turn}-{call}", "read_file", $"f{call}.cs", "Read", "x", ok: true, DateTimeOffset.Now);
            chat.AppendMessage(MessageRole.Assistant, $"answer {turn}");
        }
        using var window = new TranscriptWindow<ChatEntryVM>(chat.Entries, inRun: ToolRunFolder.InRun, fixedStart: ToolRunFolder.FixedStart);
        using var folder = new ToolRunFolder(window.Items, deferred: true);
        window.Changed += folder.Flush;
        Assert.Equal(window.Lines, folder.Rows.Count);
        // The page starts where a run starts, never inside one: its first line holds the window's first row.
        Assert.Same(window.Items[0], Assert.IsType<ToolRunRow>(folder.Rows[0]).Calls[0]);
        var first = folder.Rows[0];
        var earlier = window.LoadEarlier();
        Assert.True(earlier > 0);
        Assert.Equal(window.Lines, folder.Rows.Count);
        Assert.Contains(first, folder.Rows); // the row that was first is still that row
        Assert.Equal(ToolRunFolder.Layout(window.Items).Select(i => i.Id), Ids(folder.Rows));
        return Task.CompletedTask;
    });

    [Fact]
    public void TheWindowNeverStartsAtAToDoListOrAWaitingMessage()
    {
        Assert.True(ToolRunFolder.FixedStart(new TodosEntryVM([new TodoItem("1", "x")])));
        Assert.True(ToolRunFolder.FixedStart(new MessageEntryVM(MessageRole.User, "wait", "w") { Steering = "sent" }));
        Assert.False(ToolRunFolder.FixedStart(new MessageEntryVM(MessageRole.User, "read", "r") { Steering = "read" }));
        Assert.True(ToolRunFolder.InRun(new ToolEntryVM("grep", "x") { IsOk = false }));
        Assert.True(ToolRunFolder.InRun(new ToolEntryVM("grep", "x")));
        Assert.False(ToolRunFolder.InRun(new ToolEntryVM("use_skill", "pdf") { IsOk = true }));
    }
}
