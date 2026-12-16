using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vision.App.Model;
using Vision.App.Views.Chat;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>Runs of finished tool calls fold into one line that opens to the cards, and one steady working row says what the
/// turn is doing (Vision for macOS 0.22).</summary>
public sealed class TranscriptFoldingTests
{
    private static ToolEntryVM Tool(string id, string name = "read_file", bool? ok = true) =>
        new(name, "src/App.cs", id) { IsOk = ok };

    private static MessageEntryVM Message(string text = "hi", MessageRole role = MessageRole.Assistant) => new(role, text);

    [Fact]
    public void ThreeOrMoreFinishedCallsFoldIntoOneLineAboveTheFirst()
    {
        var t1 = Tool("t1");
        var t2 = Tool("t2", "grep");
        var t3 = Tool("t3");
        var folder = new ToolFolder();
        folder.Refresh([Message("go", MessageRole.User), t1, t2, t3, Message()]);

        var group = Assert.Single(folder.Groups.Values);
        Assert.Equal("t1", group.Id);
        Assert.Equal([t1, t2, t3], group.Members);
        Assert.Equal("Used 3 tools · Read ×2 · Search", group.Summary);
        Assert.True(t1.IsFoldHead);
        Assert.False(t2.IsFoldHead);
        Assert.All(group.Members, m => Assert.True(m.IsFolded));

        group.IsExpanded = true;
        Assert.All(group.Members, m => Assert.False(m.IsFolded));
        Assert.True(t1.IsFoldHead, "the line stays above the opened cards, to close them again");
        Assert.Equal("Hide these tool calls", group.Tooltip);
    }

    [Fact]
    public void TwoCallsTheRunningOneFailedOnesAndSkillsStayOnTheirOwn()
    {
        var pair = new[] { Tool("a"), Tool("b") };
        var folder = new ToolFolder();
        folder.Refresh([.. pair, Message()]);
        Assert.Empty(folder.Groups);
        Assert.All(pair, t => Assert.Null(t.Group));

        var live = Tool("live", ok: null);
        var bad = Tool("bad", ok: false);
        var skill = Tool("s", "use_skill");
        folder.Refresh([Tool("1"), Tool("2"), live, Tool("3"), Tool("4"), bad, skill, Tool("5")]);
        Assert.Empty(folder.Groups);
        Assert.Null(live.Group);
        Assert.Null(bad.Group);
    }

    [Fact]
    public void ACallThatCapturedPicturesStaysOnItsOwn() => UiThread.Run(() =>
    {
        var picture = Tool("pic");
        picture.Images.Add(BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4));
        var folder = new ToolFolder();
        folder.Refresh([Tool("a"), Tool("b"), picture, Tool("c")]);
        Assert.Empty(folder.Groups);
        return Task.CompletedTask;
    });

    [Fact]
    public void ARunKeepsItsIdentityAndWhetherItIsOpenAsCallsJoinIt()
    {
        var rows = new List<ChatEntryVM> { Message(), Tool("t1"), Tool("t2"), Tool("t3") };
        var folder = new ToolFolder();
        folder.Refresh(rows);
        var group = folder.Groups["t1"];
        group.IsExpanded = true;

        var t4 = Tool("t4", "edit");
        rows.Add(t4);
        folder.Refresh(rows);
        Assert.Same(group, folder.Groups["t1"]);
        Assert.True(group.IsExpanded);
        Assert.Same(group, t4.Group);
        Assert.False(t4.IsFolded);
        Assert.Equal("Used 4 tools · Read ×3 · Edit", group.Summary);
    }

    [Fact]
    public void ARunTheReaderOpenedStaysOpenWhenTheWindowsEdgeMovesIntoIt()
    {
        var calls = Enumerable.Range(1, 20).Select(i => Tool($"t{i}")).ToList();
        var folder = new ToolFolder();
        // The newest page starts at the eighth call: the run the reader opens is known by it.
        folder.Refresh([.. calls.Skip(7), Message()]);
        folder.Groups["t8"].IsExpanded = true;

        // The page before comes in above: the run starts at the first call now, and stays open over what they were reading.
        folder.Refresh([Message("go", MessageRole.User), .. calls, Message()]);
        var whole = Assert.Single(folder.Groups.Values);
        Assert.Equal("t1", whole.Id);
        Assert.True(whole.IsExpanded);
        Assert.All(calls, c => Assert.False(c.IsFolded));

        // Its first calls leave the window: still open.
        folder.Refresh([.. calls.Skip(12), Message()]);
        Assert.True(folder.Groups["t13"].IsExpanded);
        Assert.All(calls.Skip(12), c => Assert.False(c.IsFolded));

        // A closed run stays closed when its first call changes.
        var others = Enumerable.Range(1, 6).Select(i => Tool($"u{i}")).ToList();
        folder.Refresh([.. others.Skip(2)]);
        folder.Refresh([.. others]);
        Assert.False(folder.Groups["u1"].IsExpanded);
        Assert.All(others, c => Assert.True(c.IsFolded));
    }

    [Fact]
    public void TheRunningCallJoinsTheRunOnceItFinishes()
    {
        var running = Tool("t3", ok: null);
        var rows = new List<ChatEntryVM> { Tool("t1"), Tool("t2"), running };
        var folder = new ToolFolder();
        folder.Refresh(rows);
        Assert.Empty(folder.Groups);

        running.IsOk = true;
        folder.Refresh(rows);
        Assert.Same(folder.Groups["t1"], running.Group);
        Assert.True(running.IsFolded);
    }

    [Fact]
    public void ACardTheReaderOpenedOnItsOwnIsNotFoldedAwayUnderThem()
    {
        var opened = Tool("t3");
        opened.IsExpanded = true;
        var folder = new ToolFolder();
        folder.Refresh([Tool("t1"), Tool("t2"), opened, Message()]);
        Assert.Empty(folder.Groups);
        Assert.Null(opened.Group);

        // Inside an open run, opening a card keeps it in the run.
        var a = Tool("a");
        var b = Tool("b");
        var c = Tool("c");
        folder.Refresh([a, b, c]);
        var group = folder.Groups["a"];
        group.IsExpanded = true;
        b.IsExpanded = true;
        folder.Refresh([a, b, c]);
        Assert.Same(group, b.Group);
    }

    [Fact]
    public void ARunThatBreaksUpLetsItsCallsGo()
    {
        var t1 = Tool("t1");
        var t2 = Tool("t2");
        var t3 = Tool("t3");
        var folder = new ToolFolder();
        folder.Refresh([t1, t2, t3]);
        Assert.NotNull(t3.Group);
        folder.Refresh([t1, t2, Message(), t3]);
        Assert.Empty(folder.Groups);
        Assert.All(new[] { t1, t2, t3 }, t => Assert.Null(t.Group));
        Assert.All(new[] { t1, t2, t3 }, t => Assert.False(t.IsFolded));
    }

    [Fact]
    public void FinishingACallOrAttachingPicturesAsksForTheRunsToFoldAgain() => UiThread.Run(() =>
    {
        var session = new SessionVM("s", "t", null);
        var asked = 0;
        session.ToolsChanged += () => asked++;
        session.StartTool("t1", "read_file", "a.cs");
        Assert.Equal(0, asked);
        session.FinishTool("t1", true, "12 lines", "…");
        Assert.Equal(1, asked);
        session.AttachImages("t1", [BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4)]);
        Assert.Equal(2, asked);
        return Task.CompletedTask;
    });

    // MARK: The working row

    [Fact]
    public void TheTurnKnowsWhenItStarted()
    {
        var session = new SessionVM("s", "t", null);
        Assert.Null(session.RunStarted);
        session.Running = true;
        Assert.NotNull(session.RunStarted);
        session.Running = false;
        Assert.Null(session.RunStarted);
    }

    [Fact]
    public void TheWorkingRowSaysWhatTheTurnIsDoing() => UiThread.Run(() =>
    {
        var now = DateTimeOffset.Now;
        var session = new SessionVM("s", "t", null) { Running = true };
        Assert.Equal("Working…", ThinkingFooter.HeadlineFor(session, now));

        session.AppendReasoning("hmm");
        session.ReasoningStarted = now.AddSeconds(-12);
        Assert.Equal("Thinking… 12s", ThinkingFooter.HeadlineFor(session, now));

        session.StartTool("t1", "read_file", "src/App.cs");
        Assert.Equal("Read src/App.cs", ThinkingFooter.HeadlineFor(session, now));
        session.FinishTool("t1", true, "ok", null);

        session.Activity = "Compacting conversation…";
        Assert.Equal("Compacting conversation…", ThinkingFooter.HeadlineFor(session, now));

        session.Retry = new RetryState(0, "503", now.AddSeconds(4));
        Assert.Equal("Model unavailable (503) — retrying in 4s · attempt 1. Stop to give up.", ThinkingFooter.HeadlineFor(session, now));

        session.Stopping = true;
        Assert.Equal("Stopping…", ThinkingFooter.HeadlineFor(session, now));
        return Task.CompletedTask;
    });

    [Fact]
    public void TheWorkingRowStaysForTheWholeTurn() => UiThread.Run(() =>
    {
        var session = new SessionVM("s", "t", null);
        var row = new ThinkingFooter { Session = session };
        Assert.False(row.IsVisible);
        session.Running = true;
        Assert.True(row.IsVisible);
        Assert.Equal("0s", row.Elapsed);
        // A tool running doesn't take it away (the card has no spinner of its own any more).
        session.StartTool("t1", "run_shell_command", "dotnet test");
        Assert.True(row.IsVisible);
        Assert.Equal("Run dotnet test", row.Headline);
        session.FinishTool("t1", true, "ok", null);
        Assert.True(row.IsVisible);
        session.Running = false;
        Assert.False(row.IsVisible);
        return Task.CompletedTask;
    });
}
