namespace Vision.Core.Tests;

/// <summary>Ported from StatusReplyTests.swift: asking a busy run how it is going — the status reply's request, and how its
/// answer is read.</summary>
public sealed class StatusReplyTests
{
    [Fact]
    public void TheRequestCarriesTheRunAndTheMessageWithNoTools()
    {
        var context = new StatusReply.Context("Add a totals row", TimeSpan.FromSeconds(200), ["[done] Read report.py"],
            ["Run pytest — 3 failed"], ("Run swift test", 95), "how is it going?");
        var request = StatusReply.Request(context, "qwen4-35b-a3b");
        Assert.Empty(request.Tools);
        Assert.Equal("qwen4-35b-a3b", request.Model);
        Assert.Equal(StatusReply.MaxTokens, request.MaxTokens);
        Assert.Equal(ThinkingLevel.Off, request.Thinking);
        var message = Assert.Single(request.Messages);
        Assert.Equal(MessageRole.User, message.Role);
        foreach (var piece in new[] { "Add a totals row", "3 min", "[done] Read report.py", "Run pytest — 3 failed",
                                      "Run swift test (for 1 min)", "how is it going?" })
            Assert.Contains(piece, message.Content);
        Assert.Contains("ANSWERED", request.SystemPrompt);
        Assert.StartsWith(StatusReply.PromptStart, request.SystemPrompt);
        Assert.Contains("will pick it up at its next step", request.SystemPrompt);
    }

    [Fact]
    public void ARunThatTakesNoMessagesSaysWhereAChangeGoes()
    {
        var context = new StatusReply.Context("Task A", TimeSpan.FromSeconds(30), [], [], null, "use tabs", CanRelay: false);
        var request = StatusReply.Request(context, "m");
        Assert.Contains("The agent can't take messages during this run.", request.SystemPrompt);
        Assert.Contains("goes on this chat's task list", request.SystemPrompt);
        var text = request.Messages[0].Content!;
        Assert.Contains("Working for 30s.", text);
        Assert.DoesNotContain("To-do list", text);
        Assert.DoesNotContain("Recent activity", text);
        Assert.DoesNotContain("Running now", text);
    }

    [Fact]
    public void OnlyTheLatestStepsAreSentAndLongTextIsClipped()
    {
        var steps = Enumerable.Range(1, 30).Select(i => $"Step {i}").ToList();
        var context = new StatusReply.Context(new string('x', 2_000), TimeSpan.FromSeconds(3_900), [], steps, null, "status?");
        var text = StatusReply.Request(context, "m").Messages[0].Content!;
        Assert.Contains("Recent activity (oldest first, 6 earlier steps left out):", text);
        Assert.DoesNotContain("- Step 6\n", text);
        Assert.Contains("- Step 7\n", text);
        Assert.Contains("- Step 30", text);
        Assert.Contains(new string('x', 1_200) + "…", text);
        Assert.DoesNotContain(new string('x', 1_201), text);
        Assert.Contains("Working for 1 h 05 min.", text);
    }

    [Fact]
    public void DurationsReadLikeTheMac()
    {
        Assert.Equal("0s", StatusReply.Duration(TimeSpan.FromSeconds(-3)));
        Assert.Equal("40s", StatusReply.Duration(TimeSpan.FromSeconds(40)));
        Assert.Equal("1 min", StatusReply.Duration(TimeSpan.FromSeconds(95)));
        Assert.Equal("59 min", StatusReply.Duration(TimeSpan.FromSeconds(3_599)));
        Assert.Equal("2 h 00 min", StatusReply.Duration(TimeSpan.FromHours(2)));
    }

    [Fact]
    public void TheVerdictLineDecidesWhetherTheAgentStillGetsTheMessage()
    {
        Assert.Equal(new StatusReply.Answer(false, "I'm running the tests — 2 min in."),
            StatusReply.Read("ANSWERED\nI'm running the tests — 2 min in."));
        Assert.Equal(new StatusReply.Answer(true, "Got it — I'll switch to the other table at my next step."),
            StatusReply.Read("RELAY: Got it — I'll switch to the other table at my next step."));
        Assert.Equal(new StatusReply.Answer(false, "Build is done."), StatusReply.Read("<think>hmm</think>\nANSWERED — Build is done."));
        // No verdict: the safe way, the agent still gets it.
        Assert.Equal(new StatusReply.Answer(true, "Tests are running."), StatusReply.Read("Tests are running."));
        Assert.Null(StatusReply.Read("ANSWERED\n  "));
        Assert.Null(StatusReply.Read(""));
        // Read whatever case the model wrote the word in.
        Assert.Equal(new StatusReply.Answer(false, "Still going."), StatusReply.Read("Answered: Still going."));
    }

    [Fact]
    public void TheRelayNoteQuotesTheAnswerAndComesOffAgain()
    {
        var note = StatusReply.RelayNote("I'll do that at my next step.");
        Assert.Equal("(While you were busy, the user was told: \"I'll do that at my next step.\" — act on the message; don't repeat that.)", note);
        Assert.Equal("and the README", StatusReply.WithoutRelayNote("and the README\n\n" + note));
        Assert.Equal("plain words", StatusReply.WithoutRelayNote("plain words"));
        Assert.Contains(new string('a', 400) + "…\"", StatusReply.RelayNote(new string('a', 500)));
    }
}
