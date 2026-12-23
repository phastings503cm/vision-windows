using System.IO;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>"Use worktree" end to end (Vision for macOS's AutoWorktreeHostTests): a code chat's first message makes its worktree,
/// the chat moves into it and the turn runs there; when git can't, the message waits for the user's choice; the waiting message
/// survives a quit; Stop and Delete while git works.</summary>
public sealed class AutoWorktreeHostTests : RunControlHarness
{
    private static void NoGitSync(AppConfig config) => config.GitSyncEnabled = false;

    private new void Run(Func<AgentHost, Task> body, Action<AppConfig>? configure = null) => base.Run(body, configure ?? NoGitSync);

    private static SessionVM CodeChat(AgentHost host, string folder, bool select = true)
    {
        var vm = host.NewSession(folder, select: select);
        host.SetBucket(vm, code: true);
        return vm;
    }

    private static bool Replied(SessionVM vm, int answers = 1) =>
        !vm.Running && vm.Entries.OfType<MessageEntryVM>().Count(m => m.IsAssistant) >= answers;

    private string? Repo(string name = "app") => WorktreeGit.Repository(Path.Combine(Dir, name));

    private string WaitingFile(string chatId) => Path.Combine(Dir, "drafts", chatId + ".waiting.json");

    // MARK: The worktree a first message makes

    [Fact]
    public void TheFirstMessageMakesAWorktreeAndRunsThere() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        await host.ResolveRepoAsync(repo);
        host.SetUsesWorktrees(repo, true);
        var vm = CodeChat(host, repo);
        Assert.True(host.NeedsNewWorktree(vm));
        host.Send("Fix the login bug", vm.Id);
        Assert.IsType<WorktreeSetup.Creating>(vm.WorktreeSetup); // at once; git runs in the background
        await WaitUntil("the reply", () => Replied(vm));

        var worktree = vm.Worktree!;
        Assert.Equal("vision/fix-login-bug", worktree.Branch);
        Assert.Equal(repo, worktree.RepoPath, ignoreCase: true);
        Assert.Equal(worktree.WorktreePath, vm.Cwd);
        Assert.Equal("app", vm.ProjectName); // it still files under its repository
        Assert.Equal(worktree, host.Log.Session(vm.Id)!.Worktree); // stored, so it reopens in the worktree
        Assert.Equal(worktree.WorktreePath, host.Log.Session(vm.Id)!.Cwd);
        Assert.Equal(worktree, host.WorktreeFor(vm.Id));
        Assert.Contains(worktree.WorktreePath, Server.Seen.First(s => s.Fresh).System); // the turn ran in the worktree
        Assert.Null(vm.WorktreeSetup);
        Assert.Contains("vision/fix-login-bug", WorktreeGit.Run(repo, "branch", "--list", "vision/*").Output);
        Assert.Contains("Fix the login bug", Texts(vm, MessageRole.User));
    });

    [Fact]
    public void ParallelChatsGetTheirOwnWorktrees() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        await host.ResolveRepoAsync(repo);
        host.SetUsesWorktrees(repo, true);
        var one = CodeChat(host, repo);
        var two = CodeChat(host, repo);
        host.Send("Fix the login bug", one.Id);
        host.Send("Fix the login bug", two.Id);
        await WaitUntil("both replies", () => Replied(one) && Replied(two));
        Assert.NotEqual(one.Worktree!.WorktreePath, two.Worktree!.WorktreePath);
        Assert.Equal(["vision/fix-login-bug", "vision/fix-login-bug-2"],
            new[] { one.Worktree.Branch, two.Worktree.Branch }.Order(StringComparer.Ordinal));
    });

    [Fact]
    public void LaterMessagesStayInTheSameWorktree() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        await host.ResolveRepoAsync(repo);
        host.SetUsesWorktrees(repo, true);
        var vm = CodeChat(host, repo);
        host.Send("First", vm.Id);
        await WaitUntil("the reply", () => Replied(vm));
        var first = vm.Worktree;
        Assert.False(host.NeedsNewWorktree(vm));
        host.Send("Second", vm.Id);
        await WaitUntil("the second reply", () => Replied(vm, 2));
        Assert.Equal(first, vm.Worktree);
        Assert.Single(host.AllWorktrees);
    });

    [Fact]
    public void OffOrInChatModeNothingChanges() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        await host.ResolveRepoAsync(repo);
        Assert.False(host.NeedsNewWorktree(CodeChat(host, repo))); // off by default
        host.SetUsesWorktrees(repo, true);
        var conversation = host.NewSession(repo);
        host.SetBucket(conversation, code: false);
        Assert.False(host.NeedsNewWorktree(conversation)); // only code chats
        var begun = CodeChat(host, repo);
        begun.WorktreeOptOut = true;
        Assert.False(host.NeedsNewWorktree(begun));
        var agent = CodeChat(host, repo);
        agent.IsAgent = true;
        Assert.False(host.NeedsNewWorktree(agent));
        var plain = host.NewSession(null);
        Assert.False(host.NeedsNewWorktree(plain));
        Assert.True(host.NeedsNewWorktree(CodeChat(host, repo)));

        // A chat with a conversation began in the checkout: it stays there.
        var spoken = CodeChat(host, repo);
        spoken.AppendMessage(MessageRole.User, "hello");
        Assert.False(host.NeedsNewWorktree(spoken));
    });

    [Fact]
    public void AGoalGetsOneToo() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        await host.ResolveRepoAsync(repo);
        host.SetUsesWorktrees(repo, true);
        var vm = CodeChat(host, repo);
        host.Send("/goal Add dark mode", vm.Id);
        await WaitUntil("the goal's reply", () => Replied(vm));
        Assert.Equal("vision/add-dark-mode", vm.Worktree?.Branch);
        Assert.Contains(vm.Worktree!.WorktreePath, Server.Seen.First(s => s.Fresh).System);
    });

    [Fact]
    public void ASkillByNameGetsOneToo() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        await host.ResolveRepoAsync(repo);
        host.SetUsesWorktrees(repo, true);
        var vm = CodeChat(host, repo);
        host.Send("/deploy staging", vm.Id);
        await WaitUntil("the reply", () => Replied(vm));
        Assert.Equal("vision/deploy-staging", vm.Worktree?.Branch);
        Assert.Contains("/deploy staging", Texts(vm, MessageRole.User));
        Assert.Contains("Ship it to the named environment.", Server.Seen.First(s => s.Fresh).LastUser);
    }, config =>
    {
        NoGitSync(config);
        var skill = Path.Combine(Dir, "support", "skills", "deploy");
        Directory.CreateDirectory(skill);
        File.WriteAllText(Path.Combine(skill, "SKILL.md"),
            "---\nname: deploy\ndescription: Use when asked to deploy.\n---\n\nShip it to the named environment.\n");
    });

    [Fact]
    public void AMessageOfOnlyALinkedFolderGetsTheDefaultName() => Run(async host =>
    {
        var git = new ScriptedGit(Path.Combine(Dir, "app"));
        host.Worktrees = git.Make();
        await host.ResolveRepoAsync(git.Repo);
        host.SetUsesWorktrees(git.Repo, true);
        var vm = CodeChat(host, git.Repo);
        var linked = PromptPaths.Compose("", [@"C:\Users\pat\src\app\"]);
        host.Send(linked, vm.Id);
        await WaitUntil("the reply", () => Replied(vm));
        Assert.Equal("vision/chat", vm.Worktree?.Branch); // never a name made of a local path
    });

    // MARK: The choice

    [Fact]
    public void TheChoiceIsKeptForTheRepositoryNotTheFolder() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        await host.ResolveRepoAsync(repo);
        Assert.Equal(RepoState.Repository, host.RepoStateOf(repo).State);
        host.SetUsesWorktrees(repo, true);
        var elsewhere = await new GitWorktrees().Create(repo, "elsewhere");
        await host.ResolveRepoAsync(elsewhere.WorktreePath);
        Assert.True(host.UsesWorktrees(elsewhere.WorktreePath)); // a project opened at one of its worktrees shares the choice
        host.Config.SaveNow();
        var again = new AppConfig(Path.Combine(Dir, "settings.json"));
        Assert.True(again.UsesWorktrees(repo)); // remembered
        Assert.True(again.CleanUpWorktreeWhenArchived); // clean-up is on by default
    });

    [Fact]
    public void OffByDefaultAndNothingIsWrittenUntilOn() => Run(host =>
    {
        var settings = Path.Combine(Dir, "settings.json");
        Assert.False(host.UsesWorktrees(Project()));
        host.Config.SaveNow();
        var json = File.ReadAllText(settings);
        Assert.DoesNotContain("worktreeProjects", json, StringComparison.Ordinal);
        Assert.DoesNotContain("cleanUpWorktreeWhenArchived", json, StringComparison.Ordinal);
        host.Config.CleanUpWorktreeWhenArchived = false;
        host.Config.SaveNow();
        Assert.False(new AppConfig(settings).CleanUpWorktreeWhenArchived);
        return Task.CompletedTask;
    });

    [Fact]
    public void NotARepositoryHasNoChoice() => Run(async host =>
    {
        var plain = Project();
        Assert.Equal(RepoState.NotARepository, await host.ResolveRepoAsync(plain));
        host.SetUsesWorktrees(plain, true);
        Assert.False(host.UsesWorktrees(plain));
        Assert.Empty(host.Config.WorktreeProjects);
    });

    // MARK: When git can't

    [Fact]
    public void WhenGitCantTheMessageWaitsThenRunsInTheCheckoutIfAsked() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        // A repository on a detached HEAD has no branch to merge back into.
        WorktreeGit.Run(repo, "checkout", "-q", "--detach");
        await host.ResolveRepoAsync(repo);
        host.SetUsesWorktrees(repo, true);
        var vm = CodeChat(host, repo);
        host.Send("Fix the login bug", vm.Id);
        await WaitUntil("the failure", () => vm.WorktreeSetup is WorktreeSetup.Failed);
        var failed = (WorktreeSetup.Failed)vm.WorktreeSetup!;
        Assert.Contains("detached HEAD", failed.Reason);
        Assert.Empty(Server.Seen); // nothing ran anywhere unasked
        host.Send("another", vm.Id);
        Assert.Equal("Your first message is still waiting above the box: send it in your checkout, try the worktree again, or edit it.",
            Texts(vm, MessageRole.Notice).Last());

        host.SendInMainCheckout(vm);
        await WaitUntil("the reply", () => Replied(vm));
        Assert.Null(vm.Worktree);
        Assert.Equal(repo, vm.Cwd);
        Assert.Contains("Fix the login bug", Texts(vm, MessageRole.User));
        Assert.DoesNotContain("another", Texts(vm, MessageRole.User));
        Assert.False(host.NeedsNewWorktree(vm));
    });

    [Fact]
    public void EditMessageGivesItBack() => Run(async host =>
    {
        // Turned on before git answered (the choice is kept under the folder until then); the folder isn't a repository.
        var plain = Project();
        host.SetUsesWorktrees(plain, true);
        var vm = CodeChat(host, plain);
        host.Send("Add search", vm.Id);
        await WaitUntil("the failure", () => vm.WorktreeSetup is WorktreeSetup.Failed);
        host.CancelWorktreeSend(vm);
        Assert.Null(vm.WorktreeSetup);
        Assert.Equal("Add search", host.TakeReturnedDraft(vm.Id)?.Text);
        Assert.Empty(Server.Seen);
    });

    [Fact]
    public void EditMessageReturnsLinksAndAttachments() => Run(async host =>
    {
        var git = new ScriptedGit(Path.Combine(Dir, "app")) { Detached = true };
        host.Worktrees = git.Make();
        host.SetUsesWorktrees(git.Repo, true);
        var vm = CodeChat(host, git.Repo);
        var text = PromptPaths.Compose("Add search", [@"C:\code\notes.md"]);
        host.Send(text, vm.Id, [new MessageAttachment(AttachmentKind.File, "spec.txt", "the spec"u8.ToArray())]);
        await WaitUntil("the failure", () => vm.WorktreeSetup is WorktreeSetup.Failed);
        host.CancelWorktreeSend(vm);
        var back = host.TakeReturnedDraft(vm.Id)!;
        Assert.Equal(text, back.Text); // the composer splits the linked path back into a chip
        Assert.Equal(["spec.txt"], back.Attachments.Select(a => a.Name));
        Assert.Null(host.TakeReturnedDraft(vm.Id)); // once
    });

    [Fact]
    public void TryAgainRunsOnceGitCan() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        WorktreeGit.Run(repo, "checkout", "-q", "--detach");
        await host.ResolveRepoAsync(repo);
        host.SetUsesWorktrees(repo, true);
        var vm = CodeChat(host, repo);
        host.Send("Fix the login bug", vm.Id);
        await WaitUntil("the failure", () => vm.WorktreeSetup is WorktreeSetup.Failed);
        WorktreeGit.Run(repo, "checkout", "-q", "main");
        host.RetryWorktreeSend(vm);
        await WaitUntil("the reply", () => Replied(vm));
        Assert.Equal("vision/fix-login-bug", vm.Worktree?.Branch);
        Assert.Single(Server.Seen, s => s.Fresh);
    });

    [Fact]
    public void AChatNotOnScreenSaysSoInTheBanner() => Run(async host =>
    {
        var git = new ScriptedGit(Path.Combine(Dir, "app")) { Detached = true };
        host.Worktrees = git.Make();
        host.SetUsesWorktrees(git.Repo, true);
        host.NewSession(null); // the chat on screen
        var vm = CodeChat(host, git.Repo, select: false);
        host.Send("Fix the login bug", vm.Id);
        await WaitUntil("the failure", () => vm.WorktreeSetup is WorktreeSetup.Failed);
        Assert.StartsWith($"“{vm.Title}” hasn't started: couldn't create its worktree. The project is on a detached HEAD.", host.Banner);
        Assert.EndsWith("Open the chat to send it in your checkout, try again, or edit it.", host.Banner);
    });

    // MARK: Kept across a quit

    [Fact]
    public void AWaitingFirstMessageSurvivesARestart() => UiThread.Run(async () =>
    {
        var host = MakeHost(NoGitSync);
        var git = new ScriptedGit(Path.Combine(Dir, "app")) { AddGate = new TaskCompletionSource() };
        try
        {
            host.Worktrees = git.Make();
            host.SetUsesWorktrees(git.Repo, true);
            var vm = CodeChat(host, git.Repo);
            host.Send("Fix the login bug", vm.Id, [new MessageAttachment(AttachmentKind.File, "notes.txt", "remember this"u8.ToArray())]);
            Assert.IsType<WorktreeSetup.Creating>(vm.WorktreeSetup);
            host.WaitForWaitingSendWrites();
            Assert.True(File.Exists(WaitingFile(vm.Id)));

            // The app quits with git still working; the next launch puts the message back in the chat's box.
            var next = MakeHost(NoGitSync);
            var back = next.TakeReturnedDraft(vm.Id)!;
            Assert.Equal("Fix the login bug", back.Text);
            Assert.Equal("notes.txt", Assert.Single(back.Attachments).Name);
            Assert.Equal("remember this"u8.ToArray(), back.Attachments[0].Data);
            Assert.False(File.Exists(WaitingFile(vm.Id)));
        }
        finally
        {
            git.AddGate.TrySetResult();
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void AFailedOneSurvivesToo() => UiThread.Run(async () =>
    {
        var host = MakeHost(NoGitSync);
        var git = new ScriptedGit(Path.Combine(Dir, "app")) { Detached = true };
        host.Worktrees = git.Make();
        host.SetUsesWorktrees(git.Repo, true);
        var vm = CodeChat(host, git.Repo);
        host.Send("/goal Add search", vm.Id);
        await WaitUntil("the failure", () => vm.WorktreeSetup is WorktreeSetup.Failed);
        host.WaitForWaitingSendWrites();
        Assert.Equal("/goal Add search", MakeHost(NoGitSync).TakeReturnedDraft(vm.Id)?.Text);
    });

    [Fact]
    public void NothingIsLeftOnceItRuns() => Run(async host =>
    {
        var git = new ScriptedGit(Path.Combine(Dir, "app"));
        host.Worktrees = git.Make();
        host.SetUsesWorktrees(git.Repo, true);
        var vm = CodeChat(host, git.Repo);
        host.Send("Fix the login bug", vm.Id, [new MessageAttachment(AttachmentKind.File, "notes.txt", "x"u8.ToArray())]);
        await WaitUntil("the reply", () => Replied(vm));
        host.WaitForWaitingSendWrites();
        var drafts = Path.Combine(Dir, "drafts");
        Assert.Empty(Directory.Exists(drafts) ? Directory.GetFiles(drafts, "*.waiting.json") : []);
        Assert.Null(MakeHost(NoGitSync).TakeReturnedDraft(vm.Id));
    });

    // MARK: Races

    [Fact]
    public void StopWhileCreatingGivesTheMessageBack() => Run(async host =>
    {
        var git = new ScriptedGit(Path.Combine(Dir, "app")) { AddGate = new TaskCompletionSource() };
        host.Worktrees = git.Make();
        host.SetUsesWorktrees(git.Repo, true);
        var vm = CodeChat(host, git.Repo);
        host.Send("Fix the login bug", vm.Id);
        Assert.IsType<WorktreeSetup.Creating>(vm.WorktreeSetup);
        host.StopSession(vm.Id);
        // Git still finishes, and the chat still moves into the new worktree.
        git.AddGate.SetResult();
        ReturnedDraft? back = null;
        await WaitUntil("the message back", () => (back ??= host.TakeReturnedDraft(vm.Id)) is not null);
        Assert.Equal("Fix the login bug", back!.Text);
        Assert.NotNull(vm.Worktree);
        Assert.Null(vm.WorktreeSetup);
        await Task.Delay(100);
        Assert.Empty(Server.Seen);
    });

    [Fact]
    public void DeleteWhileCreatingRemovesTheFreshWorktree() => Run(async host =>
    {
        var git = new ScriptedGit(Path.Combine(Dir, "app")) { AddGate = new TaskCompletionSource() };
        host.Worktrees = git.Make();
        host.SetUsesWorktrees(git.Repo, true);
        var vm = CodeChat(host, git.Repo);
        host.Send("Fix the login bug", vm.Id);
        host.DeleteSession(vm.Id);
        git.AddGate.SetResult();
        await WaitUntil("the clean-up", () => git.Calls.Contains("branch -d vision/fix-login-bug"));
        Assert.Contains(git.Calls, c => c.StartsWith("worktree remove", StringComparison.Ordinal));
        Assert.Empty(Server.Seen);
        Assert.Empty(host.AllWorktrees);
    });

    [Fact]
    public void ASendWhileCreatingIsRefusedAndStaysInTheBox() => Run(async host =>
    {
        var git = new ScriptedGit(Path.Combine(Dir, "app")) { AddGate = new TaskCompletionSource() };
        host.Worktrees = git.Make();
        host.SetUsesWorktrees(git.Repo, true);
        var vm = CodeChat(host, git.Repo);
        host.Send("Fix the login bug", vm.Id);
        host.Send("and the tests", vm.Id);
        Assert.Equal("This chat's worktree is still being made; your message is still in the box — send it once the first one is running.",
            Texts(vm, MessageRole.Notice).Last());
        git.AddGate.SetResult();
        await WaitUntil("the reply", () => Replied(vm));
        Assert.DoesNotContain("and the tests", Texts(vm, MessageRole.User));
    });

    // MARK: A first message and the chat's task list

    /// <summary>A code chat in a repository git can't make a worktree in (a detached HEAD), its first message sent and waiting.</summary>
    private async Task<(SessionVM Chat, ScriptedGit Git)> WaitingFirstMessage(AgentHost host, string text = "Fix the login bug")
    {
        var git = new ScriptedGit(Path.Combine(Dir, "app")) { Detached = true };
        host.Worktrees = git.Make();
        host.SetUsesWorktrees(git.Repo, true);
        var vm = CodeChat(host, git.Repo);
        host.Send(text, vm.Id, [new MessageAttachment(AttachmentKind.File, "notes.txt", "remember this"u8.ToArray())]);
        await WaitUntil("the failure", () => vm.WorktreeSetup is WorktreeSetup.Failed);
        return (vm, git);
    }

    [Fact]
    public void QueuedTasksWaitForAFirstMessageGitCouldntPlace() => Run(async host =>
    {
        var git = new ScriptedGit(Path.Combine(Dir, "app")) { Detached = true };
        host.Worktrees = git.Make();
        host.SetUsesWorktrees(git.Repo, true);
        var vm = CodeChat(host, git.Repo);
        host.Send("Fix the login bug", vm.Id, [new MessageAttachment(AttachmentKind.File, "notes.txt", "remember this"u8.ToArray())]);
        // One queued while "Creating worktree…" shows, and one once the message waits for the user.
        host.AddToTasks(vm.Id, "and the tests");
        await WaitUntil("the failure", () => vm.WorktreeSetup is WorktreeSetup.Failed);
        host.AddToTasks(vm.Id, "then the docs");
        Assert.Equal(ChatTaskRules.AfterFirstMessageNotice(2), Texts(vm, MessageRole.Notice).Last());
        await Task.Delay(400); // several looks at the list
        var waiting = Assert.IsType<WorktreeSetup.Failed>(vm.WorktreeSetup).Pending;
        Assert.Equal("Fix the login bug", waiting.Text); // still the first message, not the task
        Assert.Equal("notes.txt", Assert.Single(waiting.Attachments).Name);
        Assert.Empty(Server.Seen);
        Assert.Equal(2, host.Queue.QueuedCountFor(vm.Id));
        Assert.False(host.NeedsToStayAwake); // it waits for the user, maybe for hours

        host.SendInMainCheckout(vm);
        await WaitUntil("everything", () => Replied(vm, 3) && host.Queue.QueuedCountFor(vm.Id) == 0);
        Assert.Equal(["Fix the login bug", "and the tests", "then the docs"], Texts(vm, MessageRole.User));
    });

    [Fact]
    public void AStartedTaskListWaitsForItToo() => Run(async host =>
    {
        var (vm, _) = await WaitingFirstMessage(host);
        var task = host.QueueAdd(vm.Id, "Add tests");
        host.StartQueue(vm.Id);
        await Task.Delay(400);
        Assert.Empty(Server.Seen);
        Assert.Equal(QueueTaskStatus.Queued, host.Queue.Find(task.Id)!.Status);
        Assert.False(host.NeedsToStayAwake);

        host.SendInMainCheckout(vm);
        await WaitUntil("the task", () => host.Queue.Find(task.Id)?.Status == QueueTaskStatus.Complete);
        var asked = Server.Seen.Where(s => s.Fresh).Select(s => s.LastUser).ToList();
        Assert.Contains("Fix the login bug", asked[0], StringComparison.Ordinal);
        Assert.Contains("Add tests", asked[1], StringComparison.Ordinal);
    });

    [Fact]
    public void EditMessageHoldsWhatWasQueuedBehindIt() => Run(async host =>
    {
        var (vm, git) = await WaitingFirstMessage(host);
        host.AddToTasks(vm.Id, "and the tests");
        host.CancelWorktreeSend(vm);
        Assert.Equal(ChatTaskRules.PausedForFirstMessage, host.ChatTasksPaused(vm.Id));
        Assert.Equal("Fix the login bug", host.TakeReturnedDraft(vm.Id)?.Text);
        await Task.Delay(400);
        Assert.Empty(Server.Seen); // the task didn't become the chat's first message
        Assert.Null(vm.WorktreeSetup);
        Assert.Equal(1, host.Queue.QueuedCountFor(vm.Id));

        git.Detached = false;
        host.Send("Fix the signup bug", vm.Id);
        await WaitUntil("the edited message's reply", () => Replied(vm));
        Assert.Equal("vision/fix-signup-bug", vm.Worktree?.Branch);
        host.ResumeChatTasks(vm.Id);
        await WaitUntil("the task's reply", () => Replied(vm, 2));
        Assert.Equal(["Fix the signup bug", "and the tests"], Texts(vm, MessageRole.User));
    });

    [Fact]
    public void ResumingTheTaskThatSentItIsAnotherTry() => Run(async host =>
    {
        var git = new ScriptedGit(Path.Combine(Dir, "app")) { Detached = true };
        host.Worktrees = git.Make();
        host.SetUsesWorktrees(git.Repo, true);
        var vm = CodeChat(host, git.Repo);
        var task = host.AddToTasks(vm.Id, "Fix the login bug")!;
        await WaitUntil("the failure", () => vm.WorktreeSetup is WorktreeSetup.Failed && !host.IsQueueRunning(vm.Id));
        Assert.Equal(QueueTaskStatus.Failed, host.Queue.Find(task.Id)!.Status);

        git.Detached = false;
        host.ResumeTask(task.Id);
        await WaitUntil("the task", () => host.Queue.Find(task.Id)?.Status == QueueTaskStatus.Complete);
        Assert.Null(vm.WorktreeSetup); // nothing is left waiting above the box to run it twice
        Assert.Equal("vision/fix-login-bug", vm.Worktree?.Branch);
        Assert.Equal(["Fix the login bug"], Texts(vm, MessageRole.User));
    });

    [Fact]
    public void AfterARestartATaskListDoesntRunInFrontOfIt() => UiThread.Run(async () =>
    {
        var host = MakeHost(NoGitSync);
        var (vm, _) = await WaitingFirstMessage(host);
        host.QueueAdd(vm.Id, "Add tests");
        host.StartQueue(vm.Id);
        host.WaitForWaitingSendWrites();
        host.FlushGatheredWrites();
        host.Config.SaveNow();
        Assert.Contains(vm.Id, new AppConfig(Path.Combine(Dir, "settings.json")).QueueResumeChats); // it was running

        var next = MakeHost(NoGitSync);
        try
        {
            Assert.NotNull(next.Queue.NextTaskFor(vm.Id));
            next.ResumeQueueIfNeeded();
            Assert.False(next.IsQueueRunning(vm.Id));
            Assert.Equal("Fix the login bug", next.TakeReturnedDraft(vm.Id)?.Text);
        }
        finally
        {
            host.StopAll();
            next.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void AfterARestartAddingToTheTasksDoesntStartThemInFrontOfIt() => UiThread.Run(async () =>
    {
        var host = MakeHost(NoGitSync);
        var (vm, _) = await WaitingFirstMessage(host);
        host.AddToTasks(vm.Id, "and the tests");
        host.StopQueue(vm.Id);
        host.StartQueue(vm.Id); // the user pressed Start: a list that would resume at the next launch
        host.WaitForWaitingSendWrites();
        host.FlushGatheredWrites();
        host.Log.Flush(wait: true);
        host.Config.SaveNow();
        Assert.Contains(vm.Id, new AppConfig(Path.Combine(Dir, "settings.json")).QueueResumeChats);

        var next = MakeHost(NoGitSync);
        try
        {
            next.Worktrees = new ScriptedGit(Path.Combine(Dir, "app")).Make();
            next.ResumeQueueIfNeeded();
            Assert.Equal(ChatTaskRules.PausedForFirstMessage, next.ChatTasksPaused(vm.Id));
            next.AddToTasks(vm.Id, "then the docs");
            Assert.False(next.IsQueueRunning(vm.Id));
            await Task.Delay(400);
            Assert.Empty(Server.Seen); // the prompt queued behind the message didn't become the chat's first
            Assert.Equal(2, next.Queue.QueuedCountFor(vm.Id));

            var chat = next.Session(vm.Id)!;
            next.Send(next.TakeReturnedDraft(vm.Id)!.Text, vm.Id);
            await WaitUntil("the first message's reply", () => Replied(chat));
            next.StartQueue(vm.Id);
            await WaitUntil("the tasks", () => Replied(chat, 3) && next.Queue.QueuedCountFor(vm.Id) == 0);
            Assert.Equal(["Fix the login bug", "and the tests", "then the docs"], Texts(chat, MessageRole.User));
            Assert.Equal("vision/fix-login-bug", chat.Worktree?.Branch);
        }
        finally
        {
            host.StopAll();
            next.StopAll();
            await Task.Delay(50);
        }
    });

    // MARK: Stored with the chat

    [Fact]
    public void AWorktreeChatReopensAsOne() => Run(async host =>
    {
        var git = new ScriptedGit(Path.Combine(Dir, "app"));
        host.Worktrees = git.Make();
        var vm = (await host.NewWorktreeChatAsync(git.Repo, "Fix it"))!;
        var reference = host.WorktreeFor(vm.Id)!;
        Assert.Equal("dsh/fix-it", reference.Branch);

        var next = MakeHost(NoGitSync);
        var reopened = next.Session(vm.Id)!;
        Assert.Equal(reference, next.WorktreeFor(vm.Id));
        Assert.Equal(reference, reopened.Worktree);
        Assert.Equal("app", reopened.ProjectName);
        Assert.True(reopened.IsCodeChat);
    });

    [Fact]
    public void ANewWorktreeChatsAutoMergeStartsAsItsRepositorysSwitch() => Run(async host =>
    {
        var git = new ScriptedGit(Path.Combine(Dir, "app"));
        host.Worktrees = git.Make();
        Assert.Null((await host.NewWorktreeChatAsync(git.Repo, "Off"))!.Worktree!.AutoMerge);
        host.Config.SetAutoMerge(git.Repo, true);
        var on = (await host.NewWorktreeChatAsync(git.Repo, "On"))!;
        Assert.True(on.Worktree!.AutoMerge);
        Assert.False(host.AutoMergeOn(on)); // its own switch, not the project's prompt section
    });

    [Fact]
    public void ChatsAreCodeChatsInCodeModeOnly() => Run(host =>
    {
        var project = Project();
        var model = new AppModel(host.Config, host.Log, Dispatcher.CurrentDispatcher, host);
        model.OpenProject(project, activateSession: false);
        model.Mode = WorkspaceMode.Code;
        var code = model.NewChat();
        Assert.True(code.IsCodeChat);
        Assert.Equal(ConversationLog.CodeBucket, host.Log.Session(code.Id)!.Bucket);
        model.Mode = WorkspaceMode.Chat;
        var chat = model.NewChat();
        Assert.False(chat.IsCodeChat);
        Assert.Equal(ConversationLog.ChatBucket, host.Log.Session(chat.Id)!.Bucket);

        // An older chat with a project and no bucket counts as code.
        host.Log.Upsert("older", project, "Older", null);
        Assert.True(MakeHost(NoGitSync).Session("older")!.IsCodeChat);
        return Task.CompletedTask;
    });

    [Fact]
    public void TheProjectFollowsTheChatIntoItsWorktreeAndANewCodeChatStartsInTheRepository() => Run(async host =>
    {
        var git = new ScriptedGit(Path.Combine(Dir, "app"));
        host.Worktrees = git.Make();
        var model = new AppModel(host.Config, host.Log, Dispatcher.CurrentDispatcher, host);
        model.OpenProject(git.Repo, activateSession: false);
        model.Mode = WorkspaceMode.Code;
        host.SetUsesWorktrees(git.Repo, true);
        var vm = model.NewChat();
        host.Send("Fix the login bug", vm.Id);
        await WaitUntil("the reply", () => Replied(vm));
        Assert.Equal(vm.Worktree!.WorktreePath, model.Project);
        Assert.DoesNotContain(model.Config.RecentProjects, p => string.Equals(p, vm.Worktree.WorktreePath, StringComparison.OrdinalIgnoreCase));

        // Nothing is open there that would be lost: the file tree, editor and terminal go back to the repository with it.
        var next = model.NewChat();
        Assert.Equal(git.Repo, next.WorkspacePath, ignoreCase: true);
        Assert.True(host.NeedsNewWorktree(next));
        Assert.Equal(git.Repo, model.Project, ignoreCase: true);
        Assert.Equal(git.Repo, model.Code.Root, ignoreCase: true);
        Assert.Null(model.FilesShownElsewhere(next));
        model.Code.Close();
    });

    /// <summary>Code mode at a repository whose new code chats get worktrees.</summary>
    private (AppModel Model, ScriptedGit Git) CodeMode(AgentHost host)
    {
        var git = new ScriptedGit(Path.Combine(Dir, "app"));
        host.Worktrees = git.Make();
        var model = new AppModel(host.Config, host.Log, Dispatcher.CurrentDispatcher, host);
        model.OpenProject(git.Repo, activateSession: false);
        model.Mode = WorkspaceMode.Code;
        host.SetUsesWorktrees(git.Repo, true);
        return (model, git);
    }

    [Fact]
    public void AnOpenTerminalKeepsTheFilesWhereTheyAreWhenTheChatMoves() => Run(async host =>
    {
        var (model, git) = CodeMode(host);
        var terminal = model.Code.NewTerminal()!; // a dev server, say
        var vm = model.NewChat();
        host.Send("Fix the login bug", vm.Id);
        await WaitUntil("the reply", () => Replied(vm));
        Assert.Equal(vm.Worktree!.WorktreePath, vm.Cwd); // the chat moved
        Assert.Same(terminal, Assert.Single(model.Code.Terminals)); // and nothing was closed
        Assert.Equal(git.Repo, model.Project, ignoreCase: true);
        Assert.Equal(git.Repo, model.Code.Root, ignoreCase: true);
        Assert.Contains(AutoWorktree.FilesStayedNotice("app", terminals: true, unsaved: false), Texts(vm, MessageRole.Notice));
        Assert.Equal("app", model.FilesShownElsewhere(vm)); // the bar with the button that moves them
        // Going to Chat mode and back doesn't end it either.
        model.Mode = WorkspaceMode.Chat;
        Assert.Null(model.FilesShownElsewhere(vm));
        model.Mode = WorkspaceMode.Code;
        Assert.Same(terminal, Assert.Single(model.Code.Terminals));

        // With it closed, the button has nothing to ask about.
        model.Code.CloseTerminal(terminal);
        model.ShowChatFiles(vm);
        Assert.Equal(vm.Worktree.WorktreePath, model.Code.Root, ignoreCase: true);
        Assert.Equal(vm.Worktree.WorktreePath, model.Project, ignoreCase: true);
        Assert.Null(model.FilesShownElsewhere(vm));
        Assert.DoesNotContain(model.Config.RecentProjects, p => string.Equals(p, vm.Worktree.WorktreePath, StringComparison.OrdinalIgnoreCase));
        model.Code.Close();
    });

    [Fact]
    public void ChoosingTheChatOnScreenAgainLeavesTheFilesThatStayedForATerminal() => Run(async host =>
    {
        var (model, git) = CodeMode(host);
        var terminal = model.Code.NewTerminal()!;
        var vm = model.NewChat();
        host.Send("Fix the login bug", vm.Id);
        await WaitUntil("the reply", () => Replied(vm));
        // One of its prompts, its row in Active Agents, its tray row, a search hit in it: the chat is on screen already.
        model.OpenSession(vm.Id);
        model.Select(vm.Id);
        Assert.Same(terminal, Assert.Single(model.Code.Terminals));
        Assert.Equal(git.Repo, model.Code.Root, ignoreCase: true);
        Assert.Equal("app", model.FilesShownElsewhere(vm)); // the bar's button moves them, asking first
        // From Chat mode too, and back.
        model.Mode = WorkspaceMode.Chat;
        model.OpenSession(vm.Id);
        model.Mode = WorkspaceMode.Code;
        Assert.Same(terminal, Assert.Single(model.Code.Terminals));
        // With nothing left to lose, they follow.
        model.Code.CloseTerminal(terminal);
        model.OpenSession(vm.Id);
        Assert.Equal(vm.Worktree!.WorktreePath, model.Code.Root, ignoreCase: true);
        model.Code.Close();
    });

    [Fact]
    public void AChatWhoseWorktreeIsGoneOffersNoFilesToShow() => Run(async host =>
    {
        var (model, git) = CodeMode(host);
        var vm = model.NewChat();
        host.Send("Fix the login bug", vm.Id);
        await WaitUntil("the reply", () => Replied(vm));
        model.OpenProject(git.Repo); // on to another chat, in the repository
        Assert.NotEqual(vm.Id, host.SelectedId);
        Assert.Equal("app", model.FilesShownElsewhere(vm));
        await host.DiscardWorktreeAsync(vm);
        Assert.Null(vm.Worktree);
        Assert.False(Directory.Exists(vm.WorkspacePath));
        Assert.Null(model.FilesShownElsewhere(vm));
        // Opened again to read it: no bar with a button that could only fail.
        model.Select(vm.Id);
        Assert.Equal(git.Repo, model.Code.Root, ignoreCase: true);
        Assert.Null(model.FilesShownElsewhere(vm));
        model.Code.Close();
    });

    [Fact]
    public void UnsavedChangesKeepTheFilesWhereTheyAreWhenTheChatMoves() => Run(async host =>
    {
        var (model, git) = CodeMode(host);
        var file = Path.Combine(git.Repo, "login.cs");
        File.WriteAllText(file, "// before\n");
        model.Code.OpenFile(file);
        var editor = Assert.Single(model.Code.Buffers);
        editor.Text = "// mine\n";
        Assert.True(model.Code.HasUnsavedChanges);
        var vm = model.NewChat();
        host.Send("Fix the login bug", vm.Id);
        await WaitUntil("the reply", () => Replied(vm));
        Assert.NotNull(vm.Worktree);
        Assert.Same(editor, Assert.Single(model.Code.Buffers));
        Assert.Equal("// mine\n", editor.Text);
        Assert.Equal(git.Repo, model.Code.Root, ignoreCase: true);
        Assert.Contains(AutoWorktree.FilesStayedNotice("app", terminals: false, unsaved: true), Texts(vm, MessageRole.Notice));
        model.Code.Close();
    });

    [Fact]
    public void ANewCodeChatLeavesATerminalInTheOtherChatsWorktreeRunning() => Run(async host =>
    {
        var (model, git) = CodeMode(host);
        var vm = model.NewChat();
        host.Send("Fix the login bug", vm.Id);
        await WaitUntil("the reply", () => Replied(vm));
        var worktree = vm.Worktree!.WorktreePath;
        Assert.Equal(worktree, model.Code.Root, ignoreCase: true);
        var terminal = model.Code.NewTerminal()!;

        var next = model.NewChat();
        Assert.Equal(git.Repo, next.WorkspacePath, ignoreCase: true);
        Assert.Same(terminal, Assert.Single(model.Code.Terminals));
        Assert.Equal(worktree, model.Code.Root, ignoreCase: true);
        Assert.Equal("fix-login-bug", model.FilesShownElsewhere(next));
        model.OpenSession(next.Id); // chosen again while it is on screen
        Assert.Same(terminal, Assert.Single(model.Code.Terminals));
        Assert.True(host.IsUnused(next)); // the bar says it; the chat itself stays a new one
        model.Code.Close();
    });

    // MARK: Git sync

    [Fact]
    public void GitSyncSkipsWorktreeChats() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        // A remote that answers nothing: a sync would say it couldn't fetch.
        WorktreeGit.Run(repo, "remote", "add", "origin", Path.Combine(Dir, "nowhere.git"));
        var vm = (await host.NewWorktreeChatAsync(repo, "Feature"))!;
        host.Send("go", vm.Id);
        await WaitUntil("the reply", () => Replied(vm));
        Assert.DoesNotContain(Texts(vm, MessageRole.Notice), t => t.Contains("Git sync", StringComparison.Ordinal));

        // The same repository's own checkout does sync.
        var checkout = host.NewSession(repo);
        host.Send("go", checkout.Id);
        await WaitUntil("the checkout's reply", () => Replied(checkout));
        Assert.Contains(Texts(checkout, MessageRole.Notice), t => t.Contains("Git sync", StringComparison.Ordinal));
    }, config => config.GitSyncEnabled = true);
}
