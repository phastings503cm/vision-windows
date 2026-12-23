using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.App.Views.Chat;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>The transcript's scroll viewer driven by the follow rules (ported from the Mac's TranscriptFollowTests "The scroll
/// view behind SwiftUI's ScrollView" and "Layout is never the person scrolling away", on WPF's virtualizing panel).</summary>
public sealed class TranscriptFollowDriverTests
{
    /// <summary>A transcript row whose height the test changes, the way the real rows change under a reader.</summary>
    internal sealed class Row(int n, double height) : INotifyPropertyChanged
    {
        private double _height = height;
        public int N { get; } = n;
        public double Height
        {
            get => _height;
            set
            {
                _height = value;
                Changed();
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
        private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        public override string ToString() => $"Row {N}";
    }

    internal static double Uneven(int i) => 12 + (i * 37) % 140;

    /// <summary>The transcript as ChatView builds it: an ItemsControl whose template is a scroll viewer named "Scroller" over a
    /// recycling VirtualizingStackPanel scrolled by pixel, in an off-screen window.</summary>
    internal sealed class Host
    {
        public required ItemsControl Items { get; init; }
        public required ScrollViewer Scroller { get; init; }
        public required Window Window { get; init; }
        public required TranscriptScrollDriver Driver { get; init; }

        public double Distance => Scroller.ScrollableHeight - Scroller.VerticalOffset;

        /// <param name="rowType">The row element (a Border unless a test needs rows that behave some way of their own).</param>
        public static Host Of(System.Collections.IEnumerable source, double width = 400, double height = 300, Type? rowType = null)
        {
            var items = new ItemsControl { ItemsSource = source, Focusable = false };
            VirtualizingPanel.SetIsVirtualizing(items, true);
            VirtualizingPanel.SetVirtualizationMode(items, VirtualizationMode.Recycling);
            VirtualizingPanel.SetScrollUnit(items, ScrollUnit.Pixel);
            ScrollViewer.SetCanContentScroll(items, true);
            items.ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(VirtualizingStackPanel)));
            var scroller = new FrameworkElementFactory(typeof(ScrollViewer), "Scroller");
            scroller.SetValue(ScrollViewer.CanContentScrollProperty, true);
            scroller.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
            scroller.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
            scroller.SetValue(UIElement.FocusableProperty, false);
            scroller.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));
            items.Template = new ControlTemplate(typeof(ItemsControl)) { VisualTree = scroller };
            var row = new FrameworkElementFactory(rowType ?? typeof(Border));
            row.SetBinding(FrameworkElement.HeightProperty, new Binding(nameof(Row.Height)));
            var text = new FrameworkElementFactory(typeof(TextBlock));
            text.SetBinding(TextBlock.TextProperty, new Binding(nameof(Row.N)));
            row.AppendChild(text);
            items.ItemTemplate = new DataTemplate(typeof(Row)) { VisualTree = row };
            var window = new Window
            {
                Content = items,
                Width = width,
                Height = height,
                ShowActivated = false,
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.CanResize,
                Left = -10_000,
                Top = 0,
            };
            window.Show();
            window.UpdateLayout();
            var found = (ScrollViewer)items.Template.FindName("Scroller", items);
            var driver = new TranscriptScrollDriver();
            driver.Attach(found);
            // What ChatView does for each change of the chat's rows (ScrollIfPinned): one look per dispatcher turn.
            if (source is System.Collections.Specialized.INotifyCollectionChanged changes)
                changes.CollectionChanged += (_, _) => items.Dispatcher.BeginInvoke(DispatcherPriority.Background, driver.ContentChanged);
            driver.Pin();
            return new Host { Items = items, Scroller = found, Window = window, Driver = driver };
        }

        /// <summary>The wheel turned over the transcript (the input only: <paramref name="move"/> is where it takes it).</summary>
        public void Wheel(Action move)
        {
            Scroller.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, 120) { RoutedEvent = UIElement.PreviewMouseWheelEvent });
            move();
            Scroller.UpdateLayout();
        }

        public void Press(MouseButton button = MouseButton.Left) =>
            Scroller.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, button) { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent });

        public void Release() =>
            Scroller.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = UIElement.PreviewMouseLeftButtonUpEvent });

        /// <summary>The reader opens a row, as ChatView's handlers do: the driver is told, then <paramref name="open"/> changes the
        /// row. A click is a press and a release first; from the keyboard (or a screen reader) there is neither.</summary>
        public void Open(Action open, bool keyboard = false)
        {
            if (!keyboard)
            {
                Press();
                Release();
            }
            Driver.ReaderToggled(opening: true);
            open();
        }
    }

    internal static ObservableCollection<Row> Rows(int count, bool uneven = false) =>
        new(Enumerable.Range(0, count).Select(i => new Row(i, uneven ? Uneven(i) : 20)));

    internal static Task Spin(int milliseconds = 300) => Task.Delay(milliseconds);

    private static void AssertFollowingAtTheEnd(Host host, string what)
    {
        Assert.True(host.Driver.Following, $"{what}: still following");
        Assert.False(host.Driver.IsUserScrolling, $"{what}: no scroll of the reader's left open");
        Assert.True(Math.Abs(host.Distance) < 1, $"{what}: at the end ({host.Distance:F1} px from it)");
    }

    [Fact]
    public void TheDriverFollowsGrowthAndLeavesSomeoneWhoScrolledAway() => UiThread.Run(async () =>
    {
        var rows = Rows(5);
        var host = Host.Of(rows);
        // Growth while following: pinned to the end.
        for (var i = 5; i < 300; i++) rows.Add(new Row(i, 20));
        await Spin();
        Assert.True(Math.Abs(host.Distance) < 1);
        Assert.True(host.Scroller.VerticalOffset > 1_000);

        // Growth during a scroll that barely moves is not a break-away; the end is caught up when it stops.
        host.Wheel(() => { });
        for (var i = 300; i < 400; i++) rows.Add(new Row(i, 20));
        await Spin(100);
        Assert.True(host.Driver.Following);
        await Spin((int)TranscriptScrollDriver.WheelQuiet.TotalMilliseconds + 300);
        AssertFollowingAtTheEnd(host, "a nudge that didn't move");

        // The reader scrolls to the top: following stops, and new rows leave them there.
        host.Wheel(host.Scroller.ScrollToTop);
        await Spin((int)TranscriptScrollDriver.WheelQuiet.TotalMilliseconds + 300);
        Assert.False(host.Driver.Following);
        var away = host.Scroller.VerticalOffset;
        for (var i = 400; i < 500; i++) rows.Add(new Row(i, 20));
        await Spin();
        Assert.False(host.Driver.Following);
        Assert.Equal(away, host.Scroller.VerticalOffset, 1);

        // Jump to latest: back at the end, following again.
        host.Driver.Send(new TranscriptFollow.Event.JumpRequested());
        Assert.True(host.Driver.Following);
        await Spin(600);
        Assert.True(Math.Abs(host.Distance) < 1);
        for (var i = 500; i < 600; i++) rows.Add(new Row(i, 20));
        await Spin();
        Assert.True(Math.Abs(host.Distance) < 1);
    });

    [Fact]
    public void AScrollWithNoScrollEventsBehindItStillBreaksAwayAndComesBack() => UiThread.Run(async () =>
    {
        var rows = Rows(300);
        var host = Host.Of(rows);
        await Spin();
        AssertFollowingAtTheEnd(host, "start");

        // UI Automation (a screen reader) moves the transcript up: that's a break-away.
        host.Scroller.ScrollToVerticalOffset(host.Scroller.VerticalOffset - 1_200);
        host.Scroller.UpdateLayout();
        await Spin();
        Assert.False(host.Driver.Following);
        Assert.False(host.Driver.IsUserScrolling);
        var away = host.Scroller.VerticalOffset;
        Assert.True(host.Distance > 1_000, "it stays where it was moved to");

        // New rows leave the reader where they are.
        for (var i = 300; i < 400; i++) rows.Add(new Row(i, 20));
        await Spin();
        Assert.False(host.Driver.Following);
        Assert.Equal(away, host.Scroller.VerticalOffset, 1);

        // Moved back to the very end the same way: following again.
        host.Scroller.ScrollToEnd();
        host.Scroller.UpdateLayout();
        await Spin();
        Assert.True(host.Driver.Following);
        for (var i = 400; i < 500; i++) rows.Add(new Row(i, 20));
        await Spin();
        AssertFollowingAtTheEnd(host, "after coming back");
    });

    [Fact]
    public void LayoutChangesNeverBreakAwayWhileFollowing() => UiThread.Run(async () =>
    {
        var rows = Rows(300);
        var host = Host.Of(rows);
        await Spin();
        AssertFollowingAtTheEnd(host, "start");

        // Rows on screen and just above it growing and shrinking (a card opening, a group folding).
        foreach (var index in new[] { 295, 290, 285, 283, 280, 270, 10 })
        {
            rows[index].Height = 260;
            await Spin(150);
            AssertFollowingAtTheEnd(host, $"row {index} grew");
            rows[index].Height = 20;
            await Spin(150);
            AssertFollowingAtTheEnd(host, $"row {index} shrank");
        }
        // Rows at the end folding away: the content shrinks by far more than the threshold.
        for (var i = 0; i < 18; i++) rows.RemoveAt(rows.Count - 2);
        await Spin();
        AssertFollowingAtTheEnd(host, "rows at the end folded");
        for (var i = 0; i < 50; i++) rows.RemoveAt(150);
        await Spin();
        AssertFollowingAtTheEnd(host, "rows far above folded");

        // The window resized (the split, the plan panel: the visible area changes size).
        foreach (var (dw, dh) in new[] { (0, 300), (0, -400), (-150, 0), (250, 0), (0, 250) })
        {
            host.Window.Width += dw;
            host.Window.Height += dh;
            await Spin(150);
            AssertFollowingAtTheEnd(host, $"window resized by {dw}x{dh}");
        }

        // A reply streaming in: rows of uneven height, two at a time.
        for (var i = 0; i < 40; i++)
        {
            rows.Add(new Row(1_000 + i, Uneven(i)));
            rows.Add(new Row(2_000 + i, Uneven(i + 7)));
            await Spin(20);
            Assert.True(host.Driver.Following, "streaming");
        }
        await Spin();
        AssertFollowingAtTheEnd(host, "streamed");
    });

    [Fact]
    public void TheViewMovingInTheSamePassAsTheContentResizingIsLayout() => UiThread.Run(async () =>
    {
        var rows = Rows(300);
        var host = Host.Of(rows);
        await Spin();
        AssertFollowingAtTheEnd(host, "start");
        // The view moved up and rows at the end folded away in the same layout pass: layout, not the reader.
        host.Scroller.ScrollToVerticalOffset(host.Scroller.VerticalOffset - 200);
        for (var i = 0; i < 15; i++) rows.RemoveAt(rows.Count - 1);
        host.Scroller.UpdateLayout();
        await Spin();
        AssertFollowingAtTheEnd(host, "moved, then resized");
        // A row near the end growing with the view moving down in the same pass. (Down from where the view is once the row has
        // grown: one 300 px row among 20 px ones changes the panel's estimate of every row above, and it moves the offset to keep
        // what is on screen in place, so an offset worked out before the pass would be far up the chat. A line scroll is
        // worked out when it runs, after the row has been laid out.)
        rows[^4].Height = 300;
        for (var i = 0; i < 9; i++) host.Scroller.LineDown();
        host.Scroller.UpdateLayout();
        await Spin();
        AssertFollowingAtTheEnd(host, "resized, then moved");
    });

    [Fact]
    public void NothingPinsWhileAMouseHeldSelectionDragIsUnderWay() => UiThread.Run(async () =>
    {
        var rows = Rows(300);
        var host = Host.Of(rows);
        await Spin();
        AssertFollowingAtTheEnd(host, "start");
        // The button goes down in a reply (a selection starting): while it is held, growth doesn't yank the transcript, nor is it
        // something the press opened, though it is past the threshold.
        host.Press();
        Assert.True(host.Driver.IsUserScrolling);
        var held = host.Scroller.VerticalOffset;
        for (var i = 300; i < 303; i++) rows.Add(new Row(i, 20));
        // Laid out in this same dispatcher turn: the quiet timer cannot end the held gesture on a busy runner before the check
        // (a synthetic press leaves the real mouse button up, so the first tick after Quiet ends it).
        host.Scroller.UpdateLayout();
        Assert.Equal(held, host.Scroller.VerticalOffset, 1);
        Assert.True(host.Driver.Following);
        // Released without having moved: it settles back onto the end.
        host.Release();
        await Spin((int)TranscriptScrollDriver.Quiet.TotalMilliseconds + 300);
        AssertFollowingAtTheEnd(host, "released");
    });

    [Fact]
    public void ASlowNudgeAddsUpAndIsNotSnappedBackWhileStreaming() => UiThread.Run(async () =>
    {
        var rows = Rows(300);
        var host = Host.Of(rows);
        await Spin();
        // Four small steps up (a touchpad, the arrow key) within one scroll, while the reply keeps growing below.
        for (var step = 0; step < 4; step++)
        {
            host.Wheel(() => host.Scroller.ScrollToVerticalOffset(host.Scroller.VerticalOffset - 10));
            rows.Add(new Row(300 + step, 40));
            await Spin(60);
            Assert.True(host.Driver.IsUserScrolling);
        }
        Assert.False(host.Driver.Following); // 40 pixels up: past the 32-pixel threshold
        await Spin((int)TranscriptScrollDriver.WheelQuiet.TotalMilliseconds + 300);
        Assert.False(host.Driver.Following);
        Assert.True(host.Distance > TranscriptFollow.Threshold, "left where they scrolled, not snapped back");
    });

    [Fact]
    public void ShortRowsArrivingUnderTallOnesKeepFollowing() => UiThread.Run(async () =>
    {
        // Tall rows, not all the same height: the panel estimates the ones it hasn't laid out from the ones it has.
        var rows = new ObservableCollection<Row>(Enumerable.Range(0, 300).Select(i => new Row(i, 100 + i % 3)));
        var host = Host.Of(rows);
        await Spin();
        AssertFollowingAtTheEnd(host, "start");
        // A reply streaming in a short row at a time (the long chat's, after Jump to latest): each one lowers the estimate, and the
        // panel moves the offset up by what the rows above were re-estimated by, keeping what is on screen where it is. Layout,
        // not the reader scrolling away, though the new row puts the end past the threshold until it is pinned.
        for (var i = 0; i < 12; i++)
        {
            rows.Add(new Row(300 + i, 40));
            await Spin(40);
            Assert.True(host.Driver.Following, $"short row {i}");
        }
        await Spin();
        AssertFollowingAtTheEnd(host, "short rows streamed");
    });

    [Fact]
    public void JumpToEndFromFarUpReachesTheEndThroughRowsOfUnevenHeight() => UiThread.Run(async () =>
    {
        var rows = Rows(600, uneven: true);
        var host = Host.Of(rows);
        await Spin();
        host.Wheel(host.Scroller.ScrollToTop);
        await Spin((int)TranscriptScrollDriver.WheelQuiet.TotalMilliseconds + 300);
        Assert.False(host.Driver.Following);
        // A row opened just before the jump (the pill): rows load on the way with heights the panel didn't expect, and none of
        // that is the row opening; it still lands at the end.
        host.Open(() => { });
        host.Driver.Send(new TranscriptFollow.Event.JumpRequested());
        await Spin(1_500);
        Assert.True(host.Driver.Following, "rows loading during the jump are neither a break-away nor something opened");
        Assert.True(Math.Abs(host.Distance) < 1, $"at the end ({host.Distance:F1} px from it)");
    });

    [Fact]
    public void AnAnimatedJumpWithLayoutOnTheWayLandsFollowing() => UiThread.Run(async () =>
    {
        var rows = Rows(300);
        var host = Host.Of(rows);
        await Spin();
        // A screenful and a half up: near enough for the jump to glide there rather than jump.
        host.Wheel(() => host.Scroller.ScrollToVerticalOffset(host.Scroller.VerticalOffset - host.Scroller.ViewportHeight * 1.5));
        await Spin((int)TranscriptScrollDriver.WheelQuiet.TotalMilliseconds + 300);
        Assert.False(host.Driver.Following);

        host.Driver.Send(new TranscriptFollow.Event.JumpRequested());
        Assert.True(host.Driver.IsAnimating);
        await Spin((int)TranscriptScrollDriver.AnimationDuration.TotalMilliseconds / 3);
        // Rows fold and arrive while it is on its way.
        for (var i = 0; i < 6; i++) rows.RemoveAt(rows.Count - 10);
        for (var i = 0; i < 10; i++) rows.Add(new Row(1_000 + i, 20));
        await Spin((int)TranscriptScrollDriver.AnimationDuration.TotalMilliseconds);
        rows[^2].Height = 200;
        await Spin();
        Assert.False(host.Driver.IsAnimating);
        AssertFollowingAtTheEnd(host, "jump landed");
        for (var i = 0; i < 10; i++) rows.Add(new Row(2_000 + i, 20));
        await Spin();
        AssertFollowingAtTheEnd(host, "growth after the jump");
    });

    /// <summary>A plain click, a text selection, a link, a button: nothing was opened, so output that lands under the press or
    /// just after it, well past the threshold and within the second, is still followed.</summary>
    [Fact]
    public void AClickThatOpensNothingKeepsFollowingTheOutputThatLandsWithIt() => UiThread.Run(async () =>
    {
        var rows = Rows(300);
        var host = Host.Of(rows);
        await Spin();
        host.Press();
        rows[^1].Height += 3 * TranscriptFollow.Threshold; // the reply grows under the press
        host.Scroller.UpdateLayout();
        Assert.True(host.Driver.Following, "output under the press");
        host.Release();
        rows.Add(new Row(300, 120)); // and more of it comes right after
        host.Scroller.UpdateLayout();
        Assert.True(host.Driver.Following, "output right after it");
        await Spin((int)TranscriptScrollDriver.Quiet.TotalMilliseconds + 300);
        AssertFollowingAtTheEnd(host, "a click that opened nothing");
    });

    /// <summary>A row shut again has nothing more to show: output landing within the second of its opening is output.</summary>
    [Fact]
    public void ShuttingARowKeepsFollowingTheOutputThatLandsWithIt() => UiThread.Run(async () =>
    {
        var rows = Rows(300);
        var host = Host.Of(rows);
        await Spin();
        host.Open(() => { });
        host.Driver.ReaderToggled(opening: false);
        rows.Add(new Row(300, 120));
        host.Scroller.UpdateLayout();
        Assert.True(host.Driver.Following, "output as it shut");
        await Spin((int)TranscriptScrollDriver.Quiet.TotalMilliseconds + 300);
        AssertFollowingAtTheEnd(host, "shut again");
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpeningATallCardAtTheEndWhileStreamingKeepsItsHeaderInView(bool keyboard) => UiThread.Run(async () =>
    {
        var rows = Rows(300);
        var host = Host.Of(rows);
        await Spin();
        var card = rows[^1];
        var container = (FrameworkElement)host.Items.ItemContainerGenerator.ContainerFromItem(card);
        var header = container.TranslatePoint(new Point(0, 0), host.Scroller).Y;
        // A click on the card's header, or Enter on it, opens it: 600 pixels of output under it. A piece of the reply arriving
        // before it is laid out doesn't take the transcript to the end first.
        host.Open(() => card.Height = 620, keyboard);
        host.Driver.ContentChanged();
        host.Scroller.UpdateLayout();
        await Spin(100);
        Assert.False(host.Driver.Following); // it pushed the end out of reach: reading it
        // The reply keeps streaming below: the opened card stays where it was.
        for (var i = 300; i < 320; i++)
        {
            rows.Add(new Row(i, 30));
            await Spin(20);
        }
        await Spin((int)TranscriptScrollDriver.Quiet.TotalMilliseconds + 300);
        var now = ((FrameworkElement)host.Items.ItemContainerGenerator.ContainerFromItem(card)).TranslatePoint(new Point(0, 0), host.Scroller).Y;
        Assert.Equal(header, now, 1);
        Assert.False(host.Driver.Following);
    });

    [Fact]
    public void AClickThatOpensLittleKeepsFollowingAndOneThatOpensMoreIsRead() => UiThread.Run(async () =>
    {
        var rows = Rows(300);
        var host = Host.Of(rows);
        await Spin();
        // Growth under the threshold after opening a row is just growth: nothing pins at once, then it settles back.
        host.Open(() => rows[^1].Height += 20);
        host.Scroller.UpdateLayout();
        await Spin((int)TranscriptScrollDriver.Quiet.TotalMilliseconds + 300);
        AssertFollowingAtTheEnd(host, "a small growth after a click");
        // Past it, the reader opened something that pushed the end out of reach: it stays where it is, to be read.
        host.Open(() => rows[^1].Height += 3 * TranscriptFollow.Threshold);
        host.Scroller.UpdateLayout();
        await Spin((int)TranscriptScrollDriver.Quiet.TotalMilliseconds + 300);
        Assert.False(host.Driver.Following);
        Assert.True(host.Distance > TranscriptFollow.Threshold);
        // Not counted once a second has gone by since the row was opened (new output, not what the row holds).
        host.Driver.Send(new TranscriptFollow.Event.JumpRequested());
        await Spin(500);
        AssertFollowingAtTheEnd(host, "jumped back");
        host.Open(() => { });
        await Spin((int)TranscriptScrollDriver.ExpansionWindowMs + 200);
        rows[^1].Height += 3 * TranscriptFollow.Threshold;
        await Spin();
        AssertFollowingAtTheEnd(host, "growth long after a row was opened");
    });

    [Fact]
    public void AnAutomaticPromptDoesNotPullAReaderBack() => UiThread.Run(async () =>
    {
        var rows = Rows(300);
        var host = Host.Of(rows);
        await Spin();
        host.Wheel(() => host.Scroller.ScrollToVerticalOffset(host.Scroller.VerticalOffset - 500));
        await Spin((int)TranscriptScrollDriver.WheelQuiet.TotalMilliseconds + 300);
        Assert.False(host.Driver.Following);
        var away = host.Scroller.VerticalOffset;
        // A /goal round arrives as a user row: nobody sent it, so the reader stays where they are.
        var round = new MessageEntryVM(MessageRole.User, "↻ round 2: keep going");
        Assert.True(TranscriptFollow.IsAutomaticPrompt(round.Text));
        rows.Add(new Row(300, 40));
        await Spin();
        Assert.False(host.Driver.Following);
        Assert.Equal(away, host.Scroller.VerticalOffset, 1);
    });

    [Fact]
    public void TheJumpPillSaysWhereItGoesAndNamesTheRunningTool()
    {
        Assert.Equal("Jump to end", ChatView.JumpPillTitle(running: false, tool: null));
        Assert.Equal("Jump to latest", ChatView.JumpPillTitle(running: true, tool: null));
        Assert.Equal("Jump to latest · Run dotnet test", ChatView.JumpPillTitle(running: true, new ToolEntryVM("run_shell_command", "dotnet test")));
        Assert.Equal("Jump to latest · Run dotnet build && dotnet test",
            ChatView.JumpPillTitle(running: true, new ToolEntryVM("run_shell_command", "dotnet build &&\ndotnet test")).Replace("  ", " "));
        // A skill's label names the skill already.
        Assert.Equal("Jump to latest · Using the pdf skill", ChatView.JumpPillTitle(running: true, new ToolEntryVM("use_skill", "pdf")));
        // Not running: where it goes, whatever card says it ran.
        Assert.Equal("Jump to end", ChatView.JumpPillTitle(running: false, new ToolEntryVM("read_file", "a.cs")));
    }
}
