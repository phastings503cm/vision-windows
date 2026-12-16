using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Chat;

// MARK: - Following the latest output (Vision for macOS 0.22)
//
// The chat stays pinned to its end while output streams, until the reader scrolls away themselves: the wheel, the scrollbar,
// a scrolling key, or the mouse held down in the transcript (a drag-select past its edge). Coming back near the end, Jump to
// latest, sending and switching chats follow again. New output, pictures loading, a card or panel opening and rows folding
// are layout: they pin while following and never pull down someone who scrolled away. The rules are TranscriptFollow's; this
// feeds it what WPF reports.

public partial class ChatView
{
    private readonly TranscriptFollow _follow = new();
    /// <summary>Ends a scroll of the reader's once the wheel and keys have been quiet for a moment and the mouse is up.</summary>
    private DispatcherTimer? _gestureTimer;
    private long _lastInputAt;
    /// <summary>The left button went down in the transcript and hasn't come up: everything until it does is the reader's.</summary>
    private bool _mouseHeld;
    /// <summary>We know the content changed this turn (a row, a chunk, a fold), so a move that comes with a size change is layout.</summary>
    private bool _contentAnnounced;
    private bool _announceClearQueued;

    /// <summary>A plain mouse wheel's notches a moment apart are one scroll, so a slow notch-by-notch scroll adds up past the
    /// threshold instead of settling back after every notch.</summary>
    private const int GestureQuietMs = 600;

    private TranscriptFollow.Position ScrollPosition() =>
        _scroller is { } s ? TranscriptFollow.Position.Of(s.VerticalOffset, s.ScrollableHeight) : default;

    /// <summary>Applies <paramref name="e"/>; returns whether to pin the end now.</summary>
    private bool Follow(TranscriptFollow.Event e)
    {
        var pin = _follow.Handle(e);
        // A window that stops short of the newest row has no end to follow: the reader is paging through older rows. Not decided
        // by new output, which never turns following on: a row added to (or removed from) the chat reaches OnEntriesChanged
        // before the window has taken it in (this view subscribes to the rows first), so for that moment a live window reads as
        // short of the end. Every way a window comes to stop short (a page loaded, a jump to a row) says ShownElsewhere itself.
        if (_follow.Following && e.Kind != TranscriptFollow.EventKind.ContentChanged && _window is { IsLive: false })
        {
            _follow.Handle(TranscriptFollow.Event.ShownElsewhere);
            pin = false;
        }
        if (e.Kind is TranscriptFollow.EventKind.UserSent or TranscriptFollow.EventKind.JumpRequested or TranscriptFollow.EventKind.ChatSwitched)
        {
            // The scroll that was under way is over.
            _mouseHeld = false;
            _gestureTimer?.Stop();
        }
        UpdateJumpButton();
        return pin;
    }

    /// <summary>Sent, steered, added a task, Jump to latest: back to the newest page, following its end.</summary>
    private void FollowLatest(TranscriptFollow.Event e)
    {
        // A page a scroll asked for just before would come in after this and stop the transcript following.
        CancelQueuedPage();
        if (_window is { } window && (!window.IsLive || window.Items.Count > window.MaxRows)) window.ShowLatest();
        if (Follow(e)) PinSoon();
    }

    /// <summary>Scroll to the end at the next quiet moment (a streamed reply changes the transcript many times a second: one
    /// scroll per frame is enough), unless the reader has started scrolling meanwhile.</summary>
    private void PinSoon()
    {
        if (_scroller is null || _scrollQueued) return;
        _scrollQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _scrollQueued = false;
            if (_follow.Following && !_follow.IsUserScrolling) _scroller?.ScrollToEnd();
        });
    }

    private bool _scrollQueued;

    /// <summary>The transcript's content changed (a row, a streamed chunk, a footer): pin while following.</summary>
    private void ScrollIfPinned()
    {
        AnnounceContent();
        if (Follow(TranscriptFollow.Event.ContentChanged)) PinSoon();
    }

    /// <summary>Note that the content changed in this dispatcher turn; forgotten once layout and rendering are done.</summary>
    private void AnnounceContent()
    {
        _contentAnnounced = true;
        if (_announceClearQueued) return;
        _announceClearQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            _announceClearQueued = false;
            _contentAnnounced = false;
        });
    }

    private static TimeSpan Now => TimeSpan.FromMilliseconds(Environment.TickCount64);

    /// <summary>The reader opened (or closed) something in the transcript: a tool card, a folded run, Show more, a turn's files.
    /// What an opening grows is theirs to read, so it stays in place (and if it pushes the end out of reach, the transcript
    /// stops following); after a closing, nothing that grows is taken for theirs.</summary>
    private void ReaderToggled(bool opening)
    {
        if (opening && _scroller is { } scroller) _follow.ReaderOpened(scroller.ExtentHeight, Now);
        else _follow.ReaderClosed();
    }

    private void OnTranscriptScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // ScrollChanged bubbles: every text box and document inside a row raises its own as it is laid out. Only the
        // transcript's own scroll viewer counts.
        if (_scroller is null || !ReferenceEquals(e.OriginalSource, _scroller)) return;
        // A page coming in, a row jumped to: our own, and the caller has said where that leaves following.
        if (_paging) return;
        var at = ScrollPosition();
        // What the reader just opened growing, whatever else is under way (the click's own scroll included): it stays where
        // it is. Checked first, as the Mac does, so the growth is never read as a scroll of theirs or new output to pin.
        if (e.ExtentHeightChange != 0 && _follow.IsOpenedGrowth(_scroller.ExtentHeight, Now))
        {
            Follow(TranscriptFollow.Event.Expanded(at));
            return;
        }
        var pin = false;
        switch (TranscriptFollow.Classify(e.VerticalChange, e.ExtentHeightChange, e.ViewportHeightChange, at, _follow.IsUserScrolling, _contentAnnounced))
        {
            case TranscriptFollow.Cause.Gesture:
                Follow(TranscriptFollow.Event.Scrolled(at));
                PageOnScroll();
                break;
            case TranscriptFollow.Cause.UnseenMove:
                // Moved with no input we saw (UI Automation, a control brought into view): a scroll that began and ended at once.
                Follow(TranscriptFollow.Event.Began(new TranscriptFollow.Position(at.OffsetFromTop - e.VerticalChange, at.DistanceFromBottom + e.VerticalChange)));
                Follow(TranscriptFollow.Event.Scrolled(at));
                pin = Follow(TranscriptFollow.Event.Ended(at));
                PageOnScroll();
                break;
            case TranscriptFollow.Cause.Layout:
                pin = Follow(TranscriptFollow.Event.ContentChanged);
                break;
        }
        if (pin) _scroller.ScrollToEnd();
        // The pager's own row may have come into view (or gone).
        UpdateJumpButton();
    }

    // MARK: The reader's own scrolling

    private void WatchReaderScrolling(ScrollViewer scroller)
    {
        scroller.PreviewMouseWheel += (_, _) => ReaderInput();
        // The mouse down anywhere in the transcript — the scrollbar's thumb, track or arrows, or text being selected past the
        // edge — opens a scroll that lasts while the button is held.
        scroller.AddHandler(PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler((_, _) =>
        {
            _mouseHeld = true;
            ReaderInput();
        }), handledEventsToo: true);
        scroller.AddHandler(PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler((_, _) =>
        {
            if (!_mouseHeld) return;
            _mouseHeld = false;
            EndReaderScroll();
        }), handledEventsToo: true);
        scroller.PreviewKeyDown += (_, e) =>
        {
            // Space and Enter on a button in a row press it; they don't scroll.
            if (e.Key is Key.Space && e.OriginalSource is ButtonBase) return;
            if (e.Key is Key.PageUp or Key.PageDown or Key.Home or Key.End or Key.Up or Key.Down or Key.Space) ReaderInput();
        };
    }

    /// <summary>The reader is scrolling (or about to): opens their scroll where the transcript is now, or extends it.</summary>
    private void ReaderInput()
    {
        _lastInputAt = Environment.TickCount64;
        if (!_follow.IsUserScrolling) Follow(TranscriptFollow.Event.Began(ScrollPosition()));
        _gestureTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(150), DispatcherPriority.Input, (_, _) => GestureTick(), Dispatcher);
        _gestureTimer.Start();
    }

    private void GestureTick()
    {
        if (!_follow.IsUserScrolling)
        {
            _gestureTimer?.Stop();
            return;
        }
        // Released outside the window (the capture went elsewhere): over all the same.
        if (_mouseHeld && Mouse.LeftButton == MouseButtonState.Pressed) return;
        _mouseHeld = false;
        if (Environment.TickCount64 - _lastInputAt < GestureQuietMs) return;
        EndReaderScroll();
    }

    /// <summary>The reader's scroll is over: a nudge that stayed near the end settles back onto it. Not at once: the mouse
    /// coming up is also a click on whatever is under it (a tool card's header, "Used 9 tools", Show more), whose handler runs
    /// after this one; pinned now, the end would be taken after that opening's layout and jump up past it. Pinned after
    /// layout instead, once what opened has had its say (it stops following if it pushed the end out of reach).</summary>
    private void EndReaderScroll()
    {
        if (_mouseHeld) return;
        _gestureTimer?.Stop();
        if (Follow(TranscriptFollow.Event.Ended(ScrollPosition()))) PinSoon();
    }

    // MARK: Jump to latest

    private void UpdateJumpButton()
    {
        // Not over the pager's own "Load newer messages · Jump to latest" row (a window short of the newest row, read down to
        // its bottom): that row says the same, and the button would cover it.
        var show = !_follow.Following && _session is { Entries.Count: > 0 } && !NewerRowInView();
        var visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (JumpButton.Visibility != visibility) JumpButton.Visibility = visibility;
        if (!show) return;
        // What the agent is doing right now, out of view below.
        var text = _session?.RunningTool is { } tool ? $"Jump to latest · {ThinkingFooter.RunningLabel(tool)}" : "Jump to latest";
        if (JumpText.Text != text) JumpText.Text = text;
    }

    /// <summary>The pager's "Load newer messages" row is shown and at least partly on screen.</summary>
    private bool NewerRowInView()
    {
        if (_window is not { IsLive: false } || _scroller is not { } scroller) return false;
        if (Transcript.ItemContainerGenerator.ContainerFromItem(_newerRow) is not FrameworkElement row || !row.IsVisible || row.ActualHeight <= 0) return false;
        var top = row.TranslatePoint(new Point(0, 0), scroller).Y;
        return top < scroller.ActualHeight && top + row.ActualHeight > 0;
    }

    // MARK: Folding runs of finished tool calls

    private bool _foldQueued;

    /// <summary>Fold the rows on show again at the next quiet moment (rows arriving one by one are folded once).</summary>
    private void QueueFold()
    {
        if (_foldQueued) return;
        _foldQueued = true;
        // Before the next layout pass (Render priority), so the rows lay out folded.
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            _foldQueued = false;
            RefreshFolding();
        });
    }

    private void RefreshFolding()
    {
        if (_session is not { } session || _window is null) return;
        session.Folding.Refresh(_window.Items);
        AnnounceContent();
    }

    private void OnWindowRowsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => QueueFold();

    private void ToolGroup_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ToolEntryVM { Group: { } group }) return;
        ReaderToggled(opening: !group.IsExpanded);
        group.IsExpanded = !group.IsExpanded;
    }

    // MARK: Self-test

    internal bool SelfTestFollowing => _follow.Following;
    internal string? SelfTestJumpLabel => JumpButton.Visibility == Visibility.Visible ? JumpText.Text : null;
}
