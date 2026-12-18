using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.App.Views.Chat;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;
using Host = Vision.App.Tests.TranscriptFollowDriverTests.Host;
using Row = Vision.App.Tests.TranscriptFollowDriverTests.Row;

namespace Vision.App.Tests;

/// <summary>Pages of a long chat come in with the row being read held where it is until it has settled; sending, jumping and
/// following go back to the newest page; Find jumps to the row it matched (ported from the Mac's TranscriptWindowTests).</summary>
public sealed class TranscriptHoldTests
{
    /// <summary>A row that grows 80 pixels once it has been laid out (a reply's document styled when it loads, a picture
    /// decoded): after the first, rough hold has already put it in place.</summary>
    private sealed class SettlingRow : Border
    {
        private static readonly HashSet<int> Settled = [];

        public SettlingRow()
        {
            Loaded += (_, _) => Settle();
            DataContextChanged += (_, _) => Settle();
        }

        private void Settle()
        {
            if (DataContext is not Row { N: var n } row || n % 3 != 0 || !Settled.Add(n)) return;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => row.Height += 80);
        }
    }

    private sealed record Paging(ObservableCollection<Row> Source, TranscriptWindow<Row> Window, Host Host, TranscriptRowHold Hold);

    /// <summary>A chat of <paramref name="count"/> rows showing its newest page, wired the way ChatView wires it.</summary>
    private static Paging Open(int count, bool uneven = false, bool settling = false)
    {
        var source = TranscriptFollowDriverTests.Rows(count, uneven);
        var window = new TranscriptWindow<Row>(source);
        var host = Host.Of(window.Items, rowType: settling ? typeof(SettlingRow) : null);
        var hold = new TranscriptRowHold(host.Items, host.Driver, item => item is Row);
        host.Driver.Pinning += hold.End;
        host.Driver.ReaderScrolled += hold.ReaderMoved;
        window.Changed += () => host.Driver.Send(new TranscriptFollow.Event.WindowChanged(window.IsLive));
        return new Paging(source, window, host, hold);
    }

    private static Task Spin(int milliseconds = 300) => TranscriptFollowDriverTests.Spin(milliseconds);

    private static double TopOf(Host host, object row) =>
        host.Items.ItemContainerGenerator.ContainerFromItem(row) is FrameworkElement container
            ? container.TranslatePoint(new Point(0, 0), host.Scroller).Y
            : double.NaN;

    private static async Task UntilSettled(TranscriptRowHold hold)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(TranscriptRowHold.MaxMs + 800);
        while (hold.IsHolding && DateTime.UtcNow < deadline) await Spin(50);
        await Spin(100);
        Assert.False(hold.IsHolding, "the hold lets go once what is on screen is steady");
    }

    /// <summary>The reader scrolls, with the wheel, to <paramref name="offset"/> pixels below the top and stops.</summary>
    private static async Task ReadAt(Host host, double offset)
    {
        host.Wheel(() => host.Scroller.ScrollToVerticalOffset(offset));
        await Spin((int)TranscriptScrollDriver.WheelQuiet.TotalMilliseconds + 300);
    }

    [Fact]
    public void RowsOfUnevenHeightComeInAboveWithoutMovingWhatIsOnScreen() => UiThread.Run(async () =>
    {
        var (_, window, host, hold) = Open(1_000, uneven: true);
        await Spin();
        await ReadAt(host, 150);
        Assert.False(host.Driver.Following);
        var before = host.Scroller.VerticalOffset;
        var (row, top) = hold.Anchor() ?? throw new InvalidOperationException("no row on screen");
        Assert.Equal(TranscriptPaging.PageSize, hold.KeepInPlace(() => window.LoadEarlier()));
        await UntilSettled(hold);
        Assert.Equal(950 - TranscriptPaging.PageSize, window.Start);
        Assert.False(host.Driver.Following);
        // Whatever the panel made of the rows above (estimated or measured), what was on screen stays there.
        Assert.Equal(top, TopOf(host, row), 1);
        Assert.True(host.Scroller.VerticalOffset > before + 1_000, "the page went in above");
    });

    [Fact]
    public void ARowWhoseHeightSettlesAfterLoadingStaysWhereItWas() => UiThread.Run(async () =>
    {
        var (_, window, host, hold) = Open(300, uneven: true, settling: true);
        await Spin();
        await ReadAt(host, 150);
        await Spin(300);
        var (row, top) = hold.Anchor() ?? throw new InvalidOperationException("no row on screen");
        hold.KeepInPlace(() => window.LoadEarlier());
        // Rows realized above and around it grow after they are laid out: each change is put right, frame by frame.
        await Spin(600);
        Assert.Equal(top, TopOf(host, row), 1);
        await UntilSettled(hold);
        Assert.Equal(top, TopOf(host, row), 1);
    });

    [Fact]
    public void JumpingToTheEndWhileAPageIsHeldInPlaceLandsAtTheEnd() => UiThread.Run(async () =>
    {
        var (_, window, host, hold) = Open(1_000);
        await Spin();
        await ReadAt(host, 300);
        Assert.False(host.Driver.Following);
        hold.KeepInPlace(() => window.LoadEarlier());
        // Straight away, while the page that came in is still being held in place: the jump must win.
        hold.ToLatest(window, sent: false);
        Assert.False(hold.IsHolding);
        await Spin(800);
        Assert.True(host.Driver.Following);
        Assert.True(window.IsLive);
        Assert.True(Math.Abs(host.Distance) < 1, $"at the end ({host.Distance:F1} px from it)");
    });

    [Fact]
    public void SendingWhileAPageIsHeldInPlaceLandsAtTheEnd() => UiThread.Run(async () =>
    {
        var (_, window, host, hold) = Open(1_000);
        await Spin();
        await ReadAt(host, 300);
        hold.KeepInPlace(() => window.LoadEarlier());
        hold.ToLatest(window, sent: true);
        await Spin(800);
        Assert.True(host.Driver.Following);
        Assert.True(Math.Abs(host.Distance) < 1, $"at the end ({host.Distance:F1} px from it)");
    });

    [Fact]
    public void APageArrivingMidScrollFromTheEndKeepsWhatIsOnScreenAndTheScrollCounts() => UiThread.Run(async () =>
    {
        var (_, window, host, hold) = Open(1_000);
        await Spin();
        Assert.True(host.Driver.Following);
        // A scroll starts at the end and nudges up a little: still following.
        host.Driver.BeginReaderScroll();
        host.Scroller.ScrollToVerticalOffset(host.Scroller.VerticalOffset - 10);
        host.Scroller.UpdateLayout();
        Assert.True(host.Driver.IsUserScrolling);
        Assert.True(host.Driver.Following);
        var (row, top) = hold.Anchor() ?? throw new InvalidOperationException("no row on screen");

        // The page before comes in mid-scroll: what's on screen stays put...
        hold.KeepInPlace(() => window.LoadEarlier());
        Assert.Equal(top, TopOf(host, row), 1);

        // ...and the rest of the scroll counts from there: well past the threshold up is reading, not a nudge that springs back.
        host.Driver.BeginReaderScroll();
        host.Scroller.ScrollToVerticalOffset(host.Scroller.VerticalOffset - 200);
        host.Scroller.UpdateLayout();
        await Spin((int)TranscriptScrollDriver.Quiet.TotalMilliseconds + 300);
        Assert.False(host.Driver.Following, "scrolled up 210 pixels: reading");
        Assert.True(host.Distance > 150, "left where they scrolled");
    });

    [Fact]
    public void WhileFollowingAnEarlierPageLeavesTheEndInView() => UiThread.Run(async () =>
    {
        var (_, window, host, hold) = Open(1_000);
        await Spin();
        Assert.True(host.Driver.Following);
        hold.KeepInPlace(() => window.LoadEarlier());
        await Spin();
        Assert.Equal(900, window.Start);
        Assert.True(host.Driver.Following);
        Assert.True(Math.Abs(host.Distance) < 1);
    });

    [Fact]
    public void SendingFromAnOldPageShowsTheNewestPage() => UiThread.Run(async () =>
    {
        var (source, window, host, hold) = Open(500);
        await Spin();
        // A jump to an old row (Find, Prompts): the window stops short of the newest row, and the reader reads there.
        window.ShowAround(10);
        host.Driver.Send(new TranscriptFollow.Event.BreakAway());
        Assert.False(window.IsLive);
        Assert.False(host.Driver.Following);
        // The reader sends: their message lands at the end of the chat, outside the window...
        var sent = new Row(500, 20);
        source.Add(sent);
        Assert.DoesNotContain(sent, window.Items);
        // ...and sending goes back to the newest page, at its end, following.
        hold.ToLatest(window, sent: true);
        Assert.True(window.IsLive);
        Assert.Same(sent, window.Items[^1]);
        Assert.True(host.Driver.Following);
        await Spin(600);
        Assert.True(Math.Abs(host.Distance) < 1, $"at the end ({host.Distance:F1} px from it)");
    });

    [Fact]
    public void ComingBackDownToTheEndLetsEarlierPagesGoWhileAReplyStreams() => UiThread.Run(async () =>
    {
        var (source, window, host, hold) = Open(TranscriptPaging.PageSize);
        await Spin();
        // A long session followed at its end: its window grows with it.
        for (var i = 0; i < 350; i++) source.Add(new Row(TranscriptPaging.PageSize + i, 20));
        await Spin();
        Assert.Equal(400, window.Items.Count);

        // Reading further up: nothing goes.
        await ReadAt(host, 2_000);
        Assert.False(host.Driver.Following);
        Assert.False(hold.TrimWhileFollowing(window));
        Assert.Equal(400, window.Items.Count);

        // Back down to the end by hand: following again, and a streamed chunk (no new row) lets the pages read earlier go.
        await ReadAt(host, host.Scroller.ScrollableHeight);
        Assert.True(host.Driver.Following);
        Assert.True(hold.TrimWhileFollowing(window));
        Assert.Equal(TranscriptPaging.MaxRows, window.Items.Count);
        Assert.True(window.IsLive);
        await Spin();
        Assert.True(host.Driver.Following);
        Assert.True(Math.Abs(host.Distance) < 1);
    });

    [Fact]
    public void ScrollingNearTheTopAsksForThePageBeforeAndAScreenfulFromTheBottomOfAShortWindowForThePageAfter()
    {
        // Within a screenful (600 px here) of the top, with rows above: the page before.
        Assert.Equal(-1, ChatView.PageToLoad(offset: 599, scrollable: 10_000, viewport: 600, earlier: 100, later: 0));
        Assert.Null(ChatView.PageToLoad(offset: 601, scrollable: 10_000, viewport: 600, earlier: 100, later: 0));
        // Near the top of the whole chat: nothing to load, but still near an edge.
        Assert.Equal(0, ChatView.PageToLoad(offset: 10, scrollable: 10_000, viewport: 600, earlier: 0, later: 0));
        // The bottom of a window that reaches the newest row is the end of the chat.
        Assert.Null(ChatView.PageToLoad(offset: 9_900, scrollable: 10_000, viewport: 600, earlier: 100, later: 0));
        // The bottom of one that stops short of it: the page after.
        Assert.Equal(1, ChatView.PageToLoad(offset: 9_900, scrollable: 10_000, viewport: 600, earlier: 100, later: 40));
    }

    [Fact]
    public void FindJumpsToTheMatchedRowWhenToolIdsRepeat()
    {
        // Providers that number tool calls afresh each turn repeat ids: the row Find matched is the one shown.
        var older = new ToolEntryVM("run_shell_command", "ls", id: "call-0");
        var newer = new ToolEntryVM("run_shell_command", "dotnet test", id: "call-0");
        var rows = new List<ChatEntryVM> { new MessageEntryVM(MessageRole.User, "go"), older, new MessageEntryVM(MessageRole.User, "again"), newer };
        Assert.Equal(1, ChatView.IndexOfRow(rows, older));
        Assert.Equal(3, ChatView.IndexOfRow(rows, newer));
        Assert.Equal(-1, ChatView.IndexOfRow(rows, new ToolEntryVM("run_shell_command", "ls", id: "call-0")));
    }
}
