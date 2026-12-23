using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Vision.App.Views.Chat;

// MARK: - The end really being there (Vision for macOS 0.25, TranscriptScrollDriver.checkEnd)
//
// Pinned to the end, the last row must be there to see. The virtualizing panel's extent is partly its guess at the rows it hasn't
// measured, and when a chat is opened just as its rows arrive (read from disk, a long timeline replayed) the end it scrolls to can
// lie past everything it lays out: the transcript was an empty pane until something scrolled it. So a little after each pin the
// driver looks for the transcript's last row (the turn footer, always the last item) in view. One miss proves nothing — a reply that
// just grew a screenful has its end laid out on the next pass — so after a few misses in a row the transcript's rows are built
// afresh, as when the chat is first shown, and followed at their end again; a few rebuilds in a row that don't bring the end in, and
// it is left alone until the end is seen again or asked for (a send, the jump pill, another chat, the transcript shown again).

internal sealed partial class TranscriptScrollDriver
{
    /// <summary>How long after a pin the end is looked for: a few frames, for the panel to lay out what is there.</summary>
    public static readonly TimeSpan EndCheckDelay = TimeSpan.FromMilliseconds(100);
    /// <summary>Looks in a row that found the end missing before the rows are built afresh.</summary>
    public const int EndMissesBeforeRebuild = 3;
    /// <summary>After this many rebuilds in a row the end is left alone until it is seen again or asked for.</summary>
    public const int MaxRebuilds = 3;
    /// <summary>How far outside the visible area the end may be and still count as there (the space under the last row).</summary>
    private const double EndSlack = 40;

    private DispatcherTimer? _endTimer;
    private int _endMisses;
    private int _rebuilds;

    /// <summary>The transcript is pinned to an end that isn't there: build its rows afresh (and pin them again). Without it the end
    /// isn't looked for.</summary>
    public Action? Rebuild { get; set; }

    /// <summary>Rows are being held in place for a page that just came in (the end isn't where the transcript is meant to be).</summary>
    public Func<bool>? HoldingRows { get; set; }

    /// <summary>How many times in a row the rows were built afresh without the end coming into view.</summary>
    public int Rebuilds => _rebuilds;

    /// <summary>Whether the end of the content — the last item's row — is laid out and in view, give or take the space under it. An
    /// empty transcript has nothing missing.</summary>
    public bool EndInView
    {
        get
        {
            if (_scroller is not { } scroller || ItemsHost() is not { } panel || ItemsControl.GetItemsOwner(panel) is not { } owner) return false;
            var count = owner.Items.Count;
            if (count == 0) return true;
            if (owner.ItemContainerGenerator.ContainerFromIndex(count - 1) is not FrameworkElement { IsVisible: true } end
                || !scroller.IsAncestorOf(end)) return false;
            var top = end.TranslatePoint(new Point(0, 0), scroller).Y;
            return top + end.ActualHeight >= -EndSlack && top <= scroller.ViewportHeight + EndSlack;
        }
    }

    /// <summary>Back to the end, or a chat shown afresh: the rebuilds start counting again.</summary>
    private void EndLookedForAfresh()
    {
        _rebuilds = 0;
        _endMisses = 0;
    }

    /// <summary>The end is looked for once the panel has had a few frames to lay out what is there.</summary>
    private void ScheduleEndCheck()
    {
        if (Rebuild is null || _scroller is not { } scroller) return;
        if (_endTimer is null)
        {
            _endTimer = new DispatcherTimer(DispatcherPriority.Background, scroller.Dispatcher) { Interval = EndCheckDelay };
            _endTimer.Tick += (_, _) =>
            {
                _endTimer!.Stop();
                CheckEnd();
            };
        }
        if (!_endTimer.IsEnabled) _endTimer.Start();
    }

    private void CheckEnd()
    {
        if (!State.Following || State.IsUserScrolling || _animating || HoldingRows?.Invoke() == true
            || _scroller is not { IsVisible: true } scroller || scroller.ViewportHeight <= 1)
        {
            _endMisses = 0;
            return;
        }
        if (EndInView)
        {
            _endMisses = 0;
            _rebuilds = 0;
            return;
        }
        // Not at the end of the content yet (it grew meanwhile): there first, and looked at again.
        if (Position() is { } position && Math.Abs(position.DistanceFromBottom) > 2)
        {
            Pin();
            return;
        }
        if (_rebuilds >= MaxRebuilds) return;
        _endMisses++;
        if (_endMisses < EndMissesBeforeRebuild)
        {
            ScheduleEndCheck();
            return;
        }
        _endMisses = 0;
        _rebuilds++;
        // (The rows built afresh are pinned, and the end looked for again, once they are laid out.)
        Rebuild?.Invoke();
    }
}
