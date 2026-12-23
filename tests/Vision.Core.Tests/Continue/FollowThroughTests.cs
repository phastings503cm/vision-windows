using Vision.Core;
using Xunit;

namespace Vision.Core.Tests.Continue;

// The backstop for a small model that says what it will do and stops: the reply reads as unfinished, the engine asks
// for the call, and a reply that hands the turn back is left alone. The same rules as Vision for macOS's
// FollowThroughTests.

public class FollowThroughTests
{
    // MARK: What counts as stopping short

    [Fact]
    public void AnAnnouncedNextStepWithNoCallIsAGap()
    {
        var gap = FollowThrough.Find("Let me take a screenshot to check the window.", null, workedWithTools: true);
        Assert.IsType<FollowThrough.Gap.Announced>(gap);
    }

    [Fact]
    public void AChatReplyThatIsNotAnAnnouncementIsTheEnd()
    {
        Assert.Null(FollowThrough.Find("The capital of France is Paris.", null, workedWithTools: false));
    }

    [Fact]
    public void AQuestionBackToTheUserIsTheEnd()
    {
        Assert.Null(FollowThrough.Find("Should I delete the old files?", null, workedWithTools: true));
        Assert.Null(FollowThrough.Find("I've finished the refactor. Would you like me to run the tests?", null, workedWithTools: true));
    }

    [Fact]
    public void WaitingOnABackgroundAgentIsTheEnd()
    {
        Assert.Null(FollowThrough.Find("I'll pick up the results when the agent finishes.", null, workedWithTools: true));
        Assert.Null(FollowThrough.Find("Once the build finishes I'll run the tests.", null, workedWithTools: true));
    }

    [Fact]
    public void AnAnnouncementBeforeWorkingWithToolsOnlyCountsOnAColon()
    {
        // In a plain chat, "I'll write that up" is conversation; ending on a colon is a call that never came.
        Assert.Null(FollowThrough.Find("I'll write that up for you.", null, workedWithTools: false));
        var gap = FollowThrough.Find("Here is the plan:", null, workedWithTools: false);
        Assert.Null(gap); // no announcement verb, so nothing to nudge
        Assert.IsType<FollowThrough.Gap.Announced>(FollowThrough.Find("Let me check:", null, workedWithTools: false));
    }

    [Fact]
    public void AToolCallWrittenAsTextIsAGap()
    {
        var gap = FollowThrough.Find("<tool_call>{\"name\": \"read_file\"}</tool_call>", null, workedWithTools: true);
        Assert.IsType<FollowThrough.Gap.UnreadableToolCall>(gap);
    }

    [Fact]
    public void ToolCallMarkupInsideCodeIsOnlyTalkAboutTheFormat()
    {
        var reply = "Send it like this:\n```\n<tool_call>{\"name\": \"read_file\"}</tool_call>\n```";
        Assert.Null(FollowThrough.Find(reply, null, workedWithTools: true));
    }

    [Fact]
    public void ACutOffReplyIsAGap()
    {
        Assert.IsType<FollowThrough.Gap.CutOff>(FollowThrough.Find("", "length", workedWithTools: true));
        Assert.IsType<FollowThrough.Gap.CutOff>(FollowThrough.Find("", "max_tokens", workedWithTools: true));
    }

    [Fact]
    public void AReplyEndingInCodeIsTheEnd()
    {
        Assert.Null(FollowThrough.Find("Here it is:\n```js\nconsole.log(1)\n```", null, workedWithTools: true));
    }

    [Fact]
    public void ThinkingIsNotPartOfTheReplysClosingWords()
    {
        var reply = "<think>Let me look at the logs.</think>\nThe build passes and the tests are green.";
        Assert.Null(FollowThrough.Find(reply, null, workedWithTools: true));
    }

    [Fact]
    public void AnnouncementWithMarkdownDecorationIsRead()
    {
        var gap = FollowThrough.Find("Great, now let's run the tests.", null, workedWithTools: true);
        Assert.IsType<FollowThrough.Gap.Announced>(gap);
    }

    // MARK: The nudge

    [Fact]
    public void TheNudgeSaysWhatHappenedAndIsNotTheUsersWords()
    {
        var gap = FollowThrough.Find("Let me take a screenshot.", null, workedWithTools: true)!;
        var nudge = FollowThrough.Nudge(gap);
        Assert.Contains("Automatic message, not from the user", nudge);
        Assert.Contains("take a screenshot", nudge);
        Assert.Contains("make the call now", nudge);
    }

    [Fact]
    public void EachKindOfGapHasItsOwnNudge()
    {
        Assert.Contains("written as text", FollowThrough.Nudge(new FollowThrough.Gap.UnreadableToolCall()));
        Assert.Contains("output-token limit", FollowThrough.Nudge(new FollowThrough.Gap.CutOff()));
    }

    [Fact]
    public void TheBudgetsAreTheMacs()
    {
        Assert.Equal(2, FollowThrough.MaxInARow);
        // No total for a run any more (a chat has no step cap): an answer that is only long gets ten in a row.
        Assert.Equal(10, FollowThrough.MaxCutOffInARow);
    }

    [Fact]
    public void WorkingRulesCarryBothBlocks()
    {
        Assert.Contains("Saying what you will do is not doing it", WorkingRules.Persistence);
        Assert.Contains("coordinates: \"picture\"", WorkingRules.Screen);
    }
}
