using Vision.App.Model;
using Vision.App.Views.Chat;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>"How's it going?" while the agent works (Vision for macOS 0.23, AppTransport.statusReply): a message the agent
/// hasn't read within a few seconds gets a quick answer from the chat's own model, right under it. A question is answered and
/// taken back from the inbox; a change is acknowledged and still reaches the agent, with a note of what the user was told. Runs
/// that take no messages (a task list) answer too, and a change typed there goes on the chat's task list. Ported from
/// SteeringHostTests.swift, with the host tests the Mac covers by hand.</summary>
public sealed class StatusReplyHostTests : RunControlHarness
{
    private static MessageEntryVM Bubble(SessionVM vm, string id) => vm.Entries.OfType<MessageEntryVM>().Single(m => m.Id == id);

    /// <summary>The entry right under <paramref name="id"/>, when it is a reply.</summary>
    private static MessageEntryVM? ReplyUnder(SessionVM vm, string id)
    {
        var index = vm.Entries.ToList().FindIndex(e => e.Id == id);
        return index >= 0 && index + 1 < vm.Entries.Count && vm.Entries[index + 1] is MessageEntryVM { Role: MessageRole.Assistant } reply
            ? reply
            : null;
    }

    private static void Quick(AgentHost host)
    {
        host.StatusReplyGrace = TimeSpan.FromMilliseconds(100);
        host.StatusReplyPoll = TimeSpan.FromMilliseconds(20);
    }

    // MARK: Where the answer goes

    [Fact]
    public void AStatusReplyGoesRightUnderTheQuestionAndTheWorkCarriesOnBelow()
    {
        var vm = new SessionVM("s", "Chat", null);
        vm.AppendMessage(MessageRole.User, "Add a totals row");
        vm.StartTool("t1", "run_shell_command", "dotnet test");
        vm.AppendSteering("q", "how's it going?", DateTimeOffset.Now);
        vm.AppendSteering("c", "and update the README", DateTimeOffset.Now);

        // Answered in full: the question is done and no longer waits for the agent.
        var reply = vm.AnswerSteering("q", "I'm running dotnet test, 2 min in.", relay: false);
        var ids = vm.Entries.Select(e => e.Id).ToList();
        Assert.Equal(ids.IndexOf("q") + 1, ids.IndexOf(reply!));
        Assert.Equal("answered", Bubble(vm, "q").Steering);
        Assert.Null(Bubble(vm, "q").SteeringNote); // no "Sent while working" label

        // Acknowledged but still for the agent: it keeps waiting.
        var acknowledged = vm.AnswerSteering("c", "I'll do that at my next step.", relay: true);
        Assert.Equal("sent", Bubble(vm, "c").Steering);
        Assert.Equal(vm.Entries.Select(e => e.Id).ToList().IndexOf("c") + 1, vm.Entries.Select(e => e.Id).ToList().IndexOf(acknowledged!));
        Assert.Null(vm.AnswerSteering("gone", "x", relay: false));
    }

    [Fact]
    public void AnAnsweredQuestionIsPartOfItsTurnOnDiskAndComesBackWithNoLabel()
    {
        var vm = new SessionVM("c", "Chat", null);
        vm.AppendMessage(MessageRole.User, "Add a totals row");
        vm.AppendStatusQuestion("q", "how's it going?", DateTimeOffset.Now);
        vm.AnswerSteering("q", "Running the tests.", relay: false);
        var rows = AgentHost.LogRows(vm.Entries, "c");
        Assert.Equal([false, true, false], rows.Select(r => r.Steered));
        Assert.Equal(AgentHost.StatusQuestionMark, rows[1].ArgSummary);
        Assert.Null(rows[0].ArgSummary);

        var again = new SessionVM("c", "Chat", null);
        again.AppendMessage(MessageRole.User, "Add a totals row");
        again.AppendAnsweredSteering("how's it going?", DateTimeOffset.Now);
        Assert.Equal("answered", again.Entries.OfType<MessageEntryVM>().Last().Steering);
        Assert.Null(again.Entries.OfType<MessageEntryVM>().Last().SteeringNote);
        // Not a prompt of its own: the turn's files stay under the prompt that started it.
        Assert.Equal(again.Entries[0].Id, again.LatestPromptId);
    }

    // MARK: What the model is told

    [Fact]
    public void TheStatusReplySeesThePromptTheStepsSinceAndTheCallRunningNow()
    {
        var vm = new SessionVM("s", "Chat", null);
        vm.AppendMessage(MessageRole.User, "an older prompt");
        vm.AppendMessage(MessageRole.User, "Add a totals row", DateTimeOffset.Now.AddSeconds(-200));
        vm.AddFinishedTool("t1", "read_file", "report.py", "120 lines", null, true, DateTimeOffset.Now);
        vm.AddFinishedTool("t2", "run_shell_command", "pytest", "", null, false, DateTimeOffset.Now);
        vm.AppendMessage(MessageRole.Assistant, "Found the table.");
        vm.AppendReadSteering("keep the old columns", DateTimeOffset.Now);
        // The agent wrote its plan (as todo_write does, AgentHost.PlanArrived): it is this turn's.
        vm.ApplyPlan([new TodoItem("1", "Read report.py", TodoStatus.Completed), new TodoItem("2", "Add the row", TodoStatus.InProgress),
                      new TodoItem("3", "Run the tests")]);
        vm.StartTool("t3", "run_shell_command", "dotnet test", DateTimeOffset.Now.AddSeconds(-95));

        var context = AgentHost.StatusContext(vm, "how is it going?", canRelay: true);
        Assert.Equal("Add a totals row", context.Task);
        Assert.InRange(context.Elapsed.TotalSeconds, 199, 230);
        Assert.Equal(["[done] Read report.py", "[doing] Add the row", "[todo] Run the tests"], context.Todos);
        Assert.Equal(["Read report.py — 120 lines", "Run pytest — FAILED: failed", "Said: Found the table.", "The user said: keep the old columns"],
            context.Steps);
        Assert.Equal("Run dotnet test", context.Running!.Value.Line);
        Assert.InRange(context.Running.Value.Seconds, 94, 120);
        Assert.Equal("how is it going?", context.Message);
        Assert.True(context.CanRelay);

        // A list left over from an earlier request isn't what the run is doing now (Vision for macOS 0.26, currentPlan).
        vm.BeginPlan(SessionVM.PlanPart.SetsAside);
        Assert.Empty(AgentHost.StatusContext(vm, "how is it going?", canRelay: true).Todos);
    }

    // MARK: A run that takes messages

    [Fact]
    public void AQuestionTheAgentHasntReadIsAnsweredAndTakenBack() => Run(async host =>
    {
        Quick(host);
        var release = new TaskCompletionSource();
        Server.Reset((_, n) => n == 1 ? new FakeReply.Gated(release.Task, "Working on it.") : new FakeReply.Text("Done."));
        Server.StatusScript = _ => new FakeReply.Text("ANSWERED\nI'm waiting on the model.");
        var vm = Chat(host);
        host.Send("Add a totals row", vm.Id);
        await WaitUntil("request in flight", () => Server.Seen.Count == 1 && vm.Running);
        var id = host.Steer(vm.Id, "how's it going?")!;
        Assert.NotNull(id);

        await WaitUntil("answered", () => ReplyUnder(vm, id) is not null);
        Assert.Equal("I'm waiting on the model.", ReplyUnder(vm, id)!.Text);
        Assert.Equal("answered", Bubble(vm, id).Steering);
        Assert.False(host.SteeringFor(vm.Id).IsWaiting(id));
        var asked = Assert.Single(Server.StatusSeen);
        Assert.Empty(asked.Tools);
        Assert.Contains("ANSWERED", asked.System);
        Assert.Contains("Add a totals row", asked.LastUser);
        Assert.Contains("how's it going?", asked.LastUser);
        // In the chat's log now: the question as part of the turn (not a message the agent read), then the answer.
        var rows = host.Log.LoadItems(vm.Id);
        var question = Assert.Single(rows, r => r.Text == "how's it going?");
        Assert.True(question.Steered);
        Assert.Equal(AgentHost.StatusQuestionMark, question.ArgSummary);
        Assert.Contains(rows, r => r is { Kind: "assistant", Text: "I'm waiting on the model." });

        release.SetResult();
        await WaitUntil("finished", () => !vm.Running);
        // The agent never got it: answered already.
        Assert.DoesNotContain(Server.Seen, s => s.AllUserText.Contains("how's it going?", StringComparison.Ordinal));

        // The next launch: still answered, with no label, and not a prompt of its own.
        var next = MakeHost();
        var reopened = next.Session(vm.Id)!;
        next.Hydrate(reopened);
        var back = reopened.Entries.OfType<MessageEntryVM>().Single(m => m.Text == "how's it going?");
        Assert.Equal("answered", back.Steering);
        Assert.Null(back.SteeringNote);
        Assert.Equal(reopened.Entries.OfType<MessageEntryVM>().First(m => m.IsUser).Id, reopened.LatestPromptId);
    });

    [Fact]
    public void AChangeIsAcknowledgedAndStillReachesTheAgentWithANote() => Run(async host =>
    {
        Quick(host);
        var release = new TaskCompletionSource();
        Server.Reset((_, n) => n == 1 ? new FakeReply.Gated(release.Task, "Working on it.") : new FakeReply.Text("Updated the README too."));
        Server.StatusScript = _ => new FakeReply.Text("RELAY\nI'll do that at my next step.");
        var vm = Chat(host);
        host.Send("Add a totals row", vm.Id);
        await WaitUntil("request in flight", () => Server.Seen.Count == 1 && vm.Running);
        var id = host.Steer(vm.Id, "and update the README")!;

        await WaitUntil("acknowledged", () => ReplyUnder(vm, id) is not null);
        Assert.Equal("I'll do that at my next step.", ReplyUnder(vm, id)!.Text);
        Assert.Equal("sent", Bubble(vm, id).Steering); // still for the agent
        Assert.True(host.SteeringFor(vm.Id).IsWaiting(id));

        release.SetResult();
        await WaitUntil("read by the agent", () => Server.Seen.Count >= 2);
        var next = Server.Seen[1].AllUserText;
        Assert.Contains("and update the README", next);
        Assert.Contains("(While you were busy, the user was told:", next);
        await WaitUntil("finished", () => !vm.Running);
        Assert.Equal("read", Bubble(vm, id).Steering);
        // The log keeps the user's own words, not the note for the agent.
        await WaitUntil("logged", () => host.Log.LoadItems(vm.Id).Any(r => r.Steered));
        var read = Assert.Single(host.Log.LoadItems(vm.Id), r => r.Steered);
        Assert.Equal("and update the README", read.Text);
        Assert.Null(read.ArgSummary);
    });

    [Fact]
    public void AnAcknowledgedChangeTheAgentNeverReadComesBackToTheBoxAsTheUserWroteIt() => Run(async host =>
    {
        Quick(host);
        Server.Reset((_, n) => n == 1 ? new FakeReply.Slow(TimeSpan.FromSeconds(10), "late") : new FakeReply.Text("Done."));
        Server.StatusScript = _ => new FakeReply.Text("RELAY\nI'll do that at my next step.");
        var vm = Chat(host);
        host.Send("Add a totals row", vm.Id);
        await WaitUntil("request in flight", () => Server.Seen.Count == 1 && vm.Running);
        var id = host.Steer(vm.Id, "and update the README")!;
        await WaitUntil("acknowledged", () => ReplyUnder(vm, id) is not null);

        host.StopSession(vm.Id);
        await WaitUntil("stopped", () => !vm.Running);
        // The note for the agent stays behind: the box gets the user's own words.
        Assert.Equal("and update the README", host.TakeReturnedDraft(vm.Id)?.Text);
    });

    [Fact]
    public void AStatusReplyThatFailsLeavesTheMessageForTheAgent() => Run(async host =>
    {
        Quick(host);
        var release = new TaskCompletionSource();
        Server.Reset((_, n) => n == 1 ? new FakeReply.Gated(release.Task, "Working on it.") : new FakeReply.Text("Done."));
        var vm = Chat(host);
        host.Send("Add a totals row", vm.Id);
        await WaitUntil("request in flight", () => Server.Seen.Count == 1 && vm.Running);
        var id = host.Steer(vm.Id, "how's it going?")!;
        await WaitUntil("asked", () => Server.StatusSeen.Count >= 1);
        await Task.Delay(200);
        Assert.Null(ReplyUnder(vm, id));
        Assert.Equal("sent", Bubble(vm, id).Steering);
        Assert.True(host.SteeringFor(vm.Id).IsWaiting(id));
        release.SetResult();
        await WaitUntil("read by the agent", () => Server.Seen.Count >= 2);
        Assert.Contains("how's it going?", Server.Seen[1].AllUserText);
        await WaitUntil("finished", () => !vm.Running);
    });

    [Fact]
    public void AMessageWithAFileIsLeftForTheAgent() => Run(async host =>
    {
        Quick(host);
        var release = new TaskCompletionSource();
        Server.Reset((_, n) => n == 1 ? new FakeReply.Gated(release.Task, "Working on it.") : new FakeReply.Text("Done."));
        Server.StatusScript = _ => new FakeReply.Text("ANSWERED\nNothing to see.");
        var vm = Chat(host);
        host.Send("Add a totals row", vm.Id);
        await WaitUntil("request in flight", () => Server.Seen.Count == 1 && vm.Running);
        var file = new MessageAttachment(AttachmentKind.File, "notes.txt", "the totals go last"u8.ToArray());
        var id = host.Steer(vm.Id, "does it look like this?", [file])!;
        await Task.Delay(400);
        Assert.Empty(Server.StatusSeen);
        Assert.True(host.SteeringFor(vm.Id).IsWaiting(id));
        release.SetResult();
        await WaitUntil("finished", () => !vm.Running);
    });

    // MARK: A run that takes no messages (a task list)

    [Fact]
    public void ATaskListRunAnswersHowItsGoingAndAChangeGoesOnTheTaskList() => Run(async host =>
    {
        var release = new TaskCompletionSource();
        Server.Reset((_, _) => new FakeReply.Gated(release.Task, "Done.\nGOAL_COMPLETE"));
        var vm = Chat(host);
        host.QueueAdd(vm.Id, "Task A");
        host.StartQueue(vm.Id);
        await WaitUntil("task running", () => Server.Seen.Count == 1 && vm.Running);
        Assert.False(host.AcceptsSteering(vm.Id));
        Assert.True(host.CanAnswerStatus(vm));
        int Tasks() => host.Queue.Tasks.Count(t => t.SessionId == vm.Id);
        Assert.Equal(1, Tasks());

        // A question: answered under it, nothing queued.
        Server.StatusScript = _ => new FakeReply.Text("ANSWERED\nI'm on the second task.");
        var asked = host.AskStatus(vm.Id, "how's it going?")!;
        Assert.Equal("answered", Bubble(vm, asked).Steering);
        await WaitUntil("answered", () => ReplyUnder(vm, asked) is not null);
        Assert.Equal("I'm on the second task.", ReplyUnder(vm, asked)!.Text);
        Assert.Contains("The agent can't take messages during this run.", Server.StatusSeen[0].System);
        Assert.Equal(1, Tasks());
        Assert.Contains(host.Log.LoadItems(vm.Id), r => r.Text == "how's it going?" && r.ArgSummary == AgentHost.StatusQuestionMark);

        // A change: acknowledged, and on the chat's task list to run once this one is done.
        Server.StatusScript = _ => new FakeReply.Text("RELAY\nIt'll wait until this run is done.");
        var change = host.AskStatus(vm.Id, "use tabs instead")!;
        await WaitUntil("acknowledged", () => ReplyUnder(vm, change) is not null);
        await WaitUntil("queued", () => host.Queue.Tasks.Any(t => t.SessionId == vm.Id && t.AsPrompt && t.Details == "use tabs instead"));
        Assert.DoesNotContain(host.Log.LoadItems(vm.Id), r => r.Text == "use tabs instead");

        // No answer: the bubble goes, and the words go on the task list.
        Server.StatusScript = _ => new FakeReply.Http(500, """{"error":{"message":"down"}}""");
        var failed = host.AskStatus(vm.Id, "and the docs")!;
        await WaitUntil("queued instead", () => host.Queue.Tasks.Any(t => t.SessionId == vm.Id && t.Details == "and the docs"));
        Assert.DoesNotContain(vm.Entries, e => e.Id == failed);
        Assert.Contains(AgentHost.StatusReplyFailedNotice, vm.Entries.OfType<MessageEntryVM>().Select(m => m.Text));

        host.StopQueue(vm.Id);
        release.SetResult();
    });

    [Fact]
    public void NothingIsAskedOfAChatThatIsntWorkingOrIsStopping() => Run(async host =>
    {
        var vm = Chat(host);
        Assert.False(host.CanAnswerStatus(vm));
        Assert.Null(host.AskStatus(vm.Id, "how's it going?"));
        var release = new TaskCompletionSource();
        Server.Reset((_, _) => new FakeReply.Gated(release.Task, "late"));
        host.Send("go", vm.Id);
        await WaitUntil("running", () => vm.Running && Server.Seen.Count == 1);
        Assert.True(host.CanAnswerStatus(vm));
        host.StopSession(vm.Id);
        Assert.False(host.CanAnswerStatus(vm));
        release.SetResult();
        await WaitUntil("stopped", () => !vm.Running);
    });

    // MARK: The composer

    [Fact]
    public void TheEmptyBoxSaysWhatTheRunTakes()
    {
        Assert.Equal("Ask the agent to do something — / for commands", ChatView.ComposerPlaceholder(false, false, false));
        Assert.Equal("The agent is stopping…", ChatView.ComposerPlaceholder(true, true, true));
        Assert.Equal("Ask how it's going, or add to what the agent is doing", ChatView.ComposerPlaceholder(true, false, true));
        Assert.Equal("Ask how it's going — this run takes no other messages", ChatView.ComposerPlaceholder(true, false, false));
        // A prompt whose line names a picture goes on the task list with it, rather than being answered without it.
        Assert.True(ChatView.CanBeStatusQuestion("how's it going?"));
        Assert.False(ChatView.CanBeStatusQuestion("why is this wrong?\n\nAttached image: C:\\shots\\a.png"));
        Assert.False(ChatView.CanBeStatusQuestion(""));
    }
}
