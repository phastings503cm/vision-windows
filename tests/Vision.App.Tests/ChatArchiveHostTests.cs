using System.IO;
using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>Archiving chats from the app: the chat leaves the sidebar (and its processes stop), the next chat of its kind opens,
/// Restore brings it back; a worktree chat goes with its worktree only when nothing would be lost (Vision for macOS's
/// archiveSession and archiveWorktreeChat).</summary>
public sealed class ChatArchiveHostTests : RunControlHarness
{
    private new void Run(Func<AgentHost, Task> body, Action<AppConfig>? configure = null) =>
        base.Run(body, configure ?? (config => config.GitSyncEnabled = false));

    private static bool Replied(SessionVM vm) => !vm.Running && vm.Entries.OfType<MessageEntryVM>().Any(m => m.IsAssistant);

    [Fact]
    public void ArchivingTheSelectedChatOpensTheNextOneAndRestoreBringsItBack() => Run(async host =>
    {
        var older = Chat(host);
        var vm = Chat(host);
        host.Send("remember the zebra", vm.Id);
        await WaitUntil("the reply", () => Replied(vm));
        Assert.Equal(vm.Id, host.SelectedId);
        string? opened = null;
        host.ChatArchived += (_, next) => opened = next;

        Assert.True(host.ArchiveSession(vm.Id, AgentHost.ArchivedFromSidebar));
        Assert.Null(host.Session(vm.Id));
        Assert.Equal(older.Id, host.SelectedId);
        Assert.Equal(older.Id, opened);
        Assert.Null(host.Log.Session(vm.Id));
        var archived = Assert.Single(host.Archive.Chats);
        Assert.Equal(AgentHost.ArchivedFromSidebar, archived.Reason);
        Assert.NotNull(archived.StartedAt);
        await host.Archive.PendingWrite;

        var back = host.RestoreArchived(vm.Id)!;
        Assert.Equal(vm.Id, host.SelectedId);
        Assert.Contains(back, host.Sessions);
        Assert.Contains("remember the zebra", Texts(back, MessageRole.User));
        Assert.Empty(host.Archive.Chats);
        // Its Prompts timeline stayed for it.
        Assert.Contains(host.PromptsOf(back), r => r.Text == "remember the zebra");
    });

    [Fact]
    public void AWorkingChatIsNotArchived() => Run(async host =>
    {
        var gate = new TaskCompletionSource();
        Server.Reset((_, _) => new FakeReply.Gated(gate.Task, "Done."));
        var vm = Chat(host);
        host.Send("go", vm.Id);
        await WaitUntil("working", () => vm.Running);
        Assert.False(host.ArchiveSession(vm.Id, AgentHost.ArchivedFromSidebar));
        Assert.Contains(vm, host.Sessions);
        gate.SetResult();
    });

    [Fact]
    public void AnArchivedChatIsGoneAfterARestartUntilRestored() => Run(host =>
    {
        var vm = Chat(host);
        host.ArchiveSession(vm.Id, "x");
        var next = MakeHost();
        Assert.Null(next.Session(vm.Id));
        return Task.CompletedTask;
    });

    [Fact]
    public void DeleteForeverRemovesWhatWasKeptForIt() => Run(async host =>
    {
        var vm = Chat(host);
        host.Send("go", vm.Id);
        await WaitUntil("the reply", () => Replied(vm));
        host.ArchiveSession(vm.Id, "x");
        await host.Archive.PendingWrite;
        host.DeleteArchivedForever(vm.Id);
        Assert.Empty(host.Archive.Chats);
        Assert.Empty(host.PromptStore.Load(vm.Id) ?? []);
    });

    // MARK: Worktree chats

    private string? Repo() => WorktreeGit.Repository(Path.Combine(Dir, "app"));

    [Fact]
    public void ArchivingACleanWorktreeChatRemovesIt() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        var vm = (await host.NewWorktreeChatAsync(repo, "Clean"))!;
        var worktree = vm.Worktree!;
        var reason = await host.ArchiveWorktreeChatAsync(vm);
        Assert.Equal($"Archived; its worktree held nothing to merge, so {worktree.Branch} was removed", reason);
        Assert.False(Directory.Exists(worktree.WorktreePath));
        Assert.DoesNotContain(worktree.Branch, WorktreeGit.Run(repo, "branch", "--list").Output);
        Assert.Null(host.Session(vm.Id));
        Assert.Equal(reason, Assert.Single(host.Archive.Chats).Reason);
        Assert.Empty(host.AllWorktrees);
    });

    [Fact]
    public void UnmergedWorkIsNeverRemoved() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        var vm = (await host.NewWorktreeChatAsync(repo, "Work"))!;
        WorktreeGit.Commit(vm.Worktree!.WorktreePath, "work.txt", "w\n", "work");
        SessionVM? finish = null;
        host.FinishWorktreeRequested += session => finish = session;
        Assert.Null(await host.ArchiveWorktreeChatAsync(vm));
        Assert.Equal("“dsh/work” has work that isn't on main yet, so it wasn't archived. Merge or discard it with Merge This Chat's Worktree…",
            host.Banner);
        Assert.Same(vm, finish);
        Assert.True(Directory.Exists(vm.Worktree.WorktreePath));
        Assert.Contains(vm, host.Sessions);
        Assert.Empty(host.Archive.Chats);
    });

    [Fact]
    public void IgnoredFilesStopIt() => Run(async host =>
    {
        if (Repo() is not { } repo) return;
        WorktreeGit.Commit(repo, ".gitignore", ".env.local\nbin/\n", "ignore");
        var vm = (await host.NewWorktreeChatAsync(repo, "Secrets"))!;
        File.WriteAllText(Path.Combine(vm.Worktree!.WorktreePath, ".env.local"), "SECRET=1\n");
        Directory.CreateDirectory(Path.Combine(vm.Worktree.WorktreePath, "bin"));
        File.WriteAllText(Path.Combine(vm.Worktree.WorktreePath, "bin", "app.dll"), "1");
        Assert.Null(await host.ArchiveWorktreeChatAsync(vm));
        Assert.Equal("“dsh/secrets” wasn't archived: its worktree holds files .gitignore hides (“.env.local”), which removing it would delete. " +
                     "Copy what you need, then use Merge This Chat's Worktree…", host.Banner);
        Assert.True(File.Exists(Path.Combine(vm.Worktree.WorktreePath, ".env.local")));
    });

    [Fact]
    public void AGoneFolderSaysSo() => Run(async host =>
    {
        var git = new ScriptedGit(Path.Combine(Dir, "app"));
        host.Worktrees = git.Make();
        var vm = (await host.NewWorktreeChatAsync(git.Repo, "Gone"))!;
        Directory.Delete(vm.Worktree!.WorktreePath, recursive: true);
        Assert.Equal("Archived; its worktree folder was already gone", await host.ArchiveWorktreeChatAsync(vm));
        Assert.DoesNotContain(git.Calls, c => c.StartsWith("worktree remove", StringComparison.Ordinal));
        // Restored, it reopens in its repository.
        var back = host.RestoreArchived(vm.Id)!;
        Assert.Null(back.Worktree);
        Assert.Equal(git.Repo, back.Cwd);
    });

    [Fact]
    public void AnArchiveThatWaitedBehindAnotherGitJobChecksAgain() => Run(async host =>
    {
        var git = new ScriptedGit(Path.Combine(Dir, "app")) { RemoveGate = new TaskCompletionSource() };
        host.Worktrees = git.Make();
        var other = (await host.NewWorktreeChatAsync(git.Repo, "Other"))!;
        var vm = (await host.NewWorktreeChatAsync(git.Repo, "Busy"))!;
        // Another chat's discard holds the checkout's git (at its worktree remove) while this one is archived.
        var discarding = host.DiscardWorktreeAsync(other);
        await WaitUntil("the other's remove", () => git.Calls.Any(c => c.StartsWith("worktree remove", StringComparison.Ordinal)));
        var archiving = host.ArchiveWorktreeChatAsync(vm);
        await WaitUntil("git looking", () => git.Calls.Contains("status --porcelain --ignored"));
        await Task.Delay(100);
        vm.Running = true; // a message sent while it waited its turn
        git.RemoveGate.SetResult();
        await discarding;
        Assert.Null(await archiving);
        Assert.Contains(vm, host.Sessions);
        Assert.True(Directory.Exists(vm.Worktree!.WorktreePath)); // never pulled from under the turn
        Assert.Single(git.Calls, c => c.StartsWith("worktree remove", StringComparison.Ordinal));
        Assert.Empty(host.Archive.Chats);
        vm.Running = false;
    });

    [Fact]
    public void AChatThatStartedRunningMeanwhileStays() => Run(async host =>
    {
        var git = new ScriptedGit(Path.Combine(Dir, "app")) { IgnoredGate = new TaskCompletionSource() };
        host.Worktrees = git.Make();
        var vm = (await host.NewWorktreeChatAsync(git.Repo, "Busy"))!;
        var archiving = host.ArchiveWorktreeChatAsync(vm);
        await WaitUntil("git looking", () => git.Calls.Contains("status --porcelain --ignored"));
        vm.Running = true; // a message sent while git looked
        git.IgnoredGate.SetResult();
        Assert.Null(await archiving);
        Assert.Contains(vm, host.Sessions);
        Assert.DoesNotContain(git.Calls, c => c.StartsWith("worktree remove", StringComparison.Ordinal));
        vm.Running = false;
    });
}
