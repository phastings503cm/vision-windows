namespace Vision.Core;

// MARK: - Following the latest output (Vision for macOS 0.22)
//
// The chat stays pinned to its end while output streams, until the person scrolls away themselves. Nothing the transcript
// does on its own (a reply growing, a picture loading, a card or panel opening, rows folding, our own scrolls) turns that
// off; scrolling back near the end, sending, Jump to latest and switching chats turn it back on. The view (ChatView) feeds
// this what happened and scrolls to the end when it says so.

/// <summary>Whether the transcript follows its newest output, and when to pin it to the end. No UI in it, so every rule is
/// tested. While a scroll of the person's is under way nothing pins (a pin would snatch it back), and how far they are from
/// the end is measured by how far <em>they</em> moved, not by how much the reply grew under them meanwhile.</summary>
public sealed class TranscriptFollow
{
    /// <summary>How close to the end, in pixels, still counts as "at the end": a nudge smaller than this settles back onto
    /// it, and scrolling back to within it follows again. (The Mac's is 48 pt; here it is under one notch of a mouse wheel,
    /// 48 px, so a single notch up reads as scrolling away.)</summary>
    public const double Threshold = 32;

    /// <summary>How long after the person opened something in the transcript (a tool card, Show more) its growth still
    /// counts as what they opened rather than new output.</summary>
    public static readonly TimeSpan OpenedWindow = TimeSpan.FromSeconds(1);

    /// <summary>Where the transcript is scrolled: how far the visible top is below the top of the content, and how far the
    /// visible bottom is above its end (0 at the very end).</summary>
    public readonly record struct Position(double OffsetFromTop, double DistanceFromBottom)
    {
        public static Position Of(double offset, double scrollableHeight) => new(offset, scrollableHeight - offset);
    }

    public enum EventKind
    {
        /// <summary>The person started scrolling (the wheel, the scrollbar, a scrolling key, the mouse going down in the
        /// transcript for a drag-select).</summary>
        UserScrollBegan,
        /// <summary>The person's scrolling moved the transcript to here.</summary>
        UserScrolled,
        /// <summary>The person's scrolling stopped here.</summary>
        UserScrollEnded,
        /// <summary>The content or the visible area changed size: a streamed chunk, a new row, a picture loading, a row
        /// folding, a panel opening, the window resizing.</summary>
        ContentChanged,
        /// <summary>Content grew right after the person opened something in the transcript (a tool card's output, a folded
        /// run of tool calls, Show more): it stays where it is instead of the end jumping up past it; if it pushed the end
        /// out of reach that is a break-away, as if they had scrolled.</summary>
        UserExpanded,
        /// <summary>We scrolled the transcript ourselves.</summary>
        ProgrammaticScroll,
        /// <summary>We showed a row away from the end on purpose (Find, a prompt from the timeline, a page coming in).</summary>
        ShownElsewhere,
        /// <summary>The person sent a message (or steered the running turn, or added a task).</summary>
        UserSent,
        /// <summary>The person pressed Jump to latest.</summary>
        JumpRequested,
        /// <summary>Another chat is shown, or the shown one finished loading.</summary>
        ChatSwitched,
    }

    public readonly record struct Event(EventKind Kind, Position At = default)
    {
        public static Event Began(Position at) => new(EventKind.UserScrollBegan, at);
        public static Event Scrolled(Position at) => new(EventKind.UserScrolled, at);
        public static Event Ended(Position at) => new(EventKind.UserScrollEnded, at);
        public static Event Expanded(Position at) => new(EventKind.UserExpanded, at);
        public static readonly Event ContentChanged = new(EventKind.ContentChanged);
        public static readonly Event Programmatic = new(EventKind.ProgrammaticScroll);
        public static readonly Event ShownElsewhere = new(EventKind.ShownElsewhere);
        public static readonly Event Sent = new(EventKind.UserSent);
        public static readonly Event Jump = new(EventKind.JumpRequested);
        public static readonly Event Switched = new(EventKind.ChatSwitched);
    }

    /// <summary>A scroll the person is making right now: where it started, and whether we were following then.</summary>
    public readonly record struct Gesture(Position Start, bool WasFollowing);

    public bool Following { get; private set; } = true;
    public Gesture? Current { get; private set; }
    public bool IsUserScrolling => Current is not null;

    /// <summary>Applies an event; returns whether the transcript should be pinned to its end now.</summary>
    public bool Handle(Event e)
    {
        switch (e.Kind)
        {
            case EventKind.UserScrollBegan:
            {
                if (Current is not null) return false;
                var start = e.At;
                // While following, the transcript belongs at the end: a gap there now is ours (a pin still to come, a big row
                // that just landed), not the person's, so their scroll is measured from the end.
                if (Following) start = start with { DistanceFromBottom = Math.Min(start.DistanceFromBottom, 0) };
                Current = new Gesture(start, Following);
                return false;
            }
            case EventKind.UserScrolled:
                UserMoved(e.At);
                return false;
            case EventKind.UserScrollEnded:
                // A stray end (no scroll under way) changes nothing.
                if (Current is null) return false;
                UserMoved(e.At);
                Current = null;
                // A nudge that stayed near the end settles back onto it.
                return Following;
            case EventKind.ContentChanged:
                return Following && Current is null;
            case EventKind.UserExpanded:
                Following = e.At.DistanceFromBottom <= Threshold;
                if (Current is not null) Current = new Gesture(e.At, Following);
                return false;
            case EventKind.ProgrammaticScroll:
                return false;
            case EventKind.ShownElsewhere:
                Following = false;
                Current = null;
                _opened = null;
                return false;
            default:
                // Sent, Jump to latest, another chat. Rows loading on the way to the end are not something they opened.
                Following = true;
                Current = null;
                _opened = null;
                return true;
        }
    }

    // MARK: What the person opened

    /// <summary>Something the person just opened, and how tall the content was then; null when nothing is waiting to grow.</summary>
    private (double Extent, TimeSpan At)? _opened;

    /// <summary>Whether something the person opened is still waiting for its growth.</summary>
    public bool OpenedPending => _opened is not null;

    /// <summary>The person opened something in the transcript (a tool card's output, a folded run, Show more, a turn's
    /// files) while the content was <paramref name="extent"/> tall: the growth that comes with it is theirs to read.</summary>
    public void ReaderOpened(double extent, TimeSpan now) => _opened = (extent, now);

    /// <summary>The person closed something: the shrink is theirs, but nothing that grows after it is what they opened.</summary>
    public void ReaderClosed() => _opened = null;

    /// <summary>A layout pass changed the content's height to <paramref name="extent"/>: whether that is the growth of what
    /// the person just opened, to be applied as <see cref="Event.Expanded"/> where it left the transcript. The first change
    /// after an opening settles it (the opening lays out in the very next pass): theirs when the content is at least
    /// <see cref="Threshold"/> taller than when they opened it, within <see cref="OpenedWindow"/>. A smaller change, a
    /// shrink or a late one is layout, and a streamed row after it is never taken for theirs. (The Mac's heightAtClick.)</summary>
    public bool IsOpenedGrowth(double extent, TimeSpan now)
    {
        if (_opened is not { } opened) return false;
        _opened = null;
        return now - opened.At <= OpenedWindow && extent - opened.Extent >= Threshold;
    }

    /// <summary>How far from the end the person's own scrolling has taken them. When the scroll started while following,
    /// anything the content grew since is not theirs: what counts is the distance they started at plus how far they moved
    /// up. Once not following, only the real distance counts: to follow again they must come back down to the end.</summary>
    public static double EffectiveDistance(Position position, Gesture? gesture)
    {
        if (gesture is not { WasFollowing: true } g) return position.DistanceFromBottom;
        var movedUp = g.Start.OffsetFromTop - position.OffsetFromTop;
        return Math.Min(position.DistanceFromBottom, Math.Max(0, g.Start.DistanceFromBottom + movedUp));
    }

    private void UserMoved(Position position)
    {
        var now = EffectiveDistance(position, Current) <= Threshold;
        if (now == Following) return;
        Following = now;
        // The rest of the scroll is measured from here, by the rule for the new state.
        if (Current is not null) Current = new Gesture(position, now);
    }

    // MARK: Telling the person's scrolling from layout

    /// <summary>What moved the transcript, as far as one scroll-changed pass can tell.</summary>
    public enum Cause
    {
        /// <summary>Nothing moved or changed size.</summary>
        None,
        /// <summary>Part of a scroll the person is making (the wheel, the scrollbar, a key, a drag): even when rows laid out
        /// on the way changed the content's size in the same pass.</summary>
        Gesture,
        /// <summary>The person moved it with no input we saw (UI Automation or a screen reader setting the scrollbar, a
        /// control brought into view as it took focus): settled as a scroll of theirs that began and ended at once.</summary>
        UnseenMove,
        /// <summary>The content or the visible area changed size: never the person's, never breaks the pin.</summary>
        Layout,
    }

    /// <summary>Classifies one scroll-changed pass. <paramref name="contentAnnounced"/>: we know the content changed in this
    /// turn (a row added, a chunk streamed, rows folded), so a move that comes with a size change is layout. Without that, an
    /// upward move that leaves the transcript away from the end is the person's even when the content's size changed with it:
    /// a virtualizing panel re-measures the rows it brings into view, so a scroll of any size changes the extent too. (Layout
    /// that only grows or shrinks rows keeps the distance to the end, or moves the view down to it.)</summary>
    public static Cause Classify(double verticalChange, double extentChange, double viewportChange, Position position,
        bool userScrolling, bool contentAnnounced)
    {
        var resized = extentChange != 0 || viewportChange != 0;
        if (verticalChange == 0 && !resized) return Cause.None;
        if (userScrolling) return Cause.Gesture;
        if (!resized) return Cause.UnseenMove;
        if (!contentAnnounced && verticalChange < 0 && position.DistanceFromBottom > Threshold) return Cause.UnseenMove;
        return Cause.Layout;
    }
}
