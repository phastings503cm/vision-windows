using Vision.App.Model;

namespace Vision.App.Tests;

/// <summary>The speaker beside a reply, and its right-click Read Aloud, wait until the reply is finished: the bubble receiving
/// streamed text is marked streaming until it closes (a tool call, the turn's end) or is dropped (a failed attempt).</summary>
public sealed class ReadAloudStreamingTests
{
    [Fact]
    public void AppendDeltaMarksTheBubbleStreamingUntilItEnds()
    {
        var chat = new SessionVM("c", "Chat", null);
        chat.AppendDelta("Hel");
        var first = Assert.IsType<MessageEntryVM>(chat.Entries[^1]);
        Assert.True(first.IsStreaming);
        chat.AppendDelta("lo");
        Assert.True(first.IsStreaming);
        Assert.Equal("Hello", first.Text);
        // A tool call closes the bubble.
        chat.StartTool("t1", "read_file", "README.md");
        Assert.False(first.IsStreaming);
        chat.FinishTool("t1", true, "Read", null);
        // The next text is a new bubble, streaming until the turn's end closes it.
        chat.AppendDelta("Done");
        var second = Assert.IsType<MessageEntryVM>(chat.Entries[^1]);
        Assert.NotSame(first, second);
        Assert.True(second.IsStreaming);
        chat.EndStreaming();
        Assert.False(second.IsStreaming);
        Assert.Null(chat.StreamingId);
    }

    [Fact]
    public void ADroppedAttemptLeavesNothingStreaming()
    {
        var chat = new SessionVM("c", "Chat", null);
        chat.AppendDelta("Partial");
        var partial = Assert.IsType<MessageEntryVM>(chat.Entries[^1]);
        chat.DropStreaming();
        Assert.DoesNotContain(partial, chat.Entries);
        Assert.Null(chat.StreamingId);
        chat.AppendDelta("Again");
        Assert.True(Assert.IsType<MessageEntryVM>(chat.Entries[^1]).IsStreaming);
    }

    [Fact]
    public void ARepliedMessageFromTheLogIsNeverStreaming()
    {
        var chat = new SessionVM("c", "Chat", null);
        chat.AppendMessage(MessageRole.Assistant, "From an earlier session.");
        Assert.False(Assert.IsType<MessageEntryVM>(chat.Entries[^1]).IsStreaming);
    }
}
