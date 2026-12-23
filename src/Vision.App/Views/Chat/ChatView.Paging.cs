using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Chat;

// MARK: - The windowed transcript (10-19 #14)
//
// The transcript renders a window of the chat's rows (TranscriptWindow): the newest page when the chat opens, a "Load
// earlier messages" row above it that scrolling to the top also triggers, and — when the window stops short of the newest
// row (after reading far back, or a jump to an old prompt) — "Load newer messages" and "Jump to latest" below it. Pages
// come in with the row being read held where it was on screen — not just for a few layout passes, but until it has stayed put
// for a few frames (rows around it measured, pictures decoded). A long session followed at its bottom lets go of its oldest
// rows, also while a reply streams. Sending goes back to the newest page.

public partial class ChatView
{
    private TranscriptWindow<ChatEntryVM>? _window;
    private readonly TranscriptPagerRow _earlierRow = new(top: true);
    private readonly TranscriptPagerRow _newerRow = new(top: false);
    /// <summary>A chat attached before its rows were replayed builds its window once they are in, not row by row.</summary>
    private bool _windowPending;
    private bool _trimQueued;
    /// <summary>Set while a page is coming in, so the scroll it causes doesn't trigger another.</summary>
    private bool _paging;
    /// <summary>Scrolling near the top loads a page only once per arrival there: the reader scrolls away and back for the next.</summary>
    private bool _edgeArmed = true;
    /// <summary>A page asked for by the reader's scrolling is on its way.</summary>
    private bool _pageQueued;
    /// <summary>The row being read, held in place while pages come in (made in InitPaging, with the transcript).</summary>
    private TranscriptRowHold _rowHold = null!;

    private void InitPaging()
    {
        // (A run of tool calls folded into one line is a row too: ChatView.ConversationLook.cs.)
        _rowHold = new TranscriptRowHold(Transcript, _follow, item => item is ChatEntryVM or ToolRunRow);
        Transcript.PreviewMouseWheel += OnTranscriptWheel;
        // Show more / Show less, a tool card opened: one rule for every row the reader opens (TranscriptScrollDriver).
        InitFollow();
        InitCopy();
        InitFind();
    }

    /// <summary>What the transcript shows for <paramref name="session"/>: the pager rows around its window, then the footers.</summary>
    private CompositeCollection TranscriptSource(SessionVM session)
    {
        DetachWindow();
        _rows = new CollectionContainer();
        // Opened before its rows were read (a chat from an earlier launch): the rows arrive right after this, one by one —
        // let them land, then show the newest page, rather than carrying every one of them through the view.
        _windowPending = session.Entries.Count == 0;
        if (!_windowPending) BuildWindow(session);
        UpdatePagerRows();
        return [_earlierRow, _rows, _newerRow, _phase, _thinking, _files];
    }

    private CollectionContainer _rows = new();

    private void BuildWindow(SessionVM session)
    {
        DetachWindow();
        // Pages count runs of tool calls as one line and start where a run starts; the rows are shown folded.
        _window = new TranscriptWindow<ChatEntryVM>(session.Entries, inRun: ToolRunFolder.InRun, fixedStart: ToolRunFolder.FixedStart);
        AttachFolder(_window);
        _window.Changed += UpdatePagerRows;
        UpdatePagerRows();
    }

    private void DetachPaging()
    {
        EndHold();
        DetachWindow();
        _windowPending = false;
        _rows.Collection = null;
    }

    private void DetachWindow()
    {
        if (_window is null) return;
        _window.Changed -= UpdatePagerRows;
        DetachFolder(_window);
        _window.Dispose();
        _window = null;
    }

    private void UpdatePagerRows()
    {
        _earlierRow.Update(_window?.Earlier ?? 0);
        _newerRow.Update(_window?.Later ?? 0);
        FollowWindowChanged();
    }

    /// <summary>After the chat's rows changed: build the window of a chat opened before its rows were read, once they are in;
    /// let go of the oldest rows of one followed at its bottom for a long while.</summary>
    private void PageOnEntriesChanged()
    {
        if (_trimQueued) return;
        if (!_windowPending && (_window is null || _window.Lines <= _window.MaxRows + _window.PageSize)) return;
        _trimQueued = true;
        // Before the next layout pass (Render priority), so a chat whose rows were just replayed lays out one page.
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            _trimQueued = false;
            if (_windowPending)
            {
                _windowPending = false;
                if (_session is { } session) BuildWindow(session);
                return;
            }
            TrimWhileFollowing();
        });
    }

    // MARK: Pages

    private void PagerRow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TranscriptPagerRow row) return;
        if (row.IsTop) LoadEarlier();
        else LoadNewer();
    }

    private void JumpToLatest_Click(object sender, RoutedEventArgs e) => JumpToLatest();

    /// <summary>Bring the page before the window in, keeping the row being read where it is on screen; returns how many came.</summary>
    public int LoadEarlier()
    {
        if (_window is not { Earlier: > 0 } window) return 0;
        return Paged(() => window.LoadEarlier());
    }

    /// <summary>Bring the page after the window in (at the bottom), keeping the row being read where it is.</summary>
    public int LoadNewer()
    {
        if (_window is not { Later: > 0 } window) return 0;
        return Paged(() => window.LoadLater());
    }

    /// <summary>The newest page again, followed at its end (the pill, the pager's "Jump to latest"); with
    /// <paramref name="sent"/>, the reader's own message (sent, steered, added to the tasks) — the same, from wherever they were.</summary>
    public void JumpToLatest(bool sent = false)
    {
        // Animated (0.2 s) unless the window had to move to the newest page (TranscriptRowHold.ToLatest).
        _rowHold.ToLatest(_window, sent);
        UpdateJumpPill();
    }

    private int Paged(Func<int> page)
    {
        _paging = true;
        // The click on "Load earlier messages" (or the wheel at the top) asked for this: what grows is the page.
        _follow.ExpansionHandled();
        try
        {
            // The row being read stays put — now, and until it has settled; while following, the end stays pinned instead.
            return _rowHold.KeepInPlace(page);
        }
        finally
        {
            _paging = false;
            ArmEdges();
        }
    }

    /// <summary>A page that came in leaves the reader where they were — more than a screenful from both edges, so the next
    /// arrival near an edge loads the next page; still near the edge (nothing could be held), it waits for them to scroll away
    /// and back.</summary>
    private void ArmEdges() =>
        _edgeArmed = _scroller is { } scroller && scroller.VerticalOffset >= scroller.ViewportHeight
                     && (_window is not { Later: > 0 } || scroller.ScrollableHeight - scroller.VerticalOffset >= scroller.ViewportHeight);

    /// <summary>The first row whose bottom is in view, and how far its top is from the top of the transcript's viewport.</summary>
    private (ChatEntryVM Row, double Top)? Anchor() => _rowHold.Anchor() switch
    {
        { Row: ChatEntryVM row } anchor => (row, anchor.Top),
        { Row: ToolRunRow line } anchor => (line.First, anchor.Top),
        _ => null,
    };

    /// <summary>The row's container, laid out first if it is outside what the panel has realized (a call folded into a line: the
    /// line's).</summary>
    private FrameworkElement? Container(object row) => _rowHold.Container(row is ChatEntryVM entry ? ShownRowFor(entry) ?? row : row);

    private void EndHold() => _rowHold.End();

    /// <summary>Whether rows are being held in place for a page that just came in.</summary>
    internal bool IsHoldingRows => _rowHold.IsHolding;

    /// <summary>The reader's own scroll moved or ended: within a screenful of the top, the page before comes in; within a screenful of
    /// the bottom of a window short of the newest row, the page after. Not while rows are held in place for a page that just came
    /// in, nor for a scroll that ended still following (it goes back to the end: nothing above is about to be read).</summary>
    private void PageOnScroll()
    {
        if (_paging || _pageQueued || _rowHold.IsHolding || _scroller is null || _window is null) return;
        if (_follow.Following && !_follow.IsUserScrolling) return;
        var edge = PageToLoad(_scroller.VerticalOffset, _scroller.ScrollableHeight, _scroller.ViewportHeight, _window.Earlier, _window.Later);
        if (edge is null)
        {
            _edgeArmed = true;
            return;
        }
        if (!_edgeArmed || edge == 0) return;
        // On a later dispatcher turn, never while a scroll change is being handled.
        QueuePage(edge < 0 ? LoadEarlier : LoadNewer);
    }

    /// <summary>Which page the reader's scroll asks for: -1 the page before (the visible top within a screenful of the window's
    /// top), +1 the page after (the visible bottom within a screenful of the bottom of a window short of the newest row), 0 near
    /// an edge with nothing past it, null when near neither.</summary>
    internal static int? PageToLoad(double offset, double scrollable, double viewport, int earlier, int later)
    {
        var nearTop = offset < viewport;
        // (The bottom of a window that reaches the newest row is the end of the chat: nothing to load there.)
        var nearBottom = later > 0 && scrollable - offset < viewport;
        if (!nearTop && !nearBottom) return null;
        if (nearTop && earlier > 0) return -1;
        if (nearBottom) return 1;
        return 0;
    }

    /// <summary>The wheel turned up at the very top (or down at the very bottom) moves no scrollbar, so it raises no scroll
    /// event: it loads the next page itself.</summary>
    private void OnTranscriptWheel(object sender, MouseWheelEventArgs e)
    {
        // (One page at a time: a touchpad sends many small wheel events before the first page is in.)
        if (_scroller is null || _window is null || _paging || _pageQueued || _rowHold.IsHolding) return;
        if (e.Delta > 0 && _scroller.VerticalOffset <= 0.5 && _window.Earlier > 0)
        {
            _edgeArmed = true;
            QueuePage(LoadEarlier);
        }
        else if (e.Delta < 0 && _scroller.VerticalOffset >= _scroller.ScrollableHeight - 0.5 && _window.Later > 0)
        {
            _edgeArmed = true;
            QueuePage(LoadNewer);
        }
    }

    /// <summary>Load a page on a later dispatcher turn (never while a scroll change or a wheel event is being handled), one at a
    /// time.</summary>
    private void QueuePage(Func<int> load)
    {
        _pageQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _pageQueued = false;
            load();
        });
    }

    // MARK: Jumping to a row

    /// <summary>Show the row <paramref name="entryId"/> of this chat — moving the window to it when it is outside — with its
    /// top <paramref name="below"/> pixels into the transcript, and flash it. False when the chat no longer has it (compacted
    /// away). Tool ids can repeat ("call-0" every turn): this is the newest row by that id.</summary>
    public bool ShowEntry(string entryId, double below = 40)
    {
        if (_session is not { } session) return false;
        for (var i = session.Entries.Count - 1; i >= 0; i--)
        {
            if (session.Entries[i].Id == entryId) return ShowEntry(session.Entries[i], below);
        }
        return false;
    }

    /// <summary>Show <paramref name="row"/> itself (Find's match), whatever other rows share its id.</summary>
    public bool ShowEntry(ChatEntryVM row, double below = 40)
    {
        if (_session is not { } session || _scroller is null) return false;
        if (_window is null)
        {
            // Asked before the replayed rows' window was built: build it now.
            _windowPending = false;
            BuildWindow(session);
        }
        if (_window is null) return false;
        var index = IndexOfRow(session.Entries, row);
        if (index < 0) return false;
        // The reader is taken somewhere else in the chat: they read there.
        EndHold();
        _jumpedAt = Environment.TickCount64;
        _follow.Send(new TranscriptFollow.Event.BreakAway());
        _paging = true;
        try
        {
            var shown = false;
            // The row the transcript shows it in: itself, or the line of tool calls it is folded into (opened to show it).
            object held = row;
            var heldAt = below;
            _follow.Programmatic(() =>
            {
                _window.ShowAround(index);
                Transcript.UpdateLayout();
                held = OpenedRowFor(row) ?? row;
                if (Container(held) is not { } container) return;
                // A folded call: its own line inside the opened run is what lands `below` the top; the run's row is held.
                var inside = CallContainer(container, row) is { } call ? call.TranslatePoint(new Point(0, 0), container).Y : 0;
                heldAt = below - inside;
                var top = container.TranslatePoint(new Point(0, 0), _scroller).Y;
                _scroller.ScrollToVerticalOffset(_scroller.VerticalOffset + top - heldAt);
                _rowHold.Hold(held, heldAt);
                shown = true;
            });
            if (!shown) return false;
            // Kept there until it has settled (the rows around it measured, pictures decoded).
            _rowHold.Start(held, heldAt);
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (Transcript.ItemContainerGenerator.ContainerFromItem(held) is FrameworkElement container)
                    FlashRow(CallContainer(container, row) ?? container);
            });
            return true;
        }
        finally
        {
            _paging = false;
            ArmEdges();
            UpdateJumpPill();
        }
    }

    /// <summary>Where <paramref name="row"/> itself is in <paramref name="rows"/> (by reference: ids can repeat), searching from
    /// the newest; -1 when it isn't there.</summary>
    internal static int IndexOfRow(IList<ChatEntryVM> rows, ChatEntryVM row)
    {
        for (var i = rows.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(rows[i], row)) return i;
        }
        return -1;
    }

    /// <summary>A brief accent wash over a row that was jumped to.</summary>
    private static void FlashRow(FrameworkElement container)
    {
        var layer = System.Windows.Documents.AdornerLayer.GetAdornerLayer(container);
        if (layer is null) return;
        var accent = ThemeService.Brush("AccentFillColorDefaultBrush", Colors.SteelBlue) is SolidColorBrush solid ? solid.Color : Colors.SteelBlue;
        var brush = new SolidColorBrush(accent) { Opacity = 0 };
        var wash = new RowWash(container, brush);
        layer.Add(wash);
        // A recycled container shows another row: the wash goes with the row it was for.
        void Recycled(object? sender, DependencyPropertyChangedEventArgs e) => layer.Remove(wash);
        container.DataContextChanged += Recycled;
        var fade = new System.Windows.Media.Animation.DoubleAnimation(0.3, 0, TimeSpan.FromSeconds(1.8)) { BeginTime = TimeSpan.FromMilliseconds(150) };
        fade.Completed += (_, _) =>
        {
            container.DataContextChanged -= Recycled;
            layer.Remove(wash);
        };
        brush.BeginAnimation(Brush.OpacityProperty, fade);
    }

    private sealed class RowWash(UIElement row, Brush brush) : System.Windows.Documents.Adorner(row)
    {
        protected override void OnRender(DrawingContext drawing) =>
            drawing.DrawRoundedRectangle(brush, null, new Rect(new Point(-8, -4), new Size(AdornedElement.RenderSize.Width + 16, AdornedElement.RenderSize.Height + 8)), 8, 8);
    }

    // MARK: Self-test

    internal TranscriptWindow<ChatEntryVM>? SelfTestPagingWindow => _window;
    internal ScrollViewer? SelfTestPagingScroller
    {
        get
        {
            HookScroller();
            return _scroller;
        }
    }
    internal (ChatEntryVM Row, double Top)? SelfTestPagingAnchor() => Anchor();
    internal FrameworkElement? SelfTestPagingContainer(object row) => Container(row);
    internal bool SelfTestPagingPinned => _follow.Following;
    internal bool SelfTestPagingReader => _follow.IsUserScrolling;
    /// <summary>Scroll as the reader would (the wheel, the scrollbar): what <paramref name="scroll"/> does counts as theirs.</summary>
    internal void SelfTestPagingAsReader(Action scroll)
    {
        _follow.BeginReaderScroll();
        scroll();
    }
}
