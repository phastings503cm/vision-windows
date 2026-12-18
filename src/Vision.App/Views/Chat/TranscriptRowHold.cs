using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Vision.Core;

namespace Vision.App.Views.Chat;

// MARK: - The row being read, held in place
//
// Vision for macOS 0.22/0.23 (d602bea, 7cb8f1b). When a page of the chat goes in above what the reader is looking at, the first
// row on screen is noted with how far its top is below the visible top, and put back there: at once, over a few layout passes
// (the virtualizing panel estimates rows it hasn't laid out), and then frame by frame until it has settled — rows realized
// around it finish later (a reply's document styled when it loads, pictures decoded), each moving it a little. A row still out
// of the laid-out rows a couple of frames on is brought in, which lays it out, and put back exactly. The hold lets go once the
// row has been found in place for 6 frames running and at least 0.4 s has passed, or at 2 s. Its moves are the app's own; a
// scroll of the reader's under way goes on from the same rows.

/// <summary>Keeps the row being read where it is on screen while rows come in around it. UI thread only.</summary>
internal sealed class TranscriptRowHold
{
    /// <summary>The hold lasts at least this long, and lets go once the row has been found in place for
    /// <see cref="SteadyFrames"/> frames running; at <see cref="MaxMs"/> it lets go anyway.</summary>
    public const long MinMs = 400;
    public const long MaxMs = 2_000;
    public const int SteadyFrames = 6;
    /// <summary>Frames the held row may be out of the laid-out rows before it is brought in (at most <see cref="MaxBringIns"/>
    /// times a hold).</summary>
    public const int BringInAfterFrames = 2;
    public const int MaxBringIns = 3;

    private readonly ItemsControl _transcript;
    private readonly TranscriptScrollDriver _follow;
    private readonly Func<object, bool> _isRow;
    private Held? _held;

    /// <param name="transcript">The transcript's items.</param>
    /// <param name="follow">Its scroll driver (whose scroll viewer the rows are measured in).</param>
    /// <param name="isRow">Which items are rows that can be held (not the pager rows or the footers).</param>
    public TranscriptRowHold(ItemsControl transcript, TranscriptScrollDriver follow, Func<object, bool> isRow)
    {
        _transcript = transcript;
        _follow = follow;
        _isRow = isRow;
    }

    private sealed class Held(object row, double top)
    {
        public object Row { get; } = row;
        public double Top { get; set; } = top;
        public long Started { get; } = Environment.TickCount64;
        public int Steady { get; set; }
        public int Missed { get; set; }
        public int BroughtIn { get; set; }
    }

    private ScrollViewer? Scroller => _follow.Scroller;

    /// <summary>A row is being held in place.</summary>
    public bool IsHolding => _held is not null;

    /// <summary>The first row whose bottom is in view, and how far its top is from the top of the viewport.</summary>
    public (object Row, double Top)? Anchor()
    {
        if (Scroller is not { } scroller || Panel() is not { } panel) return null;
        (object Row, double Top)? best = null;
        // In recycling mode the panel's children are not in item order: take the topmost visible one.
        foreach (var child in panel.Children.OfType<ContentPresenter>())
        {
            if (child.Content is not { } row || !_isRow(row) || !child.IsVisible) continue;
            var top = child.TranslatePoint(new Point(0, 0), scroller).Y;
            if (top + child.ActualHeight <= 0) continue;
            if (best is null || top < best.Value.Top) best = (row, top);
        }
        return best;
    }

    /// <summary>Make <paramref name="change"/> (a page in above or below) and keep the row being read where it is on screen:
    /// now, and frame by frame until it settles. The app's change: a scroll of the reader's under way goes on from the same
    /// rows, and following is neither broken nor resumed (while following, the end stays pinned, which lets the hold go).
    /// Returns what <paramref name="change"/> returned (how many rows came).</summary>
    public int KeepInPlace(Func<int> change)
    {
        var before = Scroller?.VerticalOffset ?? 0;
        var count = 0;
        (object Row, double Top)? anchor = null;
        _follow.Programmatic(() =>
        {
            anchor = Anchor();
            count = change();
            _transcript.UpdateLayout();
            if (anchor is { } held) Hold(held.Row, held.Top);
        });
        if (_follow.IsUserScrolling && Scroller is { } scroller && Math.Abs(scroller.VerticalOffset - before) > 0.1)
            _follow.Send(new TranscriptFollow.Event.EarlierRowsShifted(scroller.VerticalOffset - before));
        if (anchor is { } kept && count > 0) Start(kept.Row, kept.Top);
        _follow.Send(new TranscriptFollow.Event.EarlierRowsAdded(), animated: false);
        return count;
    }

    /// <summary>Scroll so <paramref name="row"/>'s top is <paramref name="top"/> pixels below the viewport's top again,
    /// correcting until it lands (a few passes at most). Call inside <see cref="TranscriptScrollDriver.Programmatic"/>.</summary>
    public void Hold(object row, double top)
    {
        if (Scroller is not { } scroller) return;
        for (var pass = 0; pass < 4; pass++)
        {
            _transcript.UpdateLayout();
            if (Container(row) is not { } container) return;
            var now = container.TranslatePoint(new Point(0, 0), scroller).Y;
            var drift = now - top;
            if (Math.Abs(drift) < 0.5) return;
            scroller.ScrollToVerticalOffset(scroller.VerticalOffset + drift);
        }
        _transcript.UpdateLayout();
    }

    /// <summary>Keep holding <paramref name="row"/> <paramref name="top"/> pixels below the viewport's top, frame by frame, until
    /// it has settled.</summary>
    public void Start(object row, double top)
    {
        End();
        _held = new Held(row, top);
        CompositionTarget.Rendering += OnFrame;
    }

    /// <summary>Let go (a jump, a send, a pin, another chat).</summary>
    public void End()
    {
        if (_held is null) return;
        _held = null;
        CompositionTarget.Rendering -= OnFrame;
    }

    /// <summary>The reader moved on while their row was held: what they see now is what is held.</summary>
    public void ReaderMoved()
    {
        if (_held is { } held && Scroller is { } scroller && _transcript.ItemContainerGenerator.ContainerFromItem(held.Row) is FrameworkElement { IsVisible: true } container)
            held.Top = container.TranslatePoint(new Point(0, 0), scroller).Y;
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        if (_held is not { } held || Scroller is not { } scroller || !_transcript.IsVisible)
        {
            End();
            return;
        }
        _transcript.UpdateLayout();
        if (_transcript.ItemContainerGenerator.ContainerFromItem(held.Row) is FrameworkElement { IsVisible: true } container)
        {
            held.Missed = 0;
            var drift = container.TranslatePoint(new Point(0, 0), scroller).Y - held.Top;
            if (Math.Abs(drift) < 0.5) held.Steady++;
            else
            {
                held.Steady = 0;
                Move(scroller, () => scroller.ScrollToVerticalOffset(scroller.VerticalOffset + drift));
            }
        }
        else
        {
            held.Steady = 0;
            // Not laid out (the panel's guesses at the rows above were off by more than it shows): brought in, which lays it out,
            // then put back exactly.
            if (++held.Missed >= BringInAfterFrames && held.BroughtIn < MaxBringIns && !_follow.IsUserScrolling
                && _transcript.Items.IndexOf(held.Row) is >= 0 and var index && Panel() is { } panel)
            {
                held.Missed = 0;
                held.BroughtIn++;
                Move(scroller, () =>
                {
                    panel.BringIndexIntoViewPublic(index);
                    Hold(held.Row, held.Top);
                });
            }
        }
        var elapsed = Environment.TickCount64 - held.Started;
        if (elapsed >= MaxMs || (held.Steady >= SteadyFrames && elapsed >= MinMs)) End();
    }

    /// <summary>A move the hold makes: the app's own; a scroll of the reader's under way goes on from the same rows.</summary>
    private void Move(ScrollViewer scroller, Action move)
    {
        var before = scroller.VerticalOffset;
        _follow.Programmatic(() =>
        {
            move();
            _transcript.UpdateLayout();
        });
        if (_follow.IsUserScrolling && Math.Abs(scroller.VerticalOffset - before) > 0.1)
            _follow.Send(new TranscriptFollow.Event.EarlierRowsShifted(scroller.VerticalOffset - before));
    }

    /// <summary>The row's container, laid out first if it is outside what the panel has realized.</summary>
    public FrameworkElement? Container(object row)
    {
        if (_transcript.ItemContainerGenerator.ContainerFromItem(row) is FrameworkElement ready) return ready;
        var index = _transcript.Items.IndexOf(row);
        if (index < 0 || Panel() is not { } panel) return null;
        panel.BringIndexIntoViewPublic(index);
        _transcript.UpdateLayout();
        return _transcript.ItemContainerGenerator.ContainerFromItem(row) as FrameworkElement;
    }

    /// <summary>The transcript's virtualizing panel.</summary>
    public VirtualizingStackPanel? Panel() => FindChild<VirtualizingStackPanel>(_transcript);

    private static T? FindChild<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) return found;
            if (FindChild<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    // MARK: Letting pages go while following

    /// <summary>Following at the end with no scroll of the reader's under way: a live window grown well past its cap (pages read
    /// earlier, then back down to the end) lets its oldest rows go — while a reply streams, not only when the next row comes.
    /// Returns whether it did.</summary>
    public bool TrimWhileFollowing<T>(TranscriptWindow<T>? window) where T : class
    {
        if (!_follow.Following || _follow.IsUserScrolling || window is not { IsLive: true }) return false;
        // (In lines: a run of tool calls folded into one line counts once.)
        if (window.Lines <= window.MaxRows + window.PageSize) return false;
        _follow.Programmatic(() =>
        {
            window.TrimTop(window.MaxRows);
            _transcript.UpdateLayout();
        });
        _follow.Pin();
        return true;
    }

    // MARK: Back to the newest page

    /// <summary>The newest page again (when the window stops short of it, or has grown past its cap), at its end and following:
    /// for the jump pill (<paramref name="sent"/> false) and the reader's own message. Animated unless the window moved (then the
    /// newest page is new rows, with nothing to glide through).</summary>
    public void ToLatest<T>(TranscriptWindow<T>? window, bool sent) where T : class
    {
        // What a click asked for is answered: rows laid out on the way are not something the reader opened.
        _follow.ExpansionHandled();
        // Rows held in place for a page that just came in would pull the transcript back from where it is going.
        End();
        var moved = false;
        if (window is not null && (!window.IsLive || window.Lines > window.MaxRows))
        {
            _follow.Programmatic(() =>
            {
                window.ShowLatest();
                _transcript.UpdateLayout();
            });
            moved = true;
        }
        _follow.Send(new TranscriptFollow.Event.WindowChanged(window is not { IsLive: false }));
        _follow.Send(sent ? new TranscriptFollow.Event.UserSent() : new TranscriptFollow.Event.JumpRequested(), animated: !moved);
    }
}
