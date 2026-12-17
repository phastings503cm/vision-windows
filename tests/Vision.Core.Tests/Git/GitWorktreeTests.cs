using Vision.Core;
using Xunit;

namespace Vision.Core.Tests.Git;

/// <summary>A chat in its own worktree: cut, inspect, merge back — and every case where it refuses to guess. A scripted fake
/// `git` stands in for the real one, as in Vision for macOS's GitWorktreesTests.</summary>
public sealed class GitWorktreeTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-worktrees");

    public void Dispose() => _root.Dispose();

    private sealed class Fake
    {
        public required Func<string, (int Code, string Output)> Answer { get; init; }
        public List<string> Calls { get; } = [];

        public GitWorktrees Make() => new(async (cwd, args, timeout, cancellationToken) =>
        {
            var joined = string.Join(" ", args);
            lock (Calls) Calls.Add(joined);
            await Task.Yield();
            return Answer(joined);
        });
    }

    // MARK: Names and paths

    [Theory]
    [InlineData("Fix the login  bug!", "fix-the-login-bug")]
    [InlineData("feature/My Task", "feature-my-task")]
    [InlineData("   ", "chat")]
    [InlineData("!!!", "chat")]
    [InlineData("Ünïcode task", "n-code-task")]
    public void TitlesBecomeSafeNames(string title, string slug) => Assert.Equal(slug, GitWorktrees.Slug(title));

    [Fact]
    public void ALongTitleIsCappedAndNeverEndsInADash()
    {
        var slug = GitWorktrees.Slug(new string('a', 100) + " b");
        Assert.True(slug.Length <= 40);
        Assert.False(slug.EndsWith('-'));
    }

    [Fact]
    public void WorktreesLiveBesideTheirRepository()
    {
        var repo = Path.Combine(_root.Path, "app");
        Assert.Equal(Path.Combine(_root.Path, "app-worktrees"), GitWorktrees.Container(repo));
    }

    private static string Trimmed(string text) => text.Trim();

    // MARK: Create

    [Fact]
    public async Task CreatingOneCutsABranchFromTheCurrentOne()
    {
        var repo = Path.Combine(_root.Path, "app");
        Directory.CreateDirectory(repo);
        var fake = new Fake
        {
            Answer = args => args.Contains("--git-common-dir") ? (0, Path.Combine(repo, ".git") + "\n")
                : args.Contains("--verify") && args.Contains("HEAD") && !args.Contains("refs/heads") ? (0, "abc123\n")
                : args.Contains("--verify") && args.Contains("refs/heads") ? (1, "")
                : args.Contains("symbolic-ref") ? (0, "main\n")
                : args.StartsWith("worktree add") ? (0, "")
                : (0, ""),
        };
        var reference = await fake.Make().Create(repo, "Fix the login bug");

        Assert.Equal("main", reference.BaseBranch);
        Assert.Equal("dsh/fix-the-login-bug", reference.Branch);
        Assert.StartsWith(Path.Combine(_root.Path, "app-worktrees"), reference.WorktreePath);
        Assert.Contains(fake.Calls, c => c.StartsWith("worktree add -b dsh/fix-the-login-bug"));
    }

    [Fact]
    public async Task ATakenNameGetsANumber()
    {
        var repo = Path.Combine(_root.Path, "app");
        Directory.CreateDirectory(repo);
        var fake = new Fake
        {
            Answer = args => args.Contains("--git-common-dir") ? (0, Path.Combine(repo, ".git"))
                : args.Contains("--verify") && !args.Contains("refs/heads") ? (0, "abc123")
                : args.Contains("--verify") && args.Contains("refs/heads/dsh/fix-2") ? (1, "")
                : args.Contains("--verify") && args.Contains("refs/heads/dsh/fix") ? (0, "exists")
                : args.Contains("symbolic-ref") ? (0, "main")
                : (0, ""),
        };
        var reference = await fake.Make().Create(repo, "Fix");
        Assert.Equal("dsh/fix-2", reference.Branch);
    }

    [Fact]
    public async Task AFolderThatIsNotARepoIsRefused()
    {
        var fake = new Fake { Answer = args => (128, "fatal: not a git repository\n") };
        await Assert.ThrowsAsync<WorktreeException>(() => fake.Make().Create(_root.Path, "t"));
    }

    [Fact]
    public async Task ARepositoryWithNoCommitsIsRefused()
    {
        var repo = Path.Combine(_root.Path, "app");
        Directory.CreateDirectory(repo);
        var fake = new Fake
        {
            Answer = args => args.Contains("--git-common-dir") ? (0, Path.Combine(repo, ".git"))
                : args.Contains("--verify") ? (1, "")
                : (0, ""),
        };
        var error = await Assert.ThrowsAsync<WorktreeException>(() => fake.Make().Create(repo, "t"));
        Assert.Contains("no commits", error.Message);
    }

    [Fact]
    public async Task ADetachedHeadIsRefused()
    {
        var repo = Path.Combine(_root.Path, "app");
        Directory.CreateDirectory(repo);
        var fake = new Fake
        {
            Answer = args => args.Contains("--git-common-dir") ? (0, Path.Combine(repo, ".git"))
                : args.Contains("symbolic-ref") ? (1, "")
                : (0, "abc123"),
        };
        var error = await Assert.ThrowsAsync<WorktreeException>(() => fake.Make().Create(repo, "t"));
        Assert.Contains("detached HEAD", error.Message);
    }

    // MARK: Status

    [Fact]
    public async Task StatusCountsCommitsAndChanges()
    {
        var path = Path.Combine(_root.Path, "wt");
        Directory.CreateDirectory(path);
        var reference = new WorktreeRef(Path.Combine(_root.Path, "app"), path, "dsh/x", "main");
        var fake = new Fake
        {
            Answer = args => args.StartsWith("rev-list") ? (0, "2\t3\n")
                : args.StartsWith("status") ? (0, " M a.cs\n?? b.cs\n")
                : (0, ""),
        };
        var status = await fake.Make().Status(reference);

        Assert.Equal(3, status.Ahead);
        Assert.Equal(2, status.Behind);
        Assert.Equal(2, status.Changes.Count);
        Assert.True(status.IsDirty);
        Assert.True(status.HasWork);
    }

    [Fact]
    public async Task AGoneFolderIsReportedAsGone()
    {
        var reference = new WorktreeRef(_root.Path, Path.Combine(_root.Path, "missing"), "dsh/x", "main");
        var status = await new GitWorktrees().Status(reference);
        Assert.False(status.Exists);
    }

    // MARK: Merge

    private WorktreeRef Ready(string name = "wt")
    {
        var path = Path.Combine(_root.Path, name);
        Directory.CreateDirectory(path);
        return new WorktreeRef(Path.Combine(_root.Path, "app"), path, "dsh/fix", "main");
    }

    [Fact]
    public async Task MergingPutsTheBranchIn()
    {
        var reference = Ready();
        var fake = new Fake
        {
            Answer = args => args.StartsWith("rev-list") ? (0, "0\t2\n")
                : args.StartsWith("status") ? (0, "")
                : args.StartsWith("symbolic-ref") ? (0, "main\n")
                : args.StartsWith("merge -q --no-ff") ? (0, "")
                : (0, ""),
        };
        var outcome = await fake.Make().Merge(reference, "Fix it");
        Assert.Equal(new WorktreeMergeOutcome.Merged(2), outcome);
    }

    [Fact]
    public async Task AConflictingMergeIsAbortedAndTheFilesAreNamed()
    {
        var reference = Ready();
        var fake = new Fake
        {
            Answer = args => args.StartsWith("rev-list") ? (0, "0\t1\n")
                : args.StartsWith("status --porcelain --untracked-files") ? (0, "")
                : args.StartsWith("status") ? (0, "")
                : args.StartsWith("symbolic-ref") ? (0, "main\n")
                : args.StartsWith("merge -q --no-ff") ? (1, "CONFLICT\n")
                : args.StartsWith("diff --name-only") || args.StartsWith("diff --name-only") ? (0, "src/App.cs\n")
                : args.StartsWith("rev-parse --verify --quiet MERGE_HEAD") ? (0, "abc")
                : (0, ""),
        };
        var outcome = await fake.Make().Merge(reference, "Fix it");

        var conflict = Assert.IsType<WorktreeMergeOutcome.Conflict>(outcome);
        Assert.Equal(["src/App.cs"], conflict.Files);
        Assert.Contains("merge --abort", fake.Calls);
    }

    [Fact]
    public async Task ADirtyWorktreeIsNotMerged()
    {
        var reference = Ready();
        var fake = new Fake
        {
            Answer = args => args.StartsWith("rev-list") ? (0, "0\t1\n")
                : args.StartsWith("status") ? (0, " M a.cs\n")
                : (0, ""),
        };
        var outcome = await fake.Make().Merge(reference, "x");
        var refused = Assert.IsType<WorktreeMergeOutcome.Refused>(outcome);
        Assert.Contains("uncommitted changes", refused.Why);
    }

    [Fact]
    public async Task TheMainCheckoutOnAnotherBranchRefuses()
    {
        var reference = Ready();
        var fake = new Fake
        {
            Answer = args => args.StartsWith("rev-list") ? (0, "0\t1\n")
                : args.StartsWith("status") ? (0, "")
                : args.StartsWith("symbolic-ref") ? (0, "develop\n")
                : (0, ""),
        };
        var outcome = await fake.Make().Merge(reference, "x");
        var refused = Assert.IsType<WorktreeMergeOutcome.Refused>(outcome);
        Assert.Contains("not “main”", refused.Why);
    }

    [Fact]
    public async Task ADirtyMainCheckoutRefuses()
    {
        var reference = Ready();
        var fake = new Fake
        {
            Answer = args => args.StartsWith("rev-list") ? (0, "0\t1\n")
                : args.StartsWith("status --porcelain --untracked-files") ? (0, " M main.cs\n")
                : args.StartsWith("status") ? (0, "")
                : args.StartsWith("symbolic-ref") ? (0, "main\n")
                : (0, ""),
        };
        var outcome = await fake.Make().Merge(reference, "x");
        var refused = Assert.IsType<WorktreeMergeOutcome.Refused>(outcome);
        Assert.Contains("main checkout has uncommitted changes", refused.Why);
    }

    [Fact]
    public async Task AnEmptyBranchHasNothingToMerge()
    {
        var reference = Ready();
        var fake = new Fake
        {
            Answer = args => args.StartsWith("rev-list") ? (0, "0\t0\n")
                : args.StartsWith("status") ? (0, "")
                : (0, ""),
        };
        Assert.IsType<WorktreeMergeOutcome.NothingToMerge>(await fake.Make().Merge(reference, "x"));
    }

    // MARK: Clean up

    [Fact]
    public async Task CleaningUpRemovesTheWorktreeAndTheBranch()
    {
        var reference = Ready();
        var fake = new Fake { Answer = _ => (0, "") };
        await fake.Make().CleanUp(reference);
        Assert.Contains($"worktree remove {reference.WorktreePath}", fake.Calls);
        Assert.Contains("branch -d dsh/fix", fake.Calls);
        Assert.DoesNotContain(fake.Calls, c => c.Contains("--force"));
    }

    [Fact]
    public async Task AnUnmergedBranchThatGitKeepsIsSaidSo()
    {
        var reference = Ready();
        var fake = new Fake
        {
            Answer = args => args.StartsWith("branch -d") ? (1, "error: the branch 'dsh/fix' is not fully merged") : (0, ""),
        };
        var error = await Assert.ThrowsAsync<WorktreeException>(() => fake.Make().CleanUp(reference));
        Assert.Contains("kept branch", error.Message);
    }

    [Fact]
    public async Task DiscardIsTheOnlyOneThatForces()
    {
        var reference = Ready();
        var fake = new Fake { Answer = _ => (0, "") };
        await fake.Make().Discard(reference);
        Assert.Contains(fake.Calls, c => c.Contains("worktree remove --force"));
        Assert.Contains("branch -D dsh/fix", fake.Calls);
    }

    [Fact]
    public async Task CommittingEverythingUsesAddAllAndACommit()
    {
        var reference = Ready();
        var fake = new Fake { Answer = _ => (0, "") };
        await fake.Make().CommitAll(reference, "Work in progress");
        Assert.Contains("add -A", fake.Calls);
        Assert.Contains(fake.Calls, c => c.StartsWith("commit -q -m"));
    }
}
