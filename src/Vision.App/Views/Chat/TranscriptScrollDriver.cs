using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Vision.Core;

namespace Vision.App.Views.Chat;

// MARK: - Driving the transcript's scroll viewer by the follow rules
//
// Vision for macOS 0.22/0.23 (TranscriptScrollDriver.swift). It tells the reader's own scrolling apart from everything else by
// where it comes from, not by where the transcript ends up: the mouse wheel (a touchpad's too) over the transcript, whose
// notches count as one scroll until they have been quiet for 0.6 s; the scrolling keys inside it (quiet 0.25 s, not while
// typing in a box); and the left button held down in it — the scrollbar, a text selection dragged past its edge — for as long
// as it is held. Everything else that moves the content (a reply growing, a row opening, rows the virtualizing panel lays out,
// the app's own scrolls) is never read as the reader scrolling away. A move with none of those behind it and nothing resized
// in the same pass (UI Automation, a screen reader) is the reader's too.
//
// The virtualizing panel moves the offset on its own as well: it estimates the rows it hasn't laid out from the ones it has, and
// when a row it measures changes that estimate (a short row arriving under tall ones, a row growing, rows laid out on the way) it
// moves the offset by what the rows above the view were re-estimated by, so that what is on screen stays where it is. A move
// counts only as far as what is on screen moved with it: the rest is layout, and a scroll of the reader's under way goes on from
// the same rows.
//
// While following, it pins the end in view whenever the content or the visible area changes size; a message you sent and the
// jump pill scroll there animated (0.2 s, ease-out). Nothing pins while a scroll of the reader's is under way.
//
// A row the reader opens stays where it is, to be read. The view says when they open one (ReaderToggled), with the mouse or from
// the keyboard: a press alone can't tell, and one on plain text, a link or a button with new output landing just after it is no
// reason to stop following.

/// <summary>Applies <see cref="TranscriptFollow"/> to the transcript's <see cref="ScrollViewer"/>. UI thread only.</summary>
internal sealed partial class TranscriptScrollDriver
{
    /// <summary>How long after the last wheel notch the reader counts as done scrolling: a slow scroll a notch at a time is
    /// one scroll (so it can add up past the threshold), not a run of nudges that each spring back.</summary>
    public static readonly TimeSpan WheelQuiet = TimeSpan.FromMilliseconds(600);
    /// <summary>The same for a scrolling key, and after the mouse button comes up.</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(250);
    /// <summary>How soon after the reader opened a row growth still counts as that row's.</summary>
    public const long ExpansionWindowMs = 1_000;
    /// <summary>The animated scroll's length (a message you sent, the jump pill).</summary>
    public static readonly TimeSpan AnimationDuration = TimeSpan.FromMilliseconds(200);
    /// <summary>Further than this many screenfuls from the end, the way there is jumped, not animated (the panel would lay out
    /// every row on the way).</summary>
    private const double AnimateWithinScreens = 3;

    private ScrollViewer? _scroller;
    private int _programmatic;
    private int _programmaticSoon;
    private DateTime _quietUntil;
    private bool _mouseHeld;
    private readonly DispatcherTimer _quietTimer;
    private long _openedAt = long.MinValue / 2;
    private double _extentAtOpening;
    private bool _expansionHandled = true;
    private bool _pinCheckQueued;
    private bool _lastFollowing = true;
    // The animated scroll under way: where it started, when.
    private bool _animating;
    private double _animationFrom;
    private DateTime _animationStarted;
    // What was on screen when the last scroll change was handled: each row, and how far its top was below the top of the view.
    private readonly Dictionary<object, double> _onScreen = new(ReferenceEqualityComparer.Instance);
    private Panel? _itemsHost;

    public TranscriptScrollDriver()
    {
        _quietTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = Quiet };
        _quietTimer.Tick += (_, _) => QuietCheck();
    }

    /// <summary>The follow state, rule by rule.</summary>
    public TranscriptFollow State { get; } = new();

    /// <summary>The transcript follows its newest output.</summary>
    public bool Following => State.Following;

    /// <summary>A scroll of the reader's is under way.</summary>
    public bool IsUserScrolling => State.IsUserScrolling;

    /// <summary>An animated scroll to the end is on its way.</summary>
    public bool IsAnimating => _animating;

    public ScrollViewer? Scroller => _scroller;

    /// <summary>Following turned on or off (the jump pill shows while it is off).</summary>
    public event Action<bool>? FollowingChanged;

    /// <summary>The reader's own scrolling moved the transcript or ended (an edge may want its next page).</summary>
    public event Action? ReaderScrolled;

    /// <summary>The transcript is about to be pinned to its end (rows held in place for a page let go).</summary>
    public event Action? Pinning;

    /// <summary>A scroll of the reader's ended with the transcript following again.</summary>
    public event Action? ReturnedToEnd;

    /// <summary>A mouse press here is not the reader scrolling (the pager rows' buttons).</summary>
    public Func<DependencyObject, bool>? IgnoresPress { get; set; }

    // MARK: Hooking up

    public void Attach(ScrollViewer scroller)
    {
        if (_scroller is not null) return;
        _scroller = scroller;
        scroller.ScrollChanged += OnScrollChanged;
        scroller.PreviewMouseWheel += (_, _) => Begin(WheelQuiet);
        scroller.PreviewKeyDown += OnKey;
        scroller.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(OnMouseDown), handledEventsToo: true);
        scroller.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler((_, _) => MouseReleased()), handledEventsToo: true);
        scroller.AddHandler(UIElement.LostMouseCaptureEvent, new MouseEventHandler((_, _) =>
        {
            if (Mouse.LeftButton != MouseButtonState.Pressed) MouseReleased();
        }), handledEventsToo: true);
        // Found after the chat was shown (the transcript's first layout): its end, if following.
        Pin();
    }

    /// <summary>Where the transcript is scrolled: the visible top below the content's top, the visible bottom above its end.</summary>
    public TranscriptFollow.Position? Position() =>
        _scroller is { } s ? new TranscriptFollow.Position(s.VerticalOffset, s.ScrollableHeight - s.VerticalOffset) : null;

    // MARK: Events

    /// <summary>Applies an event and pins if the rules say so: animated for a message sent and the jump pill.</summary>
    public void Send(TranscriptFollow.Event e, bool animated = true)
    {
        if (e is TranscriptFollow.Event.UserSent or TranscriptFollow.Event.JumpRequested or TranscriptFollow.Event.ChatSwitched
            or TranscriptFollow.Event.Appeared or TranscriptFollow.Event.BreakAway)
        {
            // Back to the end, or somewhere else altogether: what the reader was doing is over. What grows next is rows on the
            // way, not a row they opened just before.
            _expansionHandled = true;
            EndQuietWatch();
            // (A send or the pill starts its own animated scroll; anything else lands where it lands now.)
            if (e is not (TranscriptFollow.Event.UserSent or TranscriptFollow.Event.JumpRequested)) StopAnimation();
            // The end is looked for afresh (TranscriptScrollDriver.End.cs).
            if (e is not TranscriptFollow.Event.BreakAway) EndLookedForAfresh();
        }
        var pin = Apply(e);
        if (!pin) return;
        Pin(animated && (e is TranscriptFollow.Event.UserSent || e is TranscriptFollow.Event.JumpRequested));
    }

    /// <summary>The content changed (a streamed chunk, a row): pinned while following.</summary>
    public void ContentChanged()
    {
        if (Apply(new TranscriptFollow.Event.ContentChanged())) Pin();
    }

    /// <summary>The reader is opening a row (a run of tools, a card, a long message), with the mouse or from the keyboard, or
    /// shutting one. Said as they do it, before the row is laid out again: what it grows by soon after stays where it is, and a
    /// row they shut again has nothing more to show.</summary>
    public void ReaderToggled(bool opening)
    {
        _expansionHandled = !opening;
        if (!opening) return;
        _openedAt = Environment.TickCount64;
        _extentAtOpening = _scroller?.ExtentHeight ?? 0;
        // As under a press of the mouse, nothing pins until it has been laid out (Enter on it, or a screen reader, is no press).
        Begin(Quiet);
    }

    /// <summary>What the reader asked for has been answered (a jump, a send, a page): growth after it is not something opened.</summary>
    public void ExpansionHandled() => _expansionHandled = true;

    /// <summary>Run <paramref name="move"/> as the app's own scroll: the scroll changes it makes (lay out inside it, with
    /// UpdateLayout, so they happen within) neither break away nor resume following.</summary>
    public void Programmatic(Action move)
    {
        _programmatic++;
        try
        {
            move();
        }
        finally
        {
            _programmatic--;
        }
    }

    /// <summary>The scroll changes until the layout settles (after a Loaded-priority BringIntoView) are the app's own.</summary>
    public void ProgrammaticUntilSettled()
    {
        BeginSettling();
        _scroller?.Dispatcher.BeginInvoke(DispatcherPriority.Background, EndSettling);
    }

    /// <summary>The rows were replaced wholesale (another chat, the transcript rebuilt): the scroll changes the panel makes
    /// laying them out are the app's own until <see cref="EndSettling"/> (an offset clamped to the new content is not the
    /// reader scrolling away). Explicit pins still go through.</summary>
    public void BeginSettling() => _programmaticSoon++;

    public void EndSettling()
    {
        if (_programmaticSoon > 0) _programmaticSoon--;
    }

    /// <summary>Start a scroll of the reader's as a scrolling key does (the self-test, which can't press keys).</summary>
    public void BeginReaderScroll() => Begin(Quiet);

    private bool Apply(TranscriptFollow.Event e)
    {
        var pin = State.Handle(e);
        if (State.Following != _lastFollowing)
        {
            _lastFollowing = State.Following;
            FollowingChanged?.Invoke(_lastFollowing);
        }
        return pin;
    }

    // MARK: The reader scrolling

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.PageUp or Key.PageDown or Key.Home or Key.End or Key.Up or Key.Down or Key.Space)) return;
        // Keys in something being typed into move the caret, not the transcript.
        if (Keyboard.FocusedElement is TextBoxBase { IsReadOnly: false }) return;
        Begin(Quiet);
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && IgnoresPress?.Invoke(source) == true) return;
        _mouseHeld = true;
        Begin(Quiet);
    }

    private void MouseReleased()
    {
        if (!_mouseHeld) return;
        _mouseHeld = false;
        _quietUntil = DateTime.UtcNow + Quiet;
        RestartQuietTimer(Quiet);
    }

    /// <summary>A scroll of the reader's starts (measured where the transcript is before the input moves it), or goes on: it
    /// ends once its input has been quiet for <paramref name="quiet"/>.</summary>
    private void Begin(TimeSpan quiet)
    {
        if (_scroller is null) return;
        // An animated scroll on its way stops where it is: the reader has taken over.
        StopAnimation();
        if (!State.IsUserScrolling && Position() is { } position) Apply(new TranscriptFollow.Event.UserScrollBegan(position));
        var until = DateTime.UtcNow + quiet;
        if (until > _quietUntil) _quietUntil = until;
        RestartQuietTimer(quiet);
    }

    private void RestartQuietTimer(TimeSpan after)
    {
        _quietTimer.Stop();
        _quietTimer.Interval = after;
        _quietTimer.Start();
    }

    private void EndQuietWatch()
    {
        _quietTimer.Stop();
        _quietUntil = default;
        _mouseHeld = false;
    }

    private void QuietCheck()
    {
        _quietTimer.Stop();
        var now = DateTime.UtcNow;
        if (now < _quietUntil)
        {
            RestartQuietTimer(_quietUntil - now);
            return;
        }
        // The button still held (a selection being dragged, the scrollbar's thumb): the scroll goes on.
        if (_mouseHeld && Mouse.LeftButton == MouseButtonState.Pressed)
        {
            RestartQuietTimer(Quiet);
            return;
        }
        _mouseHeld = false;
        if (!State.IsUserScrolling || Position() is not { } position) return;
        var pin = Apply(new TranscriptFollow.Event.UserScrollEnded(position));
        ReaderScrolled?.Invoke();
        if (!pin) return;
        ReturnedToEnd?.Invoke();
        Pin();
    }

    // MARK: Scroll changes

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // ScrollChanged bubbles: every text box and document inside a row raises its own as it is laid out. Only the
        // transcript's own scroll viewer counts.
        if (!ReferenceEquals(e.OriginalSource, _scroller)) return;
        var current = new TranscriptFollow.Position(e.VerticalOffset, e.ExtentHeight - e.ViewportHeight - e.VerticalOffset);
        // How far the view moved by what is on screen (the offset alone also moves when the panel re-estimates rows above it).
        var moved = ScreenMove() ?? e.VerticalChange;
        NoteOnScreen();
        if (_programmatic > 0 || _programmaticSoon > 0 || _animating)
        {
            Apply(new TranscriptFollow.Event.ProgrammaticScroll());
            return;
        }
        // A jump in height (a card opening, not a streamed chunk) right after the reader opened a row: what they opened stays
        // where it is, and if it pushed the end out of reach that's a break-away.
        if (e.ExtentHeightChange > 0 && !_expansionHandled && Environment.TickCount64 - _openedAt < ExpansionWindowMs
            && e.ExtentHeight - _extentAtOpening >= TranscriptFollow.Threshold)
        {
            _expansionHandled = true;
            Apply(new TranscriptFollow.Event.UserExpanded(current));
            return;
        }
        if (State.IsUserScrolling)
        {
            // The reader's scroll moving the transcript. Nothing pins until it ends. What of the offset's change didn't move what
            // is on screen is the panel's: their scroll goes on from the same rows.
            if (e.VerticalChange == 0) return;
            var shift = e.VerticalChange - moved;
            if (Math.Abs(shift) > 0.5) Apply(new TranscriptFollow.Event.EarlierRowsShifted(shift));
            Apply(new TranscriptFollow.Event.UserScrolled(current));
            ReaderScrolled?.Invoke();
            return;
        }
        var resized = e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0;
        // (The offset and what is on screen moving the same way: the panel moving the offset under rows that stay put is layout.)
        var movedUp = e.VerticalChange < -0.5 && moved < -0.5;
        var movedDown = e.VerticalChange > 0.5 && moved > 0.5;
        // A move with no input behind it: with nothing resized in the same pass it's the reader's, made some other way (UI
        // Automation, a screen reader) — up and away breaks away, down near the end resumes. Up and away from the end in a pass
        // that also resized is theirs too (growth keeps the distance to the end, or moves the view down to it).
        var theirs = resized
            ? movedUp && State.Following && current.DistanceFromBottom > TranscriptFollow.Threshold
            : (movedUp && State.Following) || (movedDown && !State.Following);
        if (theirs)
        {
            var previous = new TranscriptFollow.Position(e.VerticalOffset - moved,
                e.ExtentHeight - e.ExtentHeightChange - (e.ViewportHeight - e.ViewportHeightChange) - (e.VerticalOffset - e.VerticalChange));
            Apply(new TranscriptFollow.Event.UserScrollBegan(previous));
            var back = Apply(new TranscriptFollow.Event.UserScrollEnded(current));
            ReaderScrolled?.Invoke();
            if (back)
            {
                ReturnedToEnd?.Invoke();
                Pin();
            }
            return;
        }
        // Layout (rows laid out, opened or folded, the window resized): while following, back to the end.
        if (Apply(new TranscriptFollow.Event.ContentChanged()) && current.DistanceFromBottom > 0.5) Pin();
    }

    // MARK: What is on screen

    /// <summary>How far the view moved down the content since the last scroll change, by the rows that were on screen then: how
    /// far most of them moved up (a row that changed size moves the ones below it); null when none of them is laid out now.</summary>
    private double? ScreenMove()
    {
        if (_onScreen.Count == 0) return null;
        var moves = new List<double>();
        foreach (var (row, top, _) in LaidOutRows())
        {
            if (_onScreen.TryGetValue(row, out var was)) moves.Add(was - top);
        }
        if (moves.Count == 0) return null;
        moves.Sort();
        var lower = moves[(moves.Count - 1) / 2];
        var upper = moves[moves.Count / 2];
        return Math.Abs(lower) <= Math.Abs(upper) ? lower : upper;
    }

    private void NoteOnScreen()
    {
        _onScreen.Clear();
        if (_scroller is not { } scroller) return;
        foreach (var (row, top, height) in LaidOutRows())
        {
            if (top + height > 0 && top < scroller.ViewportHeight) _onScreen[row] = top;
        }
    }

    /// <summary>The rows the panel has laid out, with how far each one's top is below the top of the view.</summary>
    private IEnumerable<(object Row, double Top, double Height)> LaidOutRows()
    {
        if (_scroller is not { } scroller || ItemsHost() is not { } panel || ItemsControl.GetItemsOwner(panel) is not { } owner) yield break;
        foreach (UIElement child in panel.Children)
        {
            if (child is not FrameworkElement { IsVisible: true } container) continue;
            var row = owner.ItemContainerGenerator.ItemFromContainer(container);
            if (row == DependencyProperty.UnsetValue) continue;
            yield return (row, container.TranslatePoint(new Point(0, 0), scroller).Y, container.ActualHeight);
        }
    }

    /// <summary>The panel laying out the transcript's rows.</summary>
    private Panel? ItemsHost()
    {
        if (_scroller is not { } scroller) return null;
        if (_itemsHost is { } known && scroller.IsAncestorOf(known)) return known;
        return _itemsHost = FindItemsHost(scroller);
    }

    private static Panel? FindItemsHost(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Panel { IsItemsHost: true } panel) return panel;
            if (FindItemsHost(child) is { } deeper) return deeper;
        }
        return null;
    }

    // MARK: Pinning

    /// <summary>The end in view, if following and the reader isn't scrolling; once more after this layout pass (the panel
    /// measures rows it only estimated on the way).</summary>
    public void Pin(bool animated = false)
    {
        if (_scroller is not { } scroller || !State.Following || State.IsUserScrolling) return;
        Pinning?.Invoke();
        if (_animating) return; // it pins again when it lands
        var distance = scroller.ScrollableHeight - scroller.VerticalOffset;
        if (animated && distance > 1 && distance < scroller.ViewportHeight * AnimateWithinScreens)
        {
            StartAnimation(scroller);
            return;
        }
        scroller.ScrollToEnd();
        QueuePinCheck();
    }

    private void QueuePinCheck()
    {
        // Pinned: the end must be there to see (TranscriptScrollDriver.End.cs).
        ScheduleEndCheck();
        if (_pinCheckQueued || _scroller is null) return;
        _pinCheckQueued = true;
        _scroller.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _pinCheckQueued = false;
            if (_scroller is not { } scroller || !State.Following || State.IsUserScrolling || _animating) return;
            if (scroller.ScrollableHeight - scroller.VerticalOffset > 0.5) scroller.ScrollToEnd();
        });
    }

    private void StartAnimation(ScrollViewer scroller)
    {
        _animating = true;
        _animationFrom = scroller.VerticalOffset;
        _animationStarted = DateTime.UtcNow;
        CompositionTarget.Rendering -= OnAnimationFrame;
        CompositionTarget.Rendering += OnAnimationFrame;
    }

    /// <summary>One frame of the scroll to the end: ease-out (cubic) toward wherever the end is now (rows realized on the way
    /// move it).</summary>
    private void OnAnimationFrame(object? sender, EventArgs e)
    {
        if (!_animating || _scroller is not { } scroller)
        {
            StopAnimation();
            return;
        }
        var t = Math.Clamp((DateTime.UtcNow - _animationStarted).TotalMilliseconds / AnimationDuration.TotalMilliseconds, 0, 1);
        var eased = 1 - Math.Pow(1 - t, 3);
        scroller.ScrollToVerticalOffset(_animationFrom + (scroller.ScrollableHeight - _animationFrom) * eased);
        if (t < 1) return;
        StopAnimation();
        // The end may have moved while it was on the way.
        scroller.ScrollToEnd();
        QueuePinCheck();
    }

    private void StopAnimation()
    {
        if (!_animating) return;
        _animating = false;
        CompositionTarget.Rendering -= OnAnimationFrame;
    }
}
