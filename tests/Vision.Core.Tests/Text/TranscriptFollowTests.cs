namespace Vision.Core.Tests;

/// <summary>The transcript follows its newest output until the person scrolls away from the end, and only then (Vision for
/// macOS 0.22).</summary>
public sealed class TranscriptFollowTests
{
    private const double T = TranscriptFollow.Threshold;

    /// <summary>At the end of content <paramref name="height"/> px tall, with <paramref name="visible"/> px on screen,
    /// scrolled up <paramref name="up"/> px.</summary>
    private static TranscriptFollow.Position At(double up, double height = 2_000, double visible = 500) => new(height - visible - up, up);

    // MARK: The rules

    [Fact]
    public void FollowingIsOnByDefaultAndContentGrowthPins()
    {
        var follow = new TranscriptFollow();
        Assert.True(follow.Following);
        Assert.True(follow.Handle(TranscriptFollow.Event.ContentChanged));
        Assert.True(follow.Following);
    }

    [Fact]
    public void ContentGrowingAndOurOwnScrollsNeverBreakAway()
    {
        var follow = new TranscriptFollow();
        for (var i = 0; i < 1_000; i++)
        {
            Assert.True(follow.Handle(TranscriptFollow.Event.ContentChanged));
            Assert.False(follow.Handle(TranscriptFollow.Event.Programmatic));
        }
        Assert.True(follow.Following);
    }

    [Fact]
    public void OurOwnScrollDoesNotResumeFollowingEither()
    {
        var follow = new TranscriptFollow();
        follow.Handle(TranscriptFollow.Event.Scrolled(At(400)));
        Assert.False(follow.Following);
        Assert.False(follow.Handle(TranscriptFollow.Event.Programmatic));
        Assert.False(follow.Following);
    }

    [Fact]
    public void ScrollingAwayPastTheThresholdBreaksAwayAndNewOutputLeavesTheReaderThere()
    {
        var follow = new TranscriptFollow();
        follow.Handle(TranscriptFollow.Event.Began(At(0)));
        follow.Handle(TranscriptFollow.Event.Scrolled(At(T + 1)));
        Assert.False(follow.Following);
        Assert.False(follow.Handle(TranscriptFollow.Event.Ended(At(300))));
        Assert.False(follow.Handle(TranscriptFollow.Event.ContentChanged));
        Assert.False(follow.Following);
    }

    [Fact]
    public void ANudgeWithinTheThresholdKeepsFollowingAndSettlesBack()
    {
        var follow = new TranscriptFollow();
        follow.Handle(TranscriptFollow.Event.Began(At(0)));
        follow.Handle(TranscriptFollow.Event.Scrolled(At(20)));
        Assert.True(follow.Following);
        Assert.True(follow.Handle(TranscriptFollow.Event.Ended(At(T))));
        Assert.True(follow.Following);
    }

    [Fact]
    public void NothingPinsWhileThePersonIsScrolling()
    {
        var follow = new TranscriptFollow();
        follow.Handle(TranscriptFollow.Event.Began(At(0)));
        Assert.True(follow.IsUserScrolling);
        Assert.False(follow.Handle(TranscriptFollow.Event.ContentChanged));
        Assert.True(follow.Following);
        Assert.True(follow.Handle(TranscriptFollow.Event.Ended(At(5))));
        Assert.False(follow.IsUserScrolling);
        Assert.True(follow.Handle(TranscriptFollow.Event.ContentChanged));
    }

    [Fact]
    public void ContentGrowingDuringAShortNudgeIsNotABreakAway()
    {
        var follow = new TranscriptFollow();
        follow.Handle(TranscriptFollow.Event.Began(At(0)));
        // Moved up 10 px while the reply grew 600 below: 610 px from the real end.
        var grown = new TranscriptFollow.Position(1_500 - 10, 610);
        follow.Handle(TranscriptFollow.Event.Scrolled(grown));
        Assert.True(follow.Following);
        Assert.True(follow.Handle(TranscriptFollow.Event.Ended(grown)));
    }

    [Fact]
    public void MovingUpFarEnoughBreaksAwayEvenWhileTheReplyGrows()
    {
        var follow = new TranscriptFollow();
        follow.Handle(TranscriptFollow.Event.Began(At(0)));
        follow.Handle(TranscriptFollow.Event.Scrolled(new TranscriptFollow.Position(1_500 - 100, 400)));
        Assert.False(follow.Following);
    }

    [Fact]
    public void AGestureStartingWhileFollowingIsMeasuredFromTheEnd()
    {
        var follow = new TranscriptFollow();
        // A pin still to come left a 300 px gap: that gap is ours, so a 20 px nudge is still a nudge.
        follow.Handle(TranscriptFollow.Event.Began(At(300)));
        follow.Handle(TranscriptFollow.Event.Scrolled(At(320)));
        Assert.True(follow.Following);
        Assert.True(follow.Handle(TranscriptFollow.Event.Ended(At(320))));
    }

    [Fact]
    public void ScrollingBackNearTheEndResumes()
    {
        var follow = new TranscriptFollow();
        follow.Handle(TranscriptFollow.Event.Scrolled(At(800)));
        Assert.False(follow.Following);
        follow.Handle(TranscriptFollow.Event.Began(At(800)));
        follow.Handle(TranscriptFollow.Event.Scrolled(At(200)));
        Assert.False(follow.Following);
        follow.Handle(TranscriptFollow.Event.Scrolled(At(T - 1)));
        Assert.True(follow.Following);
        Assert.True(follow.Handle(TranscriptFollow.Event.Ended(At(T - 1))));
        Assert.True(follow.Handle(TranscriptFollow.Event.ContentChanged));
    }

    [Fact]
    public void OnceAwayOnlyTheRealDistanceCountsForComingBack()
    {
        var follow = new TranscriptFollow();
        follow.Handle(TranscriptFollow.Event.Scrolled(At(300)));
        follow.Handle(TranscriptFollow.Event.Began(new TranscriptFollow.Position(1_200, 300)));
        // Moved down 280 px, but the reply grew meanwhile: still 220 from the real end.
        follow.Handle(TranscriptFollow.Event.Scrolled(new TranscriptFollow.Position(1_480, 220)));
        Assert.False(follow.Following);
    }

    [Fact]
    public void SendingJumpingAndSwitchingChatsResumeAndPin()
    {
        foreach (var e in new[] { TranscriptFollow.Event.Sent, TranscriptFollow.Event.Jump, TranscriptFollow.Event.Switched })
        {
            var follow = new TranscriptFollow();
            follow.Handle(TranscriptFollow.Event.Began(At(0)));
            follow.Handle(TranscriptFollow.Event.Scrolled(At(900)));
            Assert.False(follow.Following);
            Assert.True(follow.Handle(e));
            Assert.True(follow.Following);
            Assert.False(follow.IsUserScrolling, $"{e.Kind} ends the scroll under way");
            Assert.True(follow.Handle(TranscriptFollow.Event.ContentChanged));
        }
    }

    [Fact]
    public void OneWheelNotchUpIsScrollingAway()
    {
        var follow = new TranscriptFollow();
        follow.Handle(TranscriptFollow.Event.Began(At(0)));
        follow.Handle(TranscriptFollow.Event.Scrolled(At(48)));
        Assert.False(follow.Handle(TranscriptFollow.Event.Ended(At(48))));
        Assert.False(follow.Following);
    }

    [Fact]
    public void AStrayEndChangesNothing()
    {
        var follow = new TranscriptFollow();
        Assert.False(follow.Handle(TranscriptFollow.Event.Ended(At(900))));
        Assert.True(follow.Following);
    }

    [Fact]
    public void ShowingARowElsewhereStopsFollowing()
    {
        var follow = new TranscriptFollow();
        Assert.False(follow.Handle(TranscriptFollow.Event.ShownElsewhere));
        Assert.False(follow.Following);
        Assert.False(follow.Handle(TranscriptFollow.Event.ContentChanged));
    }

    [Fact]
    public void OpeningSomethingThatPushesTheEndOutOfReachKeepsItInPlace()
    {
        var follow = new TranscriptFollow();
        Assert.False(follow.Handle(TranscriptFollow.Event.Expanded(At(600, height: 2_600))));
        Assert.False(follow.Following);
        Assert.False(follow.Handle(TranscriptFollow.Event.ContentChanged), "new output doesn't pull the opened card up");
    }

    [Fact]
    public void ASmallExpansionNearTheEndKeepsFollowingWithoutAJump()
    {
        var follow = new TranscriptFollow();
        Assert.False(follow.Handle(TranscriptFollow.Event.Expanded(At(20))));
        Assert.True(follow.Following);
        Assert.True(follow.Handle(TranscriptFollow.Event.ContentChanged));
    }

    // MARK: Telling the person's scrolling from layout

    [Fact]
    public void ContentAndPanelsChangingSizeAreLayout()
    {
        // A streamed chunk at the end, a panel opening (the viewport shrinks), rows re-measured above the view (the offset
        // moves with them and the distance to the end stays).
        Assert.Equal(TranscriptFollow.Cause.Layout, TranscriptFollow.Classify(0, 120, 0, At(120), userScrolling: false, contentAnnounced: true));
        Assert.Equal(TranscriptFollow.Cause.Layout, TranscriptFollow.Classify(0, 0, -200, At(200), userScrolling: false, contentAnnounced: false));
        Assert.Equal(TranscriptFollow.Cause.Layout, TranscriptFollow.Classify(-80, -80, 0, At(0), userScrolling: false, contentAnnounced: false));
        // A row folding while the next one streams in, in one pass: announced, so layout.
        Assert.Equal(TranscriptFollow.Cause.Layout, TranscriptFollow.Classify(-200, 100, 0, At(100), userScrolling: false, contentAnnounced: true));
        Assert.Equal(TranscriptFollow.Cause.None, TranscriptFollow.Classify(0, 0, 0, At(0), userScrolling: false, contentAnnounced: true));
    }

    [Fact]
    public void AnythingDuringTheirScrollIsTheirs()
    {
        Assert.Equal(TranscriptFollow.Cause.Gesture, TranscriptFollow.Classify(-40, 300, 0, At(340), userScrolling: true, contentAnnounced: true));
        Assert.Equal(TranscriptFollow.Cause.Gesture, TranscriptFollow.Classify(0, 300, 0, At(300), userScrolling: true, contentAnnounced: false));
    }

    [Fact]
    public void AMoveWithNoInputBehindItIsTheirsUnlessTheContentChanged()
    {
        // UI Automation or a screen reader moving the scrollbar: nothing changed size.
        Assert.Equal(TranscriptFollow.Cause.UnseenMove, TranscriptFollow.Classify(-600, 0, 0, At(600), userScrolling: false, contentAnnounced: false));
        // The same, with the virtualizing panel re-measuring the rows it brought into view on the way.
        Assert.Equal(TranscriptFollow.Cause.UnseenMove, TranscriptFollow.Classify(-600, 140, 0, At(740), userScrolling: false, contentAnnounced: false));
        // Our own scroll to the end moves down and changes no size: settled as a move that stays at the end.
        Assert.Equal(TranscriptFollow.Cause.UnseenMove, TranscriptFollow.Classify(300, 0, 0, At(0), userScrolling: false, contentAnnounced: true));
    }

    [Fact]
    public void AnUnseenMoveSettledAsAScrollBreaksAwayOrComesBack()
    {
        var follow = new TranscriptFollow();
        follow.Handle(TranscriptFollow.Event.Began(At(0)));
        follow.Handle(TranscriptFollow.Event.Scrolled(At(600)));
        Assert.False(follow.Handle(TranscriptFollow.Event.Ended(At(600))));
        Assert.False(follow.Following);
        follow.Handle(TranscriptFollow.Event.Began(At(600)));
        follow.Handle(TranscriptFollow.Event.Scrolled(At(0)));
        Assert.True(follow.Handle(TranscriptFollow.Event.Ended(At(0))));
        Assert.True(follow.Following);
    }
}
