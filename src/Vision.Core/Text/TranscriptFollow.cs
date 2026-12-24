namespace Vision.Core;

// MARK: - Following the transcript's newest output
//
// Vision for macOS 0.22/0.23 (TranscriptFollow.swift). A value with no UI in it, so every rule is unit-tested: whether the
// transcript follows its newest output, and when to pin it to the bottom. Following is on until the person scrolls away from
// the end themselves; nothing the transcript does on its own (a reply growing, a row folding, the app's own scrolls) ever
// turns it off. Scrolling back near the end, sending a message, the jump pill, switching chats and the transcript appearing
// turn it back on.
//
// While a scroll gesture is under way nothing pins (the person is moving the transcript; a pin would snatch it back), and how
// far they are from the end is measured by how far *they* moved, not by how much the reply grew under them meanwhile: a fast
// reply growing during a short nudge is not a break-away.

/// <summary>Whether the transcript follows its newest output, and when to pin it to the bottom. UI-thread only, like the view
/// that drives it.</summary>
public sealed record TranscriptFollow
{
    /// <summary>How close to the end still counts as "at the end", in pixels. A nudge smaller than this snaps back; scrolling
    /// back to within it resumes following. (The Mac uses 48 points; one default wheel notch on Windows is 48 pixels, so a
    /// single notch up must be past it, not a nudge that springs back.)</summary>
    public const double Threshold = 32;

    /// <summary>Where the transcript is scrolled: how far the visible top is below the top of the content (grows as you scroll
    /// down), and how far the visible bottom is above the end of the content (0 at the very end; negative past it).</summary>
    public readonly record struct Position(double OffsetFromTop, double DistanceFromBottom);

    /// <summary>A scroll the person is making right now: where it started, and whether the transcript was following then.</summary>
    public readonly record struct Gesture(Position Start, bool WasFollowing);

    /// <summary>What happened to the transcript.</summary>
    public abstract record Event
    {
        private Event() { }

        /// <summary>The person started scrolling (the wheel, a touchpad, the scrollbar, a scrolling key, the mouse held down).</summary>
        public sealed record UserScrollBegan(Position Position) : Event;
        /// <summary>The person's scrolling moved the transcript to here.</summary>
        public sealed record UserScrolled(Position Position) : Event;
        /// <summary>The person's scrolling stopped here.</summary>
        public sealed record UserScrollEnded(Position Position) : Event;
        /// <summary>The content grew or shrank: a streamed chunk, a new row, a row folding, the window resizing.</summary>
        public sealed record ContentChanged : Event;
        /// <summary>Content grew right after the person opened a row of the transcript (a tool card's output, a long message),
        /// with the mouse or from the keyboard: what they opened stays where it is instead of the end jumping up past it. If it
        /// pushed the end out of reach that's a break-away, as if they had scrolled.</summary>
        public sealed record UserExpanded(Position Position) : Event;
        /// <summary>The app scrolled the transcript itself.</summary>
        public sealed record ProgrammaticScroll : Event;
        /// <summary>A page of the chat came in (scrolled near an edge, or asked for). Never breaks away or resumes following;
        /// while following the end stays pinned in view as for any other growth.</summary>
        public sealed record EarlierRowsAdded : Event;
        /// <summary>To keep what is on screen in place as rows went in above it, the app moved the visible top this far further
        /// down the content. A scroll of the person's under way goes on from the same rows.</summary>
        public sealed record EarlierRowsShifted(double Distance) : Event;
        /// <summary>The person sent a message (or steered the running turn, or added to the chat's tasks).</summary>
        public sealed record UserSent : Event;
        /// <summary>The person clicked "Jump to latest".</summary>
        public sealed record JumpRequested : Event;
        /// <summary>Another chat is shown in the transcript.</summary>
        public sealed record ChatSwitched : Event;
        /// <summary>The transcript came on screen.</summary>
        public sealed record Appeared : Event;
        /// <summary>The app took the reader somewhere else in the chat (Find, a jump from Prompts): they read there, so the
        /// transcript stops following. (Windows only: the Mac's jumps go through its own window paging.)</summary>
        public sealed record BreakAway : Event;
        /// <summary>The transcript's window of rows reaches the chat's newest row, or (false) stops short of it — after a jump
        /// to an old row, or reading back past what a window holds. A window short of the end can't follow: its bottom is
        /// not the end of the chat. (Windows only.)</summary>
        public sealed record WindowChanged(bool EndInWindow) : Event;
    }

    /// <summary>Following is on until the person scrolls away from the end.</summary>
    public bool Following { get; private set; } = true;

    /// <summary>The person's scroll under way, if any.</summary>
    public Gesture? CurrentGesture { get; private set; }

    public bool IsUserScrolling => CurrentGesture is not null;

    /// <summary>The chat's newest row is in the transcript's window (see <see cref="Event.WindowChanged"/>).</summary>
    public bool EndInWindow { get; private set; } = true;

    /// <summary>Applies an event; returns whether the transcript should be pinned to the bottom now.</summary>
    public bool Handle(Event e)
    {
        switch (e)
        {
            case Event.UserScrollBegan began:
            {
                if (CurrentGesture is not null) return false;
                var start = began.Position;
                // While following, the transcript belongs at the end: any gap there now is ours (a pin still to come, an
                // animated jump on its way, a big row that just landed), not the person's, so their scroll is measured from
                // the end. Past it (negative) stays as it is.
                if (Following) start = start with { DistanceFromBottom = Math.Min(start.DistanceFromBottom, 0) };
                CurrentGesture = new Gesture(start, Following);
                return false;
            }
            case Event.UserScrolled scrolled:
                UserMoved(scrolled.Position);
                return false;
            case Event.UserScrollEnded ended:
                // A stray end (no gesture under way) changes nothing.
                if (CurrentGesture is null) return false;
                UserMoved(ended.Position);
                CurrentGesture = null;
                // A nudge that stayed near the end settles back onto it.
                return Following;
            case Event.ContentChanged or Event.EarlierRowsAdded:
                return Following && CurrentGesture is null;
            case Event.UserExpanded expanded:
                Following = EndInWindow && expanded.Position.DistanceFromBottom <= Threshold;
                // The gesture it came with (if still open) is measured from here, by the rule for the state it left us in.
                if (CurrentGesture is not null) CurrentGesture = new Gesture(expanded.Position, Following);
                return false;
            case Event.ProgrammaticScroll:
                return false;
            case Event.EarlierRowsShifted shifted:
                if (CurrentGesture is { } moved)
                    CurrentGesture = moved with { Start = moved.Start with { OffsetFromTop = moved.Start.OffsetFromTop + shifted.Distance } };
                return false;
            case Event.UserSent or Event.JumpRequested or Event.ChatSwitched or Event.Appeared:
                Following = true;
                CurrentGesture = null;
                return true;
            case Event.BreakAway:
                Following = false;
                CurrentGesture = null;
                return false;
            case Event.WindowChanged window:
                EndInWindow = window.EndInWindow;
                if (EndInWindow || !Following) return false;
                // The end left the window under the reader: they are reading, not following (a scroll under way goes on,
                // measured by the real distance from here).
                Following = false;
                if (CurrentGesture is { } open) CurrentGesture = open with { WasFollowing = false };
                return false;
            default:
                return false;
        }
    }

    /// <summary>How far from the end the person's own scrolling has taken them. When the gesture started while following,
    /// the transcript was (about) at the end, and anything it grew since is not theirs: what counts is the distance they
    /// started at plus how far they moved up. Once they are not following, only the real distance counts: to resume they must
    /// actually come back down to the end.</summary>
    public static double EffectiveDistance(Position position, Gesture? gesture)
    {
        if (gesture is not { WasFollowing: true } started) return position.DistanceFromBottom;
        var movedUp = started.Start.OffsetFromTop - position.OffsetFromTop;
        return Math.Min(position.DistanceFromBottom, Math.Max(0, started.Start.DistanceFromBottom + movedUp));
    }

    /// <summary>Whether a user-role row is one the app sent on the person's behalf (a /goal round, background agents
    /// finishing, a queued task starting or resuming). Those show as the user's but nobody sent them, so they don't pull
    /// someone reading further up back to the end.</summary>
    public static bool IsAutomaticPrompt(string text) =>
        PromptTimeline.Continuations.Any(prefix => text.StartsWith(prefix, StringComparison.Ordinal))
        || text.StartsWith(QueueKickoff, StringComparison.Ordinal);

    /// <summary>A queued task starting: "🚀 queue: ship it".</summary>
    public const string QueueKickoff = "🚀 queue: ";

    private void UserMoved(Position position)
    {
        var now = EndInWindow && EffectiveDistance(position, CurrentGesture) <= Threshold;
        if (now == Following) return;
        Following = now;
        // Measure the rest of the gesture from here, by the rule for the new state.
        if (CurrentGesture is not null) CurrentGesture = new Gesture(position, now);
    }
}
