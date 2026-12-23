using System.ComponentModel;
using System.IO;
using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>A worktree chat's Auto-merge, run by the app after each turn or goal that finished (Vision for macOS's
/// GoalResumeHostTests.testAFinishedTurnAutoMergesAWorktreeChat), and merges into one checkout one at a time. Real git; skipped
/// without it.</summary>
public sealed class WorktreeAutoMergeHostTests : RunControlHarness
{
    private new void Run(Func<AgentHost, Task> body, Action<AppConfig>? configure = null) =>
        base.Run(body, configure ?? (config => config.GitSyncEnabled = false));

    private static bool Replied(SessionVM vm, int answers = 1) =>
        !vm.Running && vm.Entries.OfType<MessageEntryVM>().Count(m => m.IsAssistant) >= answers;

    private string? Repo() => WorktreeGit.Repository(Path.Combine(Dir, "app"));

    private static bool Said(SessionVM vm, string what) =>
        vm.Entries.OfType<MessageEntryVM>().Any(m => m.Text.Contains(what, StringComparison.Ordinal));

    [Fact]
    public void AFinishedTurnAutoMergesAWorktreeChat() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        var vm = (await host.NewWorktreeChatAsync(repo, "Feature"))!;
        var worktree = vm.Worktree!;
        WorktreeGit.Commit(worktree.WorktreePath, "feature.txt", "f\n", "feature");

        // With the switch off, a finished turn leaves main alone.
        host.Send("go", vm.Id);
        await WaitUntil("the reply", () => Replied(vm));
        await Task.Delay(300);
        Assert.False(File.Exists(Path.Combine(repo, "feature.txt")));
        Assert.DoesNotContain("--- Auto-merge ---", Server.Seen.Last(s => s.Fresh).System, StringComparison.Ordinal);

        host.SetWorktreeAutoMerge(vm, true);
        Assert.True(host.Log.Session(vm.Id)!.Worktree!.AutoMerge); // stored with the chat
        host.Send("again", vm.Id);
        await WaitUntil("the merge", () => Said(vm, "🔀 Auto-merge: fast-forwarded “main” to “dsh/feature” (1 commit). Nothing was pushed."));
        Assert.True(File.Exists(Path.Combine(repo, "feature.txt")));
        // The agent is told the app merges, not to merge or push itself.
        Assert.Contains(WorktreeAutoMerge.PromptSection(vm.Worktree!), Server.Seen.Last(s => s.Fresh).System, StringComparison.Ordinal);
        await WaitUntil("the status", () => vm.WorktreeStatus is { Ahead: 0 });
    });

    [Fact]
    public void ATurnThatChangedFilesIsOverWhenItsAutoMergeLooks() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        var vm = (await host.NewWorktreeChatAsync(repo, "Feature"))!;
        WorktreeGit.Commit(vm.Worktree!.WorktreePath, "feature.txt", "f\n", "feature");
        host.SetWorktreeAutoMerge(vm, true);
        // Reading what the turn left of its files takes a moment, and the merge gives up when the chat is still at work by then.
        // (A file git has: a new one doesn't hold the merge back.)
        Server.Reset((seen, _) => seen.Fresh
            ? new FakeReply.ToolCall("write_file", """{"file_path":"README.md","content":"draft\n"}""")
            : new FakeReply.Text("Done."));
        host.Send("write a draft", vm.Id);
        await WaitUntil("the merge's word", () => Said(vm, "🔀 Auto-merge waited: 1 file has uncommitted changes in the worktree."));
        Assert.Equal("Files changed (1)", Assert.Single(vm.Entries.OfType<CheckpointEntryVM>()).Title);
    });

    [Fact]
    public void AFailedTurnDoesNotMerge() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        var vm = (await host.NewWorktreeChatAsync(repo, "Feature"))!;
        WorktreeGit.Commit(vm.Worktree!.WorktreePath, "feature.txt", "f\n", "feature");
        host.SetWorktreeAutoMerge(vm, true);
        Server.Reset((_, _) => new FakeReply.Http(400, """{"error":{"message":"bad request"}}"""));
        host.Send("go", vm.Id);
        await WaitUntil("the failure", () => !vm.Running && Texts(vm, MessageRole.Error).Count > 0);
        await Task.Delay(300);
        Assert.False(File.Exists(Path.Combine(repo, "feature.txt")));
        Assert.False(Said(vm, "Auto-merge"));
    });

    [Fact]
    public void ATurnTheHarnessStoppedForGoingInCirclesDoesNotMerge() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        var vm = (await host.NewWorktreeChatAsync(repo, "Feature"))!;
        WorktreeGit.Commit(vm.Worktree!.WorktreePath, "feature.txt", "f\n", "feature");
        host.SetWorktreeAutoMerge(vm, true);
        // The same call with the same result, over and over: the run is stopped as stalled, mid-work.
        Server.Reset((_, _) => new FakeReply.ToolCall("read_file", """{"file_path":"nothing-here.txt"}"""));
        host.Send("find nothing-here.txt", vm.Id);
        await WaitUntil("stalled", () => !vm.Running && Server.Seen.Count >= 8);
        await Task.Delay(300);
        Assert.False(File.Exists(Path.Combine(repo, "feature.txt")));
        Assert.False(Said(vm, "Auto-merge"));
    });

    [Fact]
    public void AStoppedGoalDoesNotMerge() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        var vm = (await host.NewWorktreeChatAsync(repo, "Feature"))!;
        WorktreeGit.Commit(vm.Worktree!.WorktreePath, "feature.txt", "f\n", "feature");
        host.SetWorktreeAutoMerge(vm, true);
        var gate = new TaskCompletionSource();
        Server.Reset((_, _) => new FakeReply.Gated(gate.Task, "Working.\nGOAL_COMPLETE"));
        host.Send("/goal ship it", vm.Id);
        await WaitUntil("working", () => vm.Running && Server.Seen.Count >= 1);
        host.StopSession(vm.Id);
        await WaitUntil("stopped", () => !vm.Running);
        gate.TrySetResult();
        await Task.Delay(300);
        Assert.False(File.Exists(Path.Combine(repo, "feature.txt")));
        Assert.False(Said(vm, "Auto-merge"));
    });

    [Fact]
    public void AGoalAcceptedWithACheckStillFailingDoesNotMerge() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        var vm = (await host.NewWorktreeChatAsync(repo, "Feature"))!;
        WorktreeGit.Commit(vm.Worktree!.WorktreePath, "feature.txt", "f\n", "feature");
        host.SetWorktreeAutoMerge(vm, true);
        Server.Reset((_, _) => new FakeReply.ToolCall("goal_complete", """{"summary":"Error: 3 tests still fail"}"""));
        host.Send("/goal ship it", vm.Id);
        await WaitUntil("accepted with the failure", () => !vm.Running && Said(vm, "but validation still found a problem"));
        await Task.Delay(300);
        Assert.False(File.Exists(Path.Combine(repo, "feature.txt")));
        Assert.False(Said(vm, "Auto-merge"));

        // The next turn that finishes merges it.
        Server.Reset((_, _) => new FakeReply.Text("Fixed them."));
        host.Send("fix them", vm.Id);
        await WaitUntil("the merge", () => Said(vm, "🔀 Auto-merge: fast-forwarded “main”"));
        Assert.True(File.Exists(Path.Combine(repo, "feature.txt")));
    });

    // MARK: The project's switch, in a folder inside the repository

    private string? Subfolder()
    {
        if (Repo() is not { } repo) return null;
        var folder = Path.Combine(repo, "web");
        Directory.CreateDirectory(folder);
        return folder;
    }

    [Fact]
    public void AProjectInsideARepositorySharesTheRepositorysSwitch() => Run(async host =>
    {
        if (Subfolder() is not { } folder) return;
        var repo = Path.GetDirectoryName(folder)!;
        await host.ResolveRepoAsync(folder);
        await host.ResolveRepoAsync(repo);
        host.SetAutoMergeFor(folder, true); // the status bar's checkbox, with the folder open
        Assert.True(host.AutoMergesFolder(folder));
        Assert.True(host.AutoMergesFolder(repo));
        Assert.True((await host.NewWorktreeChatAsync(folder, "Feature"))!.Worktree!.AutoMerge);

        // The chat a first message moves into a worktree of its own, too.
        host.SetUsesWorktrees(folder, true);
        var vm = host.NewSession(folder);
        host.SetBucket(vm, code: true);
        host.Send("Fix the login bug", vm.Id);
        await WaitUntil("the reply", () => Replied(vm));
        Assert.True(vm.Worktree!.AutoMerge);

        // Off from the repository itself, or from the folder: the same switch.
        host.SetAutoMergeFor(repo, false);
        Assert.False(host.AutoMergesFolder(folder));
        Assert.Null((await host.NewWorktreeChatAsync(folder, "Other"))!.Worktree!.AutoMerge);
    });

    [Fact]
    public void ASwitchKeptForTheFolderItselfStillCountsAndCanBeTurnedOff() => Run(async host =>
    {
        if (Subfolder() is not { } folder) return;
        host.Config.SetAutoMerge(folder, true); // as an earlier version kept it
        Assert.True(host.AutoMergesFolder(folder)); // before git has said where the folder is
        await host.ResolveRepoAsync(folder);
        Assert.True(host.AutoMergesFolder(folder));
        Assert.True((await host.NewWorktreeChatAsync(folder, "Feature"))!.Worktree!.AutoMerge);

        host.SetAutoMergeFor(folder, false);
        Assert.False(host.AutoMergesFolder(folder));
        Assert.Empty(host.Config.AutoMergeProjects);
        Assert.Null((await host.NewWorktreeChatAsync(folder, "Other"))!.Worktree!.AutoMerge);
    });

    [Fact]
    public void AChatWhoseProjectWasNeverOpenedHearsAboutItsRepositorysSwitch() => Run(async host =>
    {
        if (Subfolder() is not { } folder) return;
        host.Config.SetAutoMerge(Path.GetDirectoryName(folder)!, true);
        var vm = host.NewSession(folder, select: false);
        Assert.Equal(RepoState.Unknown, host.RepoStateOf(folder).State);
        host.Send("go", vm.Id);
        await WaitUntil("the reply", () => Replied(vm));
        Assert.Contains(AutoMerge.PromptSection, Server.Seen.Last(s => s.Fresh).System, StringComparison.Ordinal);
    });

    // MARK: Background agents

    private static bool IsSubagent(SeenRequest request) => request.System.StartsWith("You are a focused subagent", StringComparison.Ordinal);

    /// <summary>A worktree chat with Auto-merge on and a commit to merge, whose turn has finished while the background agent it
    /// started still works (until <paramref name="found"/>). <paramref name="afterwards"/> is what the chat says when it carries on
    /// with the agent's report.</summary>
    private async Task<SessionVM> FinishedWithAnAgentAtWork(AgentHost host, string repo, Task found, string afterwards = "All in.")
    {
        Server.Reset((request, _) =>
            IsSubagent(request) ? new FakeReply.Gated(found, "Nothing wrong in the parser.")
            : request.LastUser.Contains("Your background agents finished", StringComparison.Ordinal) ? new FakeReply.Text(afterwards)
            : request.Fresh ? new FakeReply.ToolCall("agent", """{"description":"look","prompt":"Look around","run_in_background":true}""")
            : new FakeReply.Text("Started one."));
        var vm = (await host.NewWorktreeChatAsync(repo, "Feature"))!;
        WorktreeGit.Commit(vm.Worktree!.WorktreePath, "feature.txt", "f\n", "feature");
        host.SetWorktreeAutoMerge(vm, true);
        host.Send("look everywhere", vm.Id);
        await WaitUntil("the turn", () => Replied(vm) && Said(vm, WorktreeAutoMerge.WaitsForBackgroundAgents));
        await WaitUntil("the agent", () => Server.Seen.Any(IsSubagent));
        await Task.Delay(300);
        Assert.False(File.Exists(Path.Combine(repo, "feature.txt"))); // the agent is still changing the worktree
        return vm;
    }

    [Fact]
    public void TheMergeWaitsForTheChatsBackgroundAgents() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        var found = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = await FinishedWithAnAgentAtWork(host, repo, found.Task);
        found.SetResult();
        // The chat carries on with the report, and that turn's ending merges.
        await WaitUntil("the merge", () => Said(vm, "🔀 Auto-merge: fast-forwarded “main”"));
        Assert.Contains("All in.", Texts(vm, MessageRole.Assistant));
        Assert.True(File.Exists(Path.Combine(repo, "feature.txt")));
    });

    [Fact]
    public void AWaitingMergeComesAlsoWhenTheChatDoesNotCarryOn() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = await FinishedWithAnAgentAtWork(host, repo, never.Task);
        // The agent is stopped by hand: nothing wakes the chat, and the finished turn's work still goes in.
        host.StopBackgroundAgents(vm.Id);
        await WaitUntil("the merge", () => Said(vm, "🔀 Auto-merge: fast-forwarded “main”"));
        Assert.True(File.Exists(Path.Combine(repo, "feature.txt")));
        Assert.DoesNotContain(Server.Seen, r => r.LastUser.Contains("Your background agents finished", StringComparison.Ordinal));
    });

    [Fact]
    public void StopDropsAWaitingMergeAndTheNextTurnMakesUpForIt() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = await FinishedWithAnAgentAtWork(host, repo, never.Task);
        host.StopSession(vm.Id);
        Assert.True(Said(vm, WorktreeAutoMerge.StoppedWhileWaiting));
        await WaitUntil("the agent's stop", () => vm.RunningBackgroundJobs.Count == 0);
        await Task.Delay(300);
        Assert.False(File.Exists(Path.Combine(repo, "feature.txt")));

        Server.Reset((_, _) => new FakeReply.Text("Done."));
        host.Send("go on", vm.Id);
        await WaitUntil("the merge", () => Said(vm, "🔀 Auto-merge: fast-forwarded “main”"));
        Assert.True(File.Exists(Path.Combine(repo, "feature.txt")));
    });

    [Fact]
    public void CarryingOnWithAnErrorDoesNotMerge() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        var found = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = await FinishedWithAnAgentAtWork(host, repo, found.Task, afterwards: "Error: the build doesn't pass.");
        found.SetResult();
        await WaitUntil("what the chat says", () => !vm.Running && Said(vm, WorktreeAutoMerge.ReplyReportsAnError));
        await Task.Delay(300);
        Assert.False(File.Exists(Path.Combine(repo, "feature.txt")));
        Assert.False(Said(vm, "🔀 Auto-merge: "));
    });

    // MARK: The chat's task list

    [Fact]
    public void ATasksWorkIsMergedBeforeTheNextTaskStarts() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        var vm = (await host.NewWorktreeChatAsync(repo, "Feature"))!;
        WorktreeGit.Commit(vm.Worktree!.WorktreePath, "feature.txt", "f\n", "feature");
        host.SetWorktreeAutoMerge(vm, true);
        // The second task fails: only the merge between the two gets the first one's work in.
        Server.Reset((request, _) => request.LastUser.Contains("the second", StringComparison.Ordinal)
            ? new FakeReply.Http(400, """{"error":{"message":"bad request"}}""")
            : new FakeReply.Text("Done."));
        host.AddToTasks(vm.Id, "do the first");
        var second = host.AddToTasks(vm.Id, "do the second")!;
        await WaitUntil("the second task", () => !vm.Running && host.Queue.Find(second.Id)?.Status == QueueTaskStatus.Failed);
        Assert.True(File.Exists(Path.Combine(repo, "feature.txt")));
        var messages = vm.Entries.OfType<MessageEntryVM>().Select(m => m.Text).ToList();
        var merged = messages.FindIndex(t => t.StartsWith("🔀 Auto-merge: fast-forwarded “main”", StringComparison.Ordinal));
        Assert.InRange(merged, 0, messages.FindIndex(t => t.Contains("do the second", StringComparison.Ordinal) && !t.StartsWith("📋", StringComparison.Ordinal)));
    });

    [Fact]
    public void AMergeThatCannotRunDoesNotHoldTheTaskList() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        var vm = (await host.NewWorktreeChatAsync(repo, "Feature"))!;
        WorktreeGit.Commit(vm.Worktree!.WorktreePath, "feature.txt", "f\n", "feature");
        host.SetWorktreeAutoMerge(vm, true);
        // The checkout has edits of the user's own: nothing is merged into it.
        File.WriteAllText(Path.Combine(repo, "README.md"), "mine\n");
        Server.Reset((_, _) => new FakeReply.Text("Done."));
        host.AddToTasks(vm.Id, "do the first");
        var second = host.AddToTasks(vm.Id, "do the second")!;
        await WaitUntil("the second task", () => host.Queue.Find(second.Id)?.Status == QueueTaskStatus.Complete);
        Assert.True(Said(vm, "🔀 Auto-merge didn't run: The main checkout has uncommitted changes."));
        Assert.Equal("mine\n", File.ReadAllText(Path.Combine(repo, "README.md")));
    });

    // MARK: What was sent too late for the turn to read

    /// <summary>Sends "do the first" in a worktree chat with Auto-merge on, and <paramref name="text"/> into that turn once the agent
    /// has said its last word: too late for it to read, so the message is to go as the next turn.</summary>
    private static async Task SendTooLate(AgentHost host, SessionVM vm, string text)
    {
        host.SetWorktreeAutoMerge(vm, true);
        string? sent = null;
        vm.PropertyChanged += Late;
        host.Send("do the first", vm.Id);
        await WaitUntil("the last word", () => sent is not null);

        void Late(object? sender, PropertyChangedEventArgs e)
        {
            // (The turn's results are in: its engine is done, and the run hasn't let go of the chat yet.)
            if (e.PropertyName != nameof(SessionVM.TurnPhase) || vm is not { Running: true, TurnPhase.Phase: TurnPhase.Results }) return;
            vm.PropertyChanged -= Late;
            sent = host.Steer(vm.Id, text);
        }
    }

    [Fact]
    public void AFinishedTurnIsMergedBeforeAMessageItNeverReadIsSent() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        var vm = (await host.NewWorktreeChatAsync(repo, "Feature"))!;
        WorktreeGit.Commit(vm.Worktree!.WorktreePath, "feature.txt", "f\n", "feature");
        // The late message's own turn fails: only a merge before it gets the finished turn's work in.
        Server.Reset((request, _) => request.LastUser.Contains("and the second", StringComparison.Ordinal)
            ? new FakeReply.Http(400, """{"error":{"message":"bad request"}}""")
            : new FakeReply.Text("Done."));
        await SendTooLate(host, vm, "and the second");
        await WaitUntil("the late message's failure", () => !vm.Running && Texts(vm, MessageRole.Error).Count > 0);
        await Task.Delay(300);
        Assert.True(File.Exists(Path.Combine(repo, "feature.txt")));
        Assert.Contains(Server.Seen, s => s.LastUser.Contains("and the second", StringComparison.Ordinal));
        // (A prompt whose turn failed before the model read it stays in the chat as a notice.)
        Assert.Equal(["do the first"], Texts(vm, MessageRole.User));
        var messages = vm.Entries.OfType<MessageEntryVM>().Select(m => m.Text).ToList();
        var merged = messages.FindIndex(t => t.StartsWith("🔀 Auto-merge: fast-forwarded “main”", StringComparison.Ordinal));
        Assert.InRange(merged, 0, messages.IndexOf(AgentHost.UndeliveredPrefix + "and the second"));
        Assert.Null(host.TakeReturnedDraft(vm.Id)); // sent, not put back in the box
    });

    [Fact]
    public void AMessageTheTurnNeverReadGoesBeforeTheTaskList() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        var vm = (await host.NewWorktreeChatAsync(repo, "Feature"))!;
        WorktreeGit.Commit(vm.Worktree!.WorktreePath, "feature.txt", "f\n", "feature");
        Server.Reset((_, _) => new FakeReply.Text("Done."));
        // (The checkout has edits of the user's own, so the merge can't run: that holds back neither of them.)
        File.WriteAllText(Path.Combine(repo, "README.md"), "mine\n");
        await SendTooLate(host, vm, "and the second");
        var third = host.AddToTasks(vm.Id, "then the third")!;
        await WaitUntil("the task", () => host.Queue.Find(third.Id)?.Status == QueueTaskStatus.Complete);
        Assert.Equal(["do the first", "and the second", "then the third"], Texts(vm, MessageRole.User));
        Assert.True(Said(vm, "🔀 Auto-merge didn't run: The main checkout has uncommitted changes."));
        Assert.Null(host.TakeReturnedDraft(vm.Id));
    });

    /// <summary>A chat whose turn is over and whose late message waits for its merge, which waits behind another chat's git job (until
    /// the git's RemoveGate opens).</summary>
    private async Task<(SessionVM Chat, ScriptedGit Git, Task OtherJob)> WaitingBehindAMerge(AgentHost host)
    {
        var git = new ScriptedGit(Path.Combine(Dir, "app")) { RemoveGate = new TaskCompletionSource() };
        host.Worktrees = git.Make();
        Server.Reset((_, _) => new FakeReply.Text("Done."));
        var other = (await host.NewWorktreeChatAsync(git.Repo, "Other"))!;
        var vm = (await host.NewWorktreeChatAsync(git.Repo, "Feature"))!;
        var job = host.DiscardWorktreeAsync(other);
        await SendTooLate(host, vm, "and the second");
        await WaitUntil("the end of the turn", () => !vm.Running);
        await Task.Delay(300);
        Assert.False(vm.Running);
        Assert.Equal(["do the first"], Texts(vm, MessageRole.User));
        // Meanwhile a quit loses nothing: the copy on disk is still there for the next launch.
        host.WaitForSteerWrites();
        Assert.Equal("and the second", File.ReadAllText(Path.Combine(Dir, "drafts", vm.Id + ".steer.txt")));
        return (vm, git, job);
    }

    [Fact]
    public void StopAllGivesBackAMessageThatWaitsForTheMerge() => Run(async host =>
    {
        var (vm, git, job) = await WaitingBehindAMerge(host);
        host.StopAll();
        git.RemoveGate!.SetResult();
        await job;
        await WaitUntil("the message in the box", () => Texts(vm, MessageRole.Notice).Contains(AgentHost.NotSentNotice));
        Assert.Equal("and the second", host.TakeReturnedDraft(vm.Id)?.Text);
        await Task.Delay(200);
        Assert.Equal(["do the first"], Texts(vm, MessageRole.User));
    });

    [Fact]
    public void AWorktreeIsNotRemovedFromUnderAMessageThatWaitsForTheMerge() => Run(async host =>
    {
        var (vm, git, job) = await WaitingBehindAMerge(host);
        var discard = host.DiscardWorktreeAsync(vm);
        git.RemoveGate!.SetResult();
        await Task.WhenAll(job, discard);
        await WaitUntil("the message's reply", () => Replied(vm, 2));
        Assert.Equal(["do the first", "and the second"], Texts(vm, MessageRole.User));
        Assert.NotNull(vm.Worktree);
        Assert.True(Directory.Exists(vm.Worktree!.WorktreePath));
    });

    [Fact]
    public void ArchivingAChatKeepsAMessageThatWaitsForTheMerge() => Run(async host =>
    {
        var (vm, git, job) = await WaitingBehindAMerge(host);
        Assert.True(host.ArchiveSession(vm.Id, AgentHost.ArchivedFromSidebar));
        host.WaitForSteerWrites();
        Assert.Equal("and the second", host.ComposerDrafts.Load(vm.Id)); // its box, which a restore brings back
        git.RemoveGate!.SetResult();
        await job;
        await Task.Delay(200);
        Assert.DoesNotContain(Server.Seen, s => s.LastUser.Contains("and the second", StringComparison.Ordinal));
    });

    [Fact]
    public void TwoChatsFinishingTogetherMergeOneAtATime() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        var one = (await host.NewWorktreeChatAsync(repo, "One"))!;
        var two = (await host.NewWorktreeChatAsync(repo, "Two"))!;
        WorktreeGit.Commit(one.Worktree!.WorktreePath, "one.txt", "1\n", "one");
        WorktreeGit.Commit(two.Worktree!.WorktreePath, "two.txt", "2\n", "two");
        host.SetWorktreeAutoMerge(one, true);
        host.SetWorktreeAutoMerge(two, true);
        host.Send("go", one.Id);
        host.Send("go", two.Id);
        await WaitUntil("both merges", () => Said(one, "🔀 Auto-merge:") && Said(two, "🔀 Auto-merge:"));
        Assert.True(File.Exists(Path.Combine(repo, "one.txt")));
        Assert.True(File.Exists(Path.Combine(repo, "two.txt")));
        // One fast-forwarded; the other found main moved on and made a merge commit.
        Assert.True(Said(one, "fast-forwarded") ^ Said(two, "fast-forwarded"));
        Assert.Equal("", WorktreeGit.Run(repo, "status", "--porcelain").Output);
    });

    [Fact]
    public void TwoManualMergesIntoOneCheckoutBothGoIn() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        var one = (await host.NewWorktreeChatAsync(repo, "One"))!;
        var two = (await host.NewWorktreeChatAsync(repo, "Two"))!;
        WorktreeGit.Commit(one.Worktree!.WorktreePath, "one.txt", "1\n", "one");
        WorktreeGit.Commit(two.Worktree!.WorktreePath, "two.txt", "2\n", "two");
        await Task.WhenAll(host.MergeWorktreeAsync(one), host.MergeWorktreeAsync(two));
        Assert.True(File.Exists(Path.Combine(repo, "one.txt")));
        Assert.True(File.Exists(Path.Combine(repo, "two.txt")));
        Assert.Null(one.Worktree);
        Assert.Null(two.Worktree);
        Assert.Null(host.Log.Session(one.Id)!.Worktree); // the stored record goes too
    });

    [Fact]
    public void MergingAWorktreeWhoseFolderIsGoneLetsItGo() => Run(async host =>
    {
        var git = new ScriptedGit(Path.Combine(Dir, "app"));
        host.Worktrees = git.Make();
        var vm = (await host.NewWorktreeChatAsync(git.Repo, "Gone"))!;
        Directory.Delete(vm.Worktree!.WorktreePath, recursive: true);
        await host.MergeWorktreeAsync(vm);
        Assert.Null(vm.Worktree);
        Assert.Null(host.Log.Session(vm.Id)!.Worktree);
        // Git forgets the worktree; the branch goes only as `branch -d` lets it (never forced), and nothing is merged.
        Assert.Contains("worktree prune", git.Calls);
        Assert.Contains("branch -d dsh/gone", git.Calls);
        Assert.DoesNotContain(git.Calls, c => c.StartsWith("merge", StringComparison.Ordinal) || c.StartsWith("branch -D", StringComparison.Ordinal));
    });

    [Fact]
    public void GitJobsInACheckoutNeverInterleave() => Run(async host =>
    {
        var git = new ScriptedGit(Path.Combine(Dir, "app")) { RemoveGate = new TaskCompletionSource() };
        host.Worktrees = git.Make();
        var one = (await host.NewWorktreeChatAsync(git.Repo, "One"))!;
        var two = (await host.NewWorktreeChatAsync(git.Repo, "Two"))!;
        var first = host.DiscardWorktreeAsync(one);
        var second = host.DiscardWorktreeAsync(two);
        await WaitUntil("the first remove", () => git.Calls.Count(c => c.StartsWith("worktree remove", StringComparison.Ordinal)) == 1);
        await Task.Delay(200);
        // The second waits for the first to finish before it touches the checkout.
        Assert.Single(git.Calls, c => c.StartsWith("worktree remove", StringComparison.Ordinal));
        git.RemoveGate.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal(2, git.Calls.Count(c => c.StartsWith("worktree remove", StringComparison.Ordinal)));
        var calls = git.Calls.ToList();
        var firstDelete = calls.FindIndex(c => c.StartsWith("branch -D", StringComparison.Ordinal));
        var secondRemove = calls.FindLastIndex(c => c.StartsWith("worktree remove", StringComparison.Ordinal));
        Assert.True(firstDelete < secondRemove); // the first's branch went before the second began
    });
}
