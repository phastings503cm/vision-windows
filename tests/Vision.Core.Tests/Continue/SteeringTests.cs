using Vision.Core;
using Xunit;

namespace Vision.Core.Tests.Continue;

// A message sent into a run that is already working: it is read at the run's next step, once, and what never reached the
// model goes back to the caller. The same shape and words as Vision for macOS's SteeringTests.

public class SteeringTests
{
    [Fact]
    public void APostedMessageIsWaitingWithAHandle()
    {
        var inbox = new SteeringInbox();
        Assert.False(inbox.HasWaiting);
        var message = inbox.Post("  use the other table  ");
        Assert.True(inbox.HasWaiting);
        Assert.Equal(1, inbox.Count);
        Assert.Equal("use the other table", message.Text);
        Assert.Equal(12, message.Id.Length);
    }

    [Fact]
    public void WaitingMessagesSnapshotLeavesThemInPlace()
    {
        var inbox = new SteeringInbox();
        var changes = 0;
        inbox.Changed += () => changes++;
        inbox.Post("also do the docs");
        inbox.Post("and the tests");

        Assert.Equal(["also do the docs", "and the tests"], inbox.WaitingMessages.Select(m => m.Text));
        Assert.Equal(2, inbox.Count);
        Assert.Equal(["also do the docs", "and the tests"], inbox.Deliver().Select(m => m.Text));
        Assert.Empty(inbox.WaitingMessages);
        // Each post and the delivery said so (what is kept on disk follows them).
        Assert.Equal(3, changes);
        inbox.Clear();
        Assert.Equal(3, changes);
        inbox.Post("one more");
        Assert.Single(inbox.TakeRemaining());
        Assert.Equal(5, changes);
    }

    [Fact]
    public void DeliveringTakesEverythingOnce()
    {
        var inbox = new SteeringInbox();
        var read = new List<string>();
        inbox.OnDelivered = m => read.Add(m.Text);
        inbox.Post("first");
        inbox.Post("second");

        var taken = inbox.Deliver();
        Assert.Equal(["first", "second"], taken.Select(m => m.Text));
        Assert.Equal(["first", "second"], read);
        Assert.False(inbox.HasWaiting);
        Assert.Empty(inbox.Deliver());
    }

    [Fact]
    public void WhatNeverReachedTheModelGoesBackToTheCaller()
    {
        var inbox = new SteeringInbox();
        inbox.Post("too late");
        var remaining = inbox.TakeRemaining();
        Assert.Equal("too late", Assert.Single(remaining).Text);
        Assert.False(inbox.HasWaiting);
    }

    [Fact]
    public void TheWrapCarriesTheUsersWordsAndTheGuidance()
    {
        var wrapped = SteeringInbox.Wrap(["actually, use the other table", "and keep the old rows"]);
        Assert.StartsWith(SteeringInbox.Header, wrapped);
        Assert.Contains("actually, use the other table", wrapped);
        Assert.Contains("and keep the old rows", wrapped);
        Assert.EndsWith(SteeringInbox.Guidance, wrapped);
    }

    [Fact]
    public void UnwrapGivesTheUsersOwnWordsBack()
    {
        var wrapped = SteeringInbox.Wrap(["change the table name"]);
        Assert.Equal("change the table name", SteeringInbox.Unwrap(wrapped));
    }

    [Fact]
    public void UnwrapLeavesAnyOtherMessageAlone()
    {
        Assert.Null(SteeringInbox.Unwrap("just a normal prompt"));
        Assert.Null(SteeringInbox.Unwrap(null));
    }

    [Fact]
    public void ClearingDropsWhatIsWaiting()
    {
        var inbox = new SteeringInbox();
        inbox.Post("dropped");
        inbox.Clear();
        Assert.False(inbox.HasWaiting);
    }

    // Ported from StatusReplyTests.swift: a message a status reply answered is taken back; one it only acknowledged reaches the
    // agent with a note of what the user was told.
    [Fact]
    public void AnAnsweredMessageIsTakenBackAndARelayedOneCarriesANote()
    {
        var inbox = new SteeringInbox();
        var changes = 0;
        inbox.Changed += () => changes++;
        var asked = inbox.Post("how's it going?");
        var change = inbox.Post("use the other table");
        Assert.True(inbox.IsWaiting(asked.Id));
        Assert.True(inbox.Withdraw(asked.Id));
        Assert.False(inbox.Withdraw(asked.Id)); // gone once
        Assert.False(inbox.IsWaiting(asked.Id));
        Assert.Equal(3, changes); // two posts and the withdrawal: the copy kept on disk follows them
        Assert.True(inbox.Annotate(change.Id, StatusReply.RelayNote("Got it.")));
        var delivered = inbox.Deliver();
        Assert.Equal([change.Id], delivered.Select(m => m.Id));
        Assert.StartsWith("use the other table\n\n(While you were busy", delivered[0].Text);
        Assert.Equal("use the other table", StatusReply.WithoutRelayNote(delivered[0].Text));
        Assert.False(inbox.Annotate(change.Id, "late")); // already read by the agent
    }
}
