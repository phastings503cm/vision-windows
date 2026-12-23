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
        Server.Reset((seen, _) => seen.Fresh
            ? new FakeReply.ToolCall("write_file", """{"file_path":"notes.txt","content":"draft\n"}""")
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
