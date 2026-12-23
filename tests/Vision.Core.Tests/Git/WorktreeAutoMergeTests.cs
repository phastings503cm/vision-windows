using Vision.Core;
using Xunit;

namespace Vision.Core.Tests.Git;

/// <summary>Auto-merge against real git: fast-forward, merge commit, conflict abort, and the refusals (Vision for macOS's
/// WorktreeAutoMergeTests). Skipped where there is no git.</summary>
public sealed class WorktreeAutoMergeTests : IDisposable
{
    private readonly RealGitRepository? _git = RealGitRepository.Available ? new RealGitRepository() : null;
    private readonly GitWorktrees _worktrees = new();

    public void Dispose() => _git?.Dispose();

    [Fact]
    public async Task FastForwardsWhenTheBaseHasNotMoved()
    {
        if (_git is not { } git) return;
        var reference = await _worktrees.Create(git.Repo, "Feature");
        git.Commit(reference.WorktreePath, "a.txt", "a\n", "add a");
        git.Commit(reference.WorktreePath, "b.txt", "b\n", "add b");

        var result = await _worktrees.AutoMerge(reference, "Feature");
        Assert.Equal(new WorktreeAutoMergeResult.FastForwarded(2), result);
        Assert.True(result.Merged);
        Assert.Equal(git.Rev(reference.Branch), git.Rev("main")); // main moved up to the branch, no merge commit
        Assert.True(File.Exists(Path.Combine(git.Repo, "b.txt")));
        Assert.Contains("fast-forwarded", result.Notice(reference));

        // Nothing new since: nothing happens, and nothing is said.
        var again = await _worktrees.AutoMerge(reference, "Feature");
        Assert.Equal(new WorktreeAutoMergeResult.NothingToMerge(), again);
        Assert.Null(again.Notice(reference));
    }

    [Fact]
    public async Task MakesAMergeCommitWhenTheBaseMovedOn()
    {
        if (_git is not { } git) return;
        var reference = await _worktrees.Create(git.Repo, "Side");
        git.Commit(reference.WorktreePath, "feature.txt", "f\n", "feature");
        git.Commit(git.Repo, "other.txt", "o\n", "meanwhile on main");

        var result = await _worktrees.AutoMerge(reference, "Side");
        Assert.Equal(new WorktreeAutoMergeResult.MergeCommit(1), result);
        var parents = git.Git("rev-list", "--parents", "-n", "1", "main").Output.Trim().Split(' ');
        Assert.Equal(3, parents.Length); // a merge commit has two parents
        Assert.True(File.Exists(Path.Combine(git.Repo, "feature.txt")));
        Assert.Contains("with a merge commit (1 commit)", result.Notice(reference));
    }

    [Fact]
    public async Task AConflictIsAbortedAndLeavesTheBaseAlone()
    {
        if (_git is not { } git) return;
        var reference = await _worktrees.Create(git.Repo, "Clash");
        git.Commit(reference.WorktreePath, "README.md", "from the branch\n", "branch edit");
        git.Commit(git.Repo, "README.md", "from main\n", "main edit");
        var before = git.Rev("main");

        var result = await _worktrees.AutoMerge(reference, "Clash");
        Assert.Equal(new WorktreeAutoMergeResult.Conflict(["README.md"]), result);
        Assert.True(result.IsProblem);
        Assert.Equal(before, git.Rev("main"));
        Assert.Equal("", git.Git("status", "--porcelain").Output); // no half-merged state is left behind
        Assert.NotEqual(0, git.Git("rev-parse", "--verify", "--quiet", "MERGE_HEAD").Code);
        Assert.Contains("aborted", result.Notice(reference));
    }

    [Fact]
    public async Task UncommittedEditsWaitButUntrackedFilesDoNot()
    {
        if (_git is not { } git) return;
        var reference = await _worktrees.Create(git.Repo, "Wip");
        git.Commit(reference.WorktreePath, "done.txt", "d\n", "done part");
        git.Write(reference.WorktreePath, "README.md", "half-edited\n");
        var waited = await _worktrees.AutoMerge(reference, "Wip");
        Assert.Equal(new WorktreeAutoMergeResult.SkippedUncommitted(1), waited);
        Assert.False(File.Exists(Path.Combine(git.Repo, "done.txt")));
        Assert.Contains("1 file has uncommitted changes", waited.Notice(reference));

        git.GitIn(reference.WorktreePath, "checkout", "--", "README.md");
        git.Write(reference.WorktreePath, "build.log", "noise\n"); // untracked output
        Assert.Equal(new WorktreeAutoMergeResult.FastForwarded(1), await _worktrees.AutoMerge(reference, "Wip"));
    }

    [Fact]
    public async Task RefusesWhenTheMainCheckoutIsOnAnotherBranchOrDirty()
    {
        if (_git is not { } git) return;
        var reference = await _worktrees.Create(git.Repo, "Elsewhere");
        git.Commit(reference.WorktreePath, "x.txt", "x\n", "x");
        git.Git("switch", "-q", "-c", "other");
        var elsewhere = Assert.IsType<WorktreeAutoMergeResult.Refused>(await _worktrees.AutoMerge(reference, "Elsewhere"));
        Assert.Contains("“other”", elsewhere.Why);

        git.Git("switch", "-q", "main");
        git.Write(git.Repo, "README.md", "dirty\n");
        var dirty = Assert.IsType<WorktreeAutoMergeResult.Refused>(await _worktrees.AutoMerge(reference, "Elsewhere"));
        Assert.Contains("uncommitted", dirty.Why);
        Assert.StartsWith("🔀 Auto-merge didn't run: ", new WorktreeAutoMergeResult.Refused(dirty.Why).Notice(reference));
    }

    [Theory]
    [InlineData(true, PromptOutcome.Completed, null, true)]
    [InlineData(true, PromptOutcome.Issues, null, false)] // a check failed, also when a goal was accepted with it
    [InlineData(true, PromptOutcome.NeedsYou, null, false)]
    [InlineData(true, PromptOutcome.Failed, null, false)]
    [InlineData(true, PromptOutcome.Stopped, null, false)]
    [InlineData(false, PromptOutcome.Completed, null, false)] // paused at the turn cap, going in circles, stopped short
    [InlineData(true, PromptOutcome.Completed, "All in: the tests pass.", true)] // the chat carried on by itself
    [InlineData(true, PromptOutcome.Completed, "", true)]
    [InlineData(true, PromptOutcome.Completed, "I looked.\nError: 3 tests still fail", false)]
    [InlineData(true, PromptOutcome.Completed, "- Build FAILED", false)]
    [InlineData(true, PromptOutcome.Completed, "It used to print this:\n```\nError: no config\n```\nNot any more.", true)]
    public void OnlyWorkThatFinishedWithoutAFailureMerges(bool finished, PromptOutcome outcome, string? uncheckedReply, bool merges) =>
        Assert.Equal(merges, WorktreeAutoMerge.MergesAfter(finished, outcome, uncheckedReply));

    [Fact]
    public void TheNoticesSayWhatHappened()
    {
        var reference = new WorktreeRef("/r", "/w", "vision/x", "main");
        Assert.Equal("🔀 Auto-merge: fast-forwarded “main” to “vision/x” (1 commit). Nothing was pushed.",
            new WorktreeAutoMergeResult.FastForwarded(1).Notice(reference));
        Assert.Equal("🔀 Auto-merge: merged “vision/x” into “main” with a merge commit (3 commits). Nothing was pushed.",
            new WorktreeAutoMergeResult.MergeCommit(3).Notice(reference));
        Assert.StartsWith("🔀 Auto-merge waited: 2 files have uncommitted changes in the worktree.",
            new WorktreeAutoMergeResult.SkippedUncommitted(2).Notice(reference));
        var many = new WorktreeAutoMergeResult.Conflict(["a", "b", "c", "d", "e", "f", "g"]).Notice(reference)!;
        Assert.Contains("conflicts (a, b, c, d, e, f, …)", many);
        Assert.False(new WorktreeAutoMergeResult.SkippedUncommitted(1).IsProblem);
        Assert.False(new WorktreeAutoMergeResult.NothingToMerge().Merged);
    }
}

/// <summary>The worktree a first message makes, against real git (Vision for macOS's AutoWorktreeGitTests).</summary>
public sealed class AutoWorktreeGitTests : IDisposable
{
    private readonly RealGitRepository? _git = RealGitRepository.Available ? new RealGitRepository() : null;
    private readonly GitWorktrees _worktrees = new();

    public void Dispose() => _git?.Dispose();

    [Fact]
    public async Task TheBranchIsNamedAfterThePrompt()
    {
        if (_git is not { } git) return;
        var reference = await _worktrees.CreateForPrompt(git.Repo, "Fix the login bug");
        Assert.Equal("vision/fix-login-bug", reference.Branch);
        Assert.Equal("main", reference.BaseBranch);
        Assert.Equal(Path.Combine(git.Root, "app-worktrees", "fix-login-bug"), reference.WorktreePath);
        Assert.True(File.Exists(Path.Combine(reference.WorktreePath, "README.md")));
    }

    [Fact]
    public async Task ParallelChatsWithTheSamePromptEachGetTheirOwn()
    {
        if (_git is not { } git) return;
        var first = await _worktrees.CreateForPrompt(git.Repo, "Fix the login bug");
        var second = await _worktrees.CreateForPrompt(git.Repo, "fix login bug");
        Assert.Equal("vision/fix-login-bug-2", second.Branch);
        Assert.NotEqual(first.WorktreePath, second.WorktreePath);
    }

    [Fact]
    public async Task TwoMadeAtTheSameMomentDontCollide()
    {
        if (_git is not { } git) return;
        var made = await Task.WhenAll(
            Task.Run(() => _worktrees.CreateForPrompt(git.Repo, "Fix the login bug")),
            Task.Run(() => _worktrees.CreateForPrompt(git.Repo, "Fix the login bug")));
        Assert.Equal(["vision/fix-login-bug", "vision/fix-login-bug-2"], made.Select(r => r.Branch).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ANameTakenByABranchOrAFolderIsSkipped()
    {
        if (_git is not { } git) return;
        git.Git("branch", "vision/add-search");
        Directory.CreateDirectory(Path.Combine(git.Root, "app-worktrees", "add-search-2"));
        var reference = await _worktrees.CreateForPrompt(git.Repo, "add search");
        Assert.Equal("vision/add-search-3", reference.Branch);
    }

    [Fact]
    public async Task UncommittedChangesInTheCheckoutDontStopIt()
    {
        if (_git is not { } git) return;
        git.Write(git.Repo, "README.md", "changed\n");
        var reference = await _worktrees.CreateForPrompt(git.Repo, "work");
        // Cut from the last commit; the checkout's edits stay where they are.
        Assert.Equal("hello\n", File.ReadAllText(Path.Combine(reference.WorktreePath, "README.md")));
    }

    [Fact]
    public async Task ADetachedHeadIsReported()
    {
        if (_git is not { } git) return;
        git.Git("checkout", "-q", "--detach");
        var error = await Assert.ThrowsAsync<WorktreeException>(() => _worktrees.CreateForPrompt(git.Repo, "anything"));
        Assert.Contains("detached HEAD", error.Message);
    }

    [Fact]
    public async Task TheManualFlowKeepsItsOwnPrefix()
    {
        if (_git is not { } git) return;
        var reference = await _worktrees.Create(git.Repo, "Fix the login bug");
        Assert.Equal("dsh/fix-the-login-bug", reference.Branch);
    }

    [Fact]
    public async Task IgnoredFilesWorthKeepingLeaveBuildOutputOut()
    {
        if (_git is not { } git) return;
        git.Write(git.Repo, ".gitignore", ".env.local\nnode_modules/\n.build/\nfixtures/\nbin/\nobj/\n");
        git.Git("add", "-A");
        git.Git("commit", "-qm", "ignore");
        var reference = await _worktrees.Create(git.Repo, "keep");
        git.Write(reference.WorktreePath, ".env.local", "SECRET=1\n");
        Directory.CreateDirectory(Path.Combine(reference.WorktreePath, "node_modules", "x"));
        git.Write(Path.Combine(reference.WorktreePath, "node_modules", "x"), "index.js", "1\n");
        Directory.CreateDirectory(Path.Combine(reference.WorktreePath, "bin"));
        git.Write(Path.Combine(reference.WorktreePath, "bin"), "app.dll", "1\n");
        Assert.Equal([".env.local"], await _worktrees.IgnoredFiles(reference));
        Assert.False((await _worktrees.Status(reference)).HasWork); // status alone calls it clean
    }
}
