using System.IO;
using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>Run control and lifecycle, ported from Vision for macOS's RunControlTests: keeping the PC awake while anything
/// works, Force Stop and the run token, chats that need the user, the quit question, and what survives a quit (messages sent
/// into a turn, the "interrupted" mark).</summary>
public sealed class RunControlTests : RunControlHarness
{
    private string SteerFile(string chatId) => Path.Combine(Dir, "drafts", chatId + ".steer.txt");

    // MARK: Keeping the PC awake

    [Fact]
    public void WhatKeepsThePcAwake()
    {
        Assert.True(AgentHost.KeepsPcAwake(running: true, waitingForPermission: false, subagentsWorking: false, backgroundJobs: 0));
        // A turn only waiting for the user doesn't hold the PC up for hours.
        Assert.False(AgentHost.KeepsPcAwake(running: true, waitingForPermission: true, subagentsWorking: false, backgroundJobs: 0));
        Assert.True(AgentHost.KeepsPcAwake(running: true, waitingForPermission: true, subagentsWorking: true, backgroundJobs: 0));
        Assert.True(AgentHost.KeepsPcAwake(running: false, waitingForPermission: false, subagentsWorking: false, backgroundJobs: 1));
        Assert.False(AgentHost.KeepsPcAwake(running: false, waitingForPermission: false, subagentsWorking: false, backgroundJobs: 0));
    }

    [Fact]
    public void AnOrdinaryTurnHoldsItUntilItEnds() => Run(async host =>
    {
        var holds = new List<bool>();
        host.KeepAwakeSetterForTesting = holds.Add;
        host.WatchKeepAwake();
        Assert.False(host.IsKeepingAwake);
        Server.Reset((_, _) => new FakeReply.Slow(TimeSpan.FromMilliseconds(500), "Done."));
        var vm = Chat(host);
        host.Send("hi", vm.Id);
        await WaitUntil("running", () => vm.Running);
        Assert.True(host.IsKeepingAwake);
        await WaitUntil("finished", () => !vm.Running);
        await WaitUntil("let go", () => !host.IsKeepingAwake);
        Assert.Equal([true, false], holds);
    });

    [Fact]
    public void ATaskListHoldsItBetweenItsTasks() => Run(async host =>
    {
        host.WatchKeepAwake();
        Server.Reset((_, _) => new FakeReply.Slow(TimeSpan.FromMilliseconds(400), "Done.\nGOAL_COMPLETE"));
        var vm = Chat(host);
        host.QueueAdd(vm.Id, "Task A");
        host.StartQueue(vm.Id);
        // The list counts from the start, before its first task is running.
        Assert.True(host.NeedsToStayAwake);
        await WaitUntil("held", () => host.IsKeepingAwake);
        await WaitUntil("list done", () => !host.IsQueueRunning(vm.Id) && !host.IsQueueStopping(vm.Id));
        await WaitUntil("let go", () => !host.IsKeepingAwake);
    });

    [Fact]
    public void ATurnWaitingOnlyForPermissionLetsThePcSleep() => Run(async host =>
    {
        host.WatchKeepAwake();
        Server.Reset((seen, _) => AsksForACommand(seen, "Done."));
        var vm = host.NewSession(Project(), PermissionPreset.Plan);
        host.Send("run it", vm.Id);
        await WaitUntil("asked", () => vm.PendingGates.Count > 0);
        await WaitUntil("let go while waiting", () => !host.IsKeepingAwake);
        Assert.True(vm.Running);
        host.AnswerGate(vm.Id, vm.PendingGates[0].Id, allow: false);
        await WaitUntil("finished", () => !vm.Running);
    });

    // MARK: Force Stop and the run token

    [Fact]
    public void ForceStopIsOfferedTenSecondsAfterStop()
    {
        var asked = DateTimeOffset.Now;
        var vm = new SessionVM("c", "Chat", null) { Running = true, Stopping = true, StopRequestedAt = asked };
        Assert.Equal(TimeSpan.FromSeconds(10), AgentHost.ForceStopDelay);
        Assert.False(AgentHost.OffersForceStop(vm, asked.AddSeconds(9)));
        Assert.True(AgentHost.OffersForceStop(vm, asked.AddSeconds(10)));
        vm.Stopping = false;
        Assert.False(AgentHost.OffersForceStop(vm, asked.AddSeconds(30)));
    }

    [Fact]
    public void StopRemembersWhenItWasFirstPressed() => Run(async host =>
    {
        // A reply that ignores Stop until the test lets it come, the way a stuck tool would.
        var release = new TaskCompletionSource();
        Server.Reset((_, _) => new FakeReply.Gated(release.Task, "late"));
        host.HttpHandlerForTesting = new IgnoresCancellation(Server);
        try
        {
            var vm = Chat(host);
            host.Send("first", vm.Id);
            await WaitUntil("request in flight", () => Server.Seen.Count == 1);
            host.StopSession(vm.Id);
            var first = vm.StopRequestedAt;
            Assert.NotNull(first);
            Assert.True(vm.Stopping);
            await Task.Delay(30);
            host.StopSession(vm.Id);
            Assert.Equal(first, vm.StopRequestedAt);
            Assert.True(vm.Running); // still stopping
            Assert.False(AgentHost.OffersForceStop(vm, DateTimeOffset.Now));
            Assert.True(AgentHost.OffersForceStop(vm, first!.Value + AgentHost.ForceStopDelay));
            // Force Stop lets it go there and then, though the stuck call never ended.
            host.ForceStopSession(vm.Id);
            Assert.False(vm.Running);
            Assert.Null(vm.StopRequestedAt);
        }
        finally
        {
            release.TrySetResult();
        }
    });

    [Fact]
    public void ForceStopLetsTheChatGoAndTheStaleRunCantClobberTheNextOne() => Run(async host =>
    {
        Server.Reset((_, n) => n == 1
            ? new FakeReply.Slow(TimeSpan.FromSeconds(1), "late answer from the stuck run")
            : new FakeReply.Slow(TimeSpan.FromSeconds(1), "Fresh answer."));
        var vm = Chat(host);
        host.Send("first", vm.Id);
        await WaitUntil("request in flight", () => Server.Seen.Count == 1);
        host.StopSession(vm.Id);
        host.ForceStopSession(vm.Id);
        Assert.False(vm.Running); // let go of at once
        Assert.False(vm.Stopping);
        Assert.Contains(Texts(vm, MessageRole.Notice), t => t.StartsWith("Force-stopped.", StringComparison.Ordinal));
        Assert.Equal(PromptOutcome.Stopped, vm.PromptHistory.Last().Outcome);
        // The next message starts at once, while the old run is still unwinding.
        host.Send("second", vm.Id);
        Assert.True(vm.Running);
        await WaitUntil("second request", () => Server.Seen.Count == 2);
        await Task.Delay(300);
        Assert.True(vm.Running); // the old run's clean-up left the new run alone
        host.Send("third", vm.Id);
        Assert.DoesNotContain("third", Texts(vm, MessageRole.User)); // the new run still holds the chat
        await WaitUntil("finished", () => !vm.Running);
        var replies = Texts(vm, MessageRole.Assistant);
        Assert.Contains("Fresh answer.", replies);
        Assert.DoesNotContain(replies, r => r.Contains("stuck run", StringComparison.Ordinal));
        Assert.DoesNotContain("Stopped.", Texts(vm, MessageRole.Notice)); // the stale run wrote nothing
        // The model's memory was rebuilt from the transcript, the force-stopped prompt included.
        Assert.Contains("first", Server.Seen[1].AllUserText);
    });

    [Fact]
    public void ForceStopOnAQueueTaskPutsItBackInLine() => Run(async host =>
    {
        Server.Reset((_, _) => new FakeReply.Slow(TimeSpan.FromSeconds(10), "late"));
        var vm = Chat(host);
        var task = host.QueueAdd(vm.Id, "Stuck");
        host.StartQueue(vm.Id);
        await WaitUntil("request in flight", () => Server.Seen.Count == 1);
        host.ForceStopSession(vm.Id);
        await WaitUntil("list let go", () => !host.IsQueueRunning(vm.Id) && !host.IsQueueStopping(vm.Id));
        Assert.Equal(QueueTaskStatus.Queued, host.Queue.Find(task.Id)?.Status);
        Assert.False(vm.Running);
    });

    [Fact]
    public void AMessageSentAfterForceStopCantBeTakenByTheStuckEngine() => Run(async host =>
    {
        Server.Reset((_, n) => n == 1
            ? new FakeReply.Slow(TimeSpan.FromSeconds(1), "late answer from the stuck run")
            : new FakeReply.Slow(TimeSpan.FromSeconds(1), "Fresh answer."));
        var vm = Chat(host);
        host.Send("first", vm.Id);
        await WaitUntil("request in flight", () => Server.Seen.Count == 1);
        // What the stuck run's engine holds on to.
        var stuckInbox = host.SteeringFor(vm.Id);
        host.StopSession(vm.Id);
        host.ForceStopSession(vm.Id);
        host.Send("second", vm.Id);
        await WaitUntil("second request", () => Server.Seen.Count == 2);
        Assert.NotNull(host.Steer(vm.Id, "and the docs"));
        Assert.NotSame(stuckInbox, host.SteeringFor(vm.Id));
        Assert.Empty(stuckInbox.WaitingMessages); // the old engine can't take a message meant for the new run
        Assert.Equal(["and the docs"], host.SteeringFor(vm.Id).WaitingMessages.Select(m => m.Text));
        await WaitUntil("finished", () => !vm.Running);
    });

    [Fact]
    public void ADeletedChatStopsShowingAsWorkingAtOnce() => Run(async host =>
    {
        Server.Reset((_, _) => new FakeReply.Slow(TimeSpan.FromSeconds(10), "late"));
        var vm = Chat(host);
        host.Send("long job", vm.Id);
        await WaitUntil("request in flight", () => Server.Seen.Count == 1);
        host.DeleteSession(vm.Id);
        Assert.False(vm.Running);
        Assert.False(vm.Stopping);
        Assert.DoesNotContain(vm, host.Sessions);
        await Task.Delay(300);
        Assert.False(vm.Running);
        // The run it let go wrote nothing back for a chat that is gone.
        Assert.False(File.Exists(host.PromptStore.FilePath(vm.Id)));
        Assert.Null(host.Log.Session(vm.Id));
    });

    [Fact]
    public void ATurnThatEndsClearsItsState() => Run(async host =>
    {
        var vm = Chat(host);
        host.Send("hi", vm.Id);
        await WaitUntil("finished", () => !vm.Running && Texts(vm, MessageRole.Assistant).Count > 0);
        Assert.False(vm.Stopping);
        Assert.Null(vm.Activity);
        Assert.Null(vm.Goal);
        Assert.Null(vm.Retry);
        Assert.Null(vm.StopRequestedAt);
        Assert.Null(host.Log.Session(vm.Id)!.TurnStartedAt);
    });

    // MARK: Chats that need the user

    [Fact]
    public void AttentionRules()
    {
        Assert.True(AgentHost.NeedsAttention(waitingForPermission: true, unseenError: false));
        Assert.True(AgentHost.NeedsAttention(waitingForPermission: false, unseenError: true));
        Assert.False(AgentHost.NeedsAttention(waitingForPermission: false, unseenError: false));
        Assert.Null(AttentionSignal.Badge(0));
        Assert.Equal("3", AttentionSignal.Badge(3));
        Assert.Equal("9+", AttentionSignal.Badge(12));
        Assert.True(AttentionSignal.ShouldFlash(0, 1, active: false));
        Assert.False(AttentionSignal.ShouldFlash(0, 1, active: true));
        Assert.False(AttentionSignal.ShouldFlash(1, 2, active: false)); // once, not per chat
        Assert.Equal("Vision — 2 chats need you", AttentionSignal.Description(2));
        Assert.Equal("Vision — 1 chat needs you", AttentionSignal.Description(1));
        Assert.Equal("", AttentionSignal.Description(0)); // the window's own title shows again
    }

    [Fact]
    public void AnErrorNobodySawAndAPermissionPromptCountUntilSeen() => Run(async host =>
    {
        var changes = new List<(int, int)>();
        host.AttentionChanged += (old, now) => changes.Add((old, now));
        Server.Reset((_, _) => new FakeReply.Http(400, """{"error":"bad request"}"""));
        var vm = Chat(host, select: false);
        host.Send("hi", vm.Id);
        await WaitUntil("failed", () => !vm.Running && vm.UnseenError);
        await WaitUntil("counted", () => host.AttentionCount == 1);
        host.NoteOpened(vm);
        await WaitUntil("seen", () => host.AttentionCount == 0);
        Assert.Equal(new[] { (0, 1), (1, 0) }, changes);

        Server.Reset((seen, _) => AsksForACommand(seen, "Done."));
        var asking = host.NewSession(Project(), PermissionPreset.Plan, select: false);
        host.Send("run it", asking.Id);
        await WaitUntil("asked", () => host.AttentionCount == 1);
        host.AnswerGate(asking.Id, asking.PendingGates[0].Id, allow: false);
        await WaitUntil("answered", () => host.AttentionCount == 0);
        await WaitUntil("finished", () => !asking.Running);
    });

    [Fact]
    public void AnErrorInTheChatTheUserIsLookingAtNeedsNoBadge() => Run(async host =>
    {
        host.UserIsLooking = _ => true;
        Server.Reset((_, _) => new FakeReply.Http(400, """{"error":"bad request"}"""));
        var vm = Chat(host);
        host.Send("hi", vm.Id);
        await WaitUntil("failed", () => !vm.Running && Texts(vm, MessageRole.Error).Count > 0);
        Assert.False(vm.UnseenError);
        Assert.Equal(0, host.AttentionCount);
    });

    [Fact]
    public void SendingInAChatSeesItsError() => Run(async host =>
    {
        Server.Reset((_, _) => new FakeReply.Http(400, """{"error":"bad request"}"""));
        var vm = Chat(host, select: false);
        host.Send("hi", vm.Id);
        await WaitUntil("failed", () => !vm.Running && vm.UnseenError);
        Server.Reset((_, _) => new FakeReply.Text("Done."));
        host.Send("again", vm.Id);
        Assert.False(vm.UnseenError);
        await WaitUntil("finished", () => !vm.Running);
    });

    // MARK: Quitting

    [Fact]
    public void TheQuitQuestionCountsWhatWouldBeCutOff()
    {
        Assert.Null(QuitGuard.Message(0, 0)); // nothing working: just quit
        Assert.Equal("1 chat is working", QuitGuard.Message(1, 0)?.Title);
        Assert.Equal("3 chats are working and 2 background agents are working", QuitGuard.Message(3, 2)?.Title);
        Assert.Equal("1 background agent is working", QuitGuard.Message(0, 1)?.Title);
        Assert.Equal("Quitting stops it in the middle; each chat says where it was cut off when Vision opens again. " +
                     "Keep Working minimizes the window and lets it finish.", QuitGuard.Message(1, 0)?.Detail);
        Assert.StartsWith("Quitting stops them in the middle;", QuitGuard.Message(2, 0)?.Detail);
    }

    [Fact]
    public void WorkAtRiskCountsRunningChats() => Run(async host =>
    {
        Assert.Equal((0, 0), (host.WorkAtRisk.Chats, host.WorkAtRisk.BackgroundAgents));
        Server.Reset((_, _) => new FakeReply.Slow(TimeSpan.FromSeconds(5), "late"));
        var vm = Chat(host);
        host.Send("hi", vm.Id);
        await WaitUntil("running", () => vm.Running);
        Assert.Equal((1, 0), (host.WorkAtRisk.Chats, host.WorkAtRisk.BackgroundAgents));
    });

    // MARK: What survives a quit

    [Fact]
    public void AMessageSentIntoATurnIsKeptOnDiskUntilTheAgentReadsIt() => Run(async host =>
    {
        Server.Reset((_, n) => n == 1 ? new FakeReply.Slow(TimeSpan.FromSeconds(1), "Working on it.") : new FakeReply.Text("Took your note."));
        var vm = Chat(host);
        host.Send("start", vm.Id);
        await WaitUntil("request in flight", () => Server.Seen.Count == 1);
        Assert.NotNull(host.Steer(vm.Id, "also do the docs"));
        await WaitUntil("kept", () =>
        {
            host.WaitForSteerWrites();
            return File.Exists(SteerFile(vm.Id)) && File.ReadAllText(SteerFile(vm.Id)) == "also do the docs";
        });
        await WaitUntil("finished", () => !vm.Running);
        await Task.Delay(100);
        host.WaitForSteerWrites();
        Assert.False(File.Exists(SteerFile(vm.Id))); // read: nothing left to keep
        Assert.Contains(Server.Seen, s => s.AllUserText.Contains("also do the docs", StringComparison.Ordinal));
    });

    [Fact]
    public void TheNextLaunchMarksATurnTheAppQuitInTheMiddleOf() => Run(async host =>
    {
        Server.Reset((_, _) => new FakeReply.Slow(TimeSpan.FromSeconds(10), "late"));
        var vm = Chat(host);
        host.Send("long job", vm.Id);
        await WaitUntil("request in flight", () => Server.Seen.Count == 1);
        Assert.NotNull(host.Log.Session(vm.Id)!.TurnStartedAt); // marked while it works
        Assert.NotNull(host.Steer(vm.Id, "and the tests"));
        await WaitUntil("kept", () =>
        {
            host.WaitForSteerWrites();
            return File.Exists(SteerFile(vm.Id));
        });

        // The next launch, on the same folders, while this one was cut off in the middle.
        var next = MakeHost();
        var chat = Assert.Single(next.Sessions, s => s.Id == vm.Id);
        next.Hydrate(chat);
        var notices = Texts(chat, MessageRole.Notice);
        Assert.Contains(notices, n => n.StartsWith("Interrupted:", StringComparison.Ordinal) && n.Contains("continue", StringComparison.Ordinal)
                                      && n.Contains("back in the box", StringComparison.Ordinal));
        Assert.Null(next.Log.Session(vm.Id)!.TurnStartedAt); // said once
        next.WaitForSteerWrites();
        Assert.True(File.Exists(SteerFile(vm.Id))); // kept until the box has it: the chat may not be opened before the next quit
        Assert.Equal("and the tests", next.TakeReturnedDraft(vm.Id)?.Text); // the unread message is back in the box
        next.WaitForSteerWrites();
        Assert.False(File.Exists(SteerFile(vm.Id)));
        // Not "running" for ever: the launch settled the prompt the quit cut off.
        await WaitUntil("settled", () => next.PromptStore.Load(vm.Id)?.LastOrDefault()?.Outcome == PromptOutcome.Stopped);
        Assert.Equal(PromptOutcome.Stopped, Assert.Single(next.PromptsOf(chat)).Outcome);
    });

    [Fact]
    public void WordsBackInTheBoxThatNobodyTookAreThereAtTheNextLaunch() => Run(async host =>
    {
        Server.Reset((_, n) => n == 1 ? new FakeReply.Slow(TimeSpan.FromSeconds(10), "late") : new FakeReply.Text("Done."));
        var vm = Chat(host, select: false);
        host.Send("start", vm.Id);
        await WaitUntil("request in flight", () => Server.Seen.Count == 1);
        Assert.NotNull(host.Steer(vm.Id, "and the changelog"));
        host.StopSession(vm.Id);
        await WaitUntil("stopped", () => !vm.Running);
        // Back in the box, and the chat was never opened to take it before the app quit.
        host.WaitForSteerWrites();
        Assert.Equal("and the changelog", File.ReadAllText(SteerFile(vm.Id)));

        var next = MakeHost();
        Assert.Equal("and the changelog", next.TakeReturnedDraft(vm.Id)?.Text);
        // Stopped, not cut off: no "Interrupted" notice.
        var chat = Assert.Single(next.Sessions, s => s.Id == vm.Id);
        next.Hydrate(chat);
        Assert.DoesNotContain(Texts(chat, MessageRole.Notice), n => n.StartsWith("Interrupted:", StringComparison.Ordinal));
        next.WaitForSteerWrites();
        Assert.False(File.Exists(SteerFile(vm.Id)));
    });

    [Fact]
    public void ATurnThatEndsClearsItsMark() => Run(async host =>
    {
        var vm = Chat(host);
        host.Send("hi", vm.Id);
        await WaitUntil("finished", () => !vm.Running && Texts(vm, MessageRole.Assistant).Count > 0);
        Assert.Null(host.Log.Session(vm.Id)!.TurnStartedAt);
        var next = MakeHost();
        var chat = Assert.Single(next.Sessions, s => s.Id == vm.Id);
        next.Hydrate(chat);
        Assert.DoesNotContain(Texts(chat, MessageRole.Notice), n => n.StartsWith("Interrupted:", StringComparison.Ordinal));
    });

    /// <summary>Hands requests to the fake server but doesn't let a Stop cancel them: a reply that only comes when the test
    /// says, like a tool stuck in a call that ignores cancellation.</summary>
    private sealed class IgnoresCancellation(FakeModelServer server) : System.Net.Http.DelegatingHandler(server)
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken) =>
            base.SendAsync(request, CancellationToken.None);
    }
}
