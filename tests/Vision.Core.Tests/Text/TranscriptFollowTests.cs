namespace Vision.Core.Tests;

/// <summary>The transcript follows its newest output until the person scrolls away from the end, and only then (ported from
/// the Mac's TranscriptFollowTests "The rules", plus the follow cases of TranscriptWindowTests).</summary>
public sealed class TranscriptFollowTests
{
    private const double Threshold = TranscriptFollow.Threshold;

    /// <summary>At the end of content <paramref name="height"/> pixels tall, with <paramref name="visible"/> on screen, scrolled
    /// up <paramref name="up"/> pixels.</summary>
    private static TranscriptFollow.Position At(double up, double height = 2_000, double visible = 500) =>
        new(height - visible - up, up);

    private static TranscriptFollow.Event.UserScrollBegan Began(TranscriptFollow.Position p) => new(p);
    private static TranscriptFollow.Event.UserScrolled Scrolled(TranscriptFollow.Position p) => new(p);
    private static TranscriptFollow.Event.UserScrollEnded Ended(TranscriptFollow.Position p) => new(p);
    private static readonly TranscriptFollow.Event Content = new TranscriptFollow.Event.ContentChanged();
    private static readonly TranscriptFollow.Event Programmatic = new TranscriptFollow.Event.ProgrammaticScroll();

    [Fact]
    public void FollowingIsOnByDefaultAndContentGrowthPins()
    {
        var follow = new TranscriptFollow();
        Assert.True(follow.Following);
        Assert.True(follow.Handle(Content));
        Assert.True(follow.Following);
    }

    [Fact]
    public void ContentGrowingFasterThanAnyPinNeverBreaksAway()
    {
        var follow = new TranscriptFollow();
        // However much the reply grows and however our own scrolls go, only the person's scrolling turns it off.
        for (var i = 0; i < 1_000; i++)
        {
            Assert.True(follow.Handle(Content));
            Assert.False(follow.Handle(Programmatic));
        }
        Assert.True(follow.Following);
    }

    [Fact]
    public void OurOwnScrollsChangeNothing()
    {
        var follow = new TranscriptFollow();
        Assert.False(follow.Handle(Programmatic));
        Assert.True(follow.Following);
        follow.Handle(Scrolled(At(400)));
        Assert.False(follow.Following);
        Assert.False(follow.Handle(Programmatic));
        Assert.False(follow.Following); // a scroll of ours doesn't resume following either
    }

    [Fact]
    public void ScrollingAwayPastTheThresholdBreaksAway()
    {
        var follow = new TranscriptFollow();
        follow.Handle(Began(At(0)));
        follow.Handle(Scrolled(At(Threshold + 1)));
        Assert.False(follow.Following);
        Assert.False(follow.Handle(Ended(At(300)))); // no pin after scrolling away
        Assert.False(follow.Following);
        Assert.False(follow.Handle(Content)); // new output leaves the reader where they are
        Assert.False(follow.Following);
    }

    [Fact]
    public void ANudgeWithinTheThresholdKeepsFollowingAndSettlesBack()
    {
        var follow = new TranscriptFollow();
        follow.Handle(Began(At(0)));
        follow.Handle(Scrolled(At(20)));
        Assert.True(follow.Following);
        Assert.True(follow.Handle(Ended(At(Threshold)))); // pinned back to the end
        Assert.True(follow.Following);
    }

    [Fact]
    public void NothingPinsWhileThePersonIsScrolling()
    {
        var follow = new TranscriptFollow();
        follow.Handle(Began(At(0)));
        Assert.True(follow.IsUserScrolling);
        Assert.False(follow.Handle(Content)); // a pin mid-gesture would snatch the scroll back
        Assert.True(follow.Following);
        Assert.True(follow.Handle(Ended(At(5))));
        Assert.False(follow.IsUserScrolling);
        Assert.True(follow.Handle(Content));
    }

    [Fact]
    public void ContentGrowingDuringAShortNudgeIsNotABreakAway()
    {
        var follow = new TranscriptFollow();
        follow.Handle(Began(At(0, height: 2_000)));
        // The person moved up 10 pixels while the reply grew 600 below them: 610 pixels from the real end.
        var grown = new TranscriptFollow.Position(1_500 - 10, 610);
        follow.Handle(Scrolled(grown));
        Assert.True(follow.Following);
        Assert.True(follow.Handle(Ended(grown))); // it settles onto the new end
        Assert.True(follow.Following);
    }

    [Fact]
    public void MovingUpFarEnoughBreaksAwayEvenWhileTheReplyGrows()
    {
        var follow = new TranscriptFollow();
        follow.Handle(Began(At(0, height: 2_000)));
        follow.Handle(Scrolled(new TranscriptFollow.Position(1_500 - 100, 400)));
        Assert.False(follow.Following);
    }

    [Fact]
    public void ScrollingBackNearTheEndResumes()
    {
        var follow = new TranscriptFollow();
        follow.Handle(Scrolled(At(800)));
        Assert.False(follow.Following);
        follow.Handle(Began(At(800)));
        follow.Handle(Scrolled(At(200)));
        Assert.False(follow.Following);
        follow.Handle(Scrolled(At(Threshold - 1)));
        Assert.True(follow.Following);
        Assert.True(follow.Handle(Ended(At(Threshold - 1))));
        Assert.True(follow.Handle(Content));
    }

    [Fact]
    public void OnceAwayOnlyTheRealDistanceCountsForComingBack()
    {
        var follow = new TranscriptFollow();
        follow.Handle(Scrolled(At(300)));
        follow.Handle(Began(new TranscriptFollow.Position(1_200, 300)));
        // Moved down 280 pixels, but the reply grew meanwhile: still 220 from the real end.
        follow.Handle(Scrolled(new TranscriptFollow.Position(1_480, 220)));
        Assert.False(follow.Following);
    }

    [Fact]
    public void RubberBandingPastTheEndCountsAsAtTheEnd()
    {
        var follow = new TranscriptFollow();
        follow.Handle(Scrolled(At(500)));
        follow.Handle(Scrolled(At(-30)));
        Assert.True(follow.Following);
    }

    [Fact]
    public void SendingJumpingSwitchingAndAppearingResumeAndPin()
    {
        TranscriptFollow.Event[] events =
        [
            new TranscriptFollow.Event.UserSent(), new TranscriptFollow.Event.JumpRequested(),
            new TranscriptFollow.Event.ChatSwitched(), new TranscriptFollow.Event.Appeared(),
        ];
        foreach (var e in events)
        {
            var follow = new TranscriptFollow();
            follow.Handle(Scrolled(At(900)));
            Assert.False(follow.Following);
            Assert.True(follow.Handle(e), $"{e} pins");
            Assert.True(follow.Following, $"{e} resumes following");
            Assert.True(follow.Handle(Content));
        }
    }

    [Fact]
    public void SendingMidGestureEndsTheGesture()
    {
        var follow = new TranscriptFollow();
        follow.Handle(Began(At(0)));
        follow.Handle(Scrolled(At(400)));
        Assert.True(follow.Handle(new TranscriptFollow.Event.UserSent()));
        Assert.False(follow.IsUserScrolling);
        Assert.True(follow.Handle(Content));
    }

    [Fact]
    public void AGestureStartingWhileFollowingIsMeasuredFromTheEnd()
    {
        // A big row just landed (or an animated jump is still on its way) and the pin hasn't run yet: the transcript is 300
        // pixels short of the end when the person turns the wheel. That gap is ours, not theirs.
        var follow = new TranscriptFollow();
        var stale = At(300);
        follow.Handle(Began(stale));
        follow.Handle(Scrolled(stale));
        Assert.True(follow.Following); // touching the wheel mid-pin is not scrolling away
        Assert.True(follow.Handle(Ended(stale))); // it settles onto the end
        // From there, it is their own movement that counts.
        follow.Handle(Began(At(300)));
        follow.Handle(Scrolled(At(300 + Threshold + 1)));
        Assert.False(follow.Following);
    }

    [Fact]
    public void NotchByNotchScrollingInOneGestureAddsUp()
    {
        var follow = new TranscriptFollow();
        follow.Handle(Began(At(0)));
        for (var notch = 1; notch <= 3; notch++) follow.Handle(Scrolled(At(notch * 10)));
        Assert.True(follow.Following); // 30 pixels: still a nudge
        follow.Handle(Scrolled(At(40)));
        Assert.False(follow.Following); // four 10-pixel steps in one scroll are past the threshold
    }

    [Fact]
    public void PromptsTheAppSendsByItselfAreNotThePersonSending()
    {
        Assert.True(TranscriptFollow.IsAutomaticPrompt("↻ round 3: keep going"));
        Assert.True(TranscriptFollow.IsAutomaticPrompt("↻ round 4: recover and keep going"));
        Assert.True(TranscriptFollow.IsAutomaticPrompt("↻ validation: fix and check again (attempt 2)"));
        Assert.True(TranscriptFollow.IsAutomaticPrompt("🤖 Background agents finished — continuing"));
        Assert.True(TranscriptFollow.IsAutomaticPrompt("🚀 queue (resuming): ship it"));
        Assert.True(TranscriptFollow.IsAutomaticPrompt(TranscriptFollow.QueueKickoff + "ship it"));
        Assert.False(TranscriptFollow.IsAutomaticPrompt("Fix the build"));
        Assert.False(TranscriptFollow.IsAutomaticPrompt("🎯 /goal make the tests pass"));
        Assert.False(TranscriptFollow.IsAutomaticPrompt("round 2 please"));
    }

    [Fact]
    public void OpeningSomethingNearTheEndKeepsItInPlaceAndBreaksAway()
    {
        var follow = new TranscriptFollow();
        // A click starts a gesture at the end; the tool card it opened pushes the end 600 pixels down.
        follow.Handle(Began(At(0)));
        Assert.False(follow.Handle(new TranscriptFollow.Event.UserExpanded(At(600, height: 2_600))));
        Assert.False(follow.Following);
        // The click's gesture ending where it is doesn't snap back to the end.
        Assert.False(follow.Handle(Ended(At(600, height: 2_600))));
        Assert.False(follow.Following);
        // More output after that leaves the reader where they are.
        Assert.False(follow.Handle(Content));
    }

    [Fact]
    public void ASmallExpansionNearTheEndKeepsFollowingWithoutAJump()
    {
        var follow = new TranscriptFollow();
        Assert.False(follow.Handle(new TranscriptFollow.Event.UserExpanded(At(20))));
        Assert.True(follow.Following);
        Assert.True(follow.Handle(Content));
    }

    [Fact]
    public void AStrayEndChangesNothing()
    {
        var follow = new TranscriptFollow();
        Assert.False(follow.Handle(Ended(At(900))));
        Assert.True(follow.Following);
    }

    [Fact]
    public void EarlierRowsNeverChangeWhetherTheTranscriptFollows()
    {
        var added = new TranscriptFollow.Event.EarlierRowsAdded();
        // Following: the end stays pinned, and following stays on.
        var follow = new TranscriptFollow();
        Assert.True(follow.Handle(added));
        Assert.True(follow.Following);

        // Away, reading: no pin, still away (not a re-follow, however near the top or end).
        follow.Handle(Began(new TranscriptFollow.Position(1_500, 0)));
        follow.Handle(Ended(new TranscriptFollow.Position(40, 1_460)));
        Assert.False(follow.Following);
        for (var i = 0; i < 5; i++)
        {
            Assert.False(follow.Handle(added));
            Assert.False(follow.Following);
        }

        // Mid-gesture (the person is scrolling up into it): nothing pins, the gesture goes on as it was.
        follow.Handle(Began(new TranscriptFollow.Position(40, 1_460)));
        var gesture = follow.CurrentGesture;
        Assert.False(follow.Handle(added));
        Assert.Equal(gesture, follow.CurrentGesture);
        Assert.False(follow.Following);
    }

    [Fact]
    public void AShiftForRowsAboveCarriesAScrollUnderWayAlong()
    {
        var follow = new TranscriptFollow();
        follow.Handle(Began(new TranscriptFollow.Position(1_000, 0)));
        // A page went in above, and the visible top was moved 3,000 pixels down the content with the rows.
        Assert.False(follow.Handle(new TranscriptFollow.Event.EarlierRowsShifted(3_000)));
        Assert.True(follow.Following);
        Assert.Equal(4_000, follow.CurrentGesture?.Start.OffsetFromTop);
        // Then 60 pixels up among the same rows: past the threshold, reading.
        follow.Handle(Scrolled(new TranscriptFollow.Position(3_940, 60)));
        Assert.False(follow.Following);
        // With no scroll under way it changes nothing.
        var idle = new TranscriptFollow();
        Assert.False(idle.Handle(new TranscriptFollow.Event.EarlierRowsShifted(500)));
        Assert.Equal(new TranscriptFollow(), idle);
    }

    [Fact]
    public void AWindowShortOfTheEndNeverFollowsTillTheEndIsBackInIt()
    {
        // After a jump to an old row the window stops short of the newest row: its bottom is not the end of the chat.
        var follow = new TranscriptFollow();
        follow.Handle(Began(At(0)));
        Assert.False(follow.Handle(new TranscriptFollow.Event.WindowChanged(false)));
        Assert.False(follow.Following);
        Assert.True(follow.IsUserScrolling); // the scroll under way goes on
        Assert.False(follow.Handle(Ended(At(0)))); // at the window's bottom: still not following
        Assert.False(follow.Following);
        Assert.False(follow.Handle(new TranscriptFollow.Event.UserExpanded(At(0))));
        Assert.False(follow.Following);
        // The newest page again (Jump to latest): following, and coming down to the end follows as before.
        follow.Handle(new TranscriptFollow.Event.WindowChanged(true));
        Assert.True(follow.Handle(new TranscriptFollow.Event.JumpRequested()));
        follow.Handle(Scrolled(At(400)));
        Assert.False(follow.Following);
        follow.Handle(Scrolled(At(0)));
        Assert.True(follow.Following);
    }

    [Fact]
    public void ABreakAwayStopsFollowingAndEndsAScrollUnderWay()
    {
        // Find or a jump from Prompts took the reader to an old row: they read there.
        var follow = new TranscriptFollow();
        follow.Handle(Began(At(0)));
        Assert.False(follow.Handle(new TranscriptFollow.Event.BreakAway()));
        Assert.False(follow.Following);
        Assert.False(follow.IsUserScrolling);
        Assert.False(follow.Handle(Content));
        // Coming back down to the end by hand follows again.
        follow.Handle(Began(At(700)));
        Assert.True(follow.Handle(Ended(At(0))));
        Assert.True(follow.Following);
    }
}
