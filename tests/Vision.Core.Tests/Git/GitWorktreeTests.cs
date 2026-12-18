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
                : args.Contains("--verify") ? (0, "abc123")
                : args.StartsWith("for-each-ref") ? (0, "refs/heads/dsh/fix\n")
                : args.Contains("symbolic-ref") ? (0, "main")
                : (0, ""),
        };
        var reference = await fake.Make().Create(repo, "Fix");
        Assert.Equal("dsh/fix-2", reference.Branch);
        // Every branch under the prefix is listed once, rather than one git call per candidate.
        Assert.Single(fake.Calls, c => c.StartsWith("for-each-ref"));
        Assert.Contains("for-each-ref --format=%(refname) refs/heads/dsh/", fake.Calls);
    }

    // MARK: A first message's worktree (Use worktree)

    /// <summary>A repository at <c>app</c> on <c>main</c> with one commit, whose git answers <paramref name="add"/> for each
    /// <c>worktree add</c> (by attempt) and lists <paramref name="branches"/> under the prefix.</summary>
    private (string Repo, Fake Fake) Repository(Func<int, (int, string)>? add = null, string branches = "", string head = "main")
    {
        var repo = Path.Combine(_root.Path, "app");
        Directory.CreateDirectory(repo);
        var adds = 0;
        var fake = new Fake
        {
            Answer = args => args.Contains("--git-common-dir") ? (0, Path.Combine(repo, ".git") + "\n")
                : args.Contains("--verify") ? (0, "abc123\n")
                : args.StartsWith("symbolic-ref") ? head.Length == 0 ? (1, "") : (0, head + "\n")
                : args.StartsWith("for-each-ref") ? (0, branches)
                : args.StartsWith("worktree add") ? (add ?? (_ => (0, "")))(Interlocked.Increment(ref adds))
                : (0, ""),
        };
        return (repo, fake);
    }

    [Fact]
    public async Task ThePromptNamesTheBranch()
    {
        var (repo, fake) = Repository();
        var reference = await fake.Make().CreateForPrompt(repo, "Fix the login bug");
        Assert.Equal("vision/fix-login-bug", reference.Branch);
        Assert.Equal(Path.Combine(_root.Path, "app-worktrees", "fix-login-bug"), reference.WorktreePath);
        Assert.Equal("main", reference.BaseBranch);
        Assert.Equal(repo, reference.RepoPath);
        Assert.Contains($"worktree add -b vision/fix-login-bug {reference.WorktreePath} main", fake.Calls);
        Assert.Contains("for-each-ref --format=%(refname) refs/heads/vision/", fake.Calls);
        Assert.Null(reference.AutoMerge); // off until the chat turns it on
    }

    [Fact]
    public async Task ANameTakenByABranchOrAFolderIsSkipped()
    {
        var (repo, fake) = Repository(branches: "refs/heads/vision/add-search\r\n");
        Directory.CreateDirectory(Path.Combine(_root.Path, "app-worktrees", "add-search-2"));
        var reference = await fake.Make().CreateForPrompt(repo, "add search");
        Assert.Equal("vision/add-search-3", reference.Branch);
    }

    [Fact]
    public async Task ALostRaceTriesTheNextName()
    {
        var (repo, fake) = Repository(add: attempt => attempt == 1
            ? (128, "fatal: a branch named 'vision/fix-login-bug' already exists")
            : (0, ""));
        var reference = await fake.Make().CreateForPrompt(repo, "Fix the login bug");
        Assert.Equal("vision/fix-login-bug-2", reference.Branch);
        Assert.Equal(2, fake.Calls.Count(c => c.StartsWith("worktree add")));
        Assert.Equal(2, fake.Calls.Count(c => c.StartsWith("for-each-ref"))); // one listing per attempt
    }

    [Fact]
    public async Task ALockedRefIsRetried()
    {
        var (repo, fake) = Repository(add: attempt => attempt == 1
            ? (128, "fatal: cannot lock ref 'refs/heads/vision/fix': Unable to create '.git/refs/heads/vision/fix.lock': File exists.")
            : (0, ""));
        var reference = await fake.Make().CreateForPrompt(repo, "fix");
        Assert.Equal("vision/fix-2", reference.Branch);
    }

    [Fact]
    public async Task GivesUpAfterFiveAttempts()
    {
        var (repo, fake) = Repository(add: _ => (128, "fatal: a branch named 'x' already exists"));
        var error = await Assert.ThrowsAsync<WorktreeException>(() => fake.Make().CreateForPrompt(repo, "fix"));
        Assert.StartsWith("Couldn't create the worktree:", error.Message);
        Assert.Equal(GitWorktrees.MaxCreateAttempts, fake.Calls.Count(c => c.StartsWith("worktree add")));
    }

    [Fact]
    public async Task AnotherFailureIsNotRetried()
    {
        var (repo, fake) = Repository(add: _ => (128, "fatal: invalid reference: main"));
        var error = await Assert.ThrowsAsync<WorktreeException>(() => fake.Make().CreateForPrompt(repo, "fix"));
        Assert.Equal("Couldn't create the worktree: fatal: invalid reference: main", error.Message);
        Assert.Single(fake.Calls, c => c.StartsWith("worktree add"));
    }

    [Fact]
    public async Task TheManualFlowKeepsItsOwnPrefix()
    {
        var (repo, fake) = Repository();
        var reference = await fake.Make().Create(repo, "Fix the login bug");
        Assert.Equal("dsh/fix-the-login-bug", reference.Branch);
    }

    [Fact]
    public async Task ADetachedHeadIsReportedForAPromptToo()
    {
        var (repo, fake) = Repository(head: "");
        var error = await Assert.ThrowsAsync<WorktreeException>(() => fake.Make().CreateForPrompt(repo, "anything"));
        Assert.Contains("detached HEAD", error.Message);
        Assert.DoesNotContain(fake.Calls, c => c.StartsWith("worktree add"));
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

    [Fact]
    public async Task OnlyAnAutoMergeFastForwards()
    {
        var reference = Ready();
        var fake = new Fake
        {
            Answer = args => args.StartsWith("rev-list") ? (0, "0\t1\n")
                : args.StartsWith("status") ? (0, "")
                : args.StartsWith("symbolic-ref") ? (0, "main\n")
                : args.StartsWith("rev-parse main") || args.StartsWith("rev-parse dsh/fix") ? (0, "abc\n")
                : (0, ""),
        };
        Assert.IsType<WorktreeMergeOutcome.Merged>(await fake.Make().Merge(reference, "x"));
        Assert.Contains(fake.Calls, c => c.StartsWith("merge -q --no-ff"));
        Assert.DoesNotContain(fake.Calls, c => c.StartsWith("merge -q --ff "));

        var auto = new Fake { Answer = fake.Answer };
        Assert.Equal(new WorktreeAutoMergeResult.FastForwarded(1), await auto.Make().AutoMerge(reference, "x"));
        Assert.Contains(auto.Calls, c => c.StartsWith("merge -q --ff --no-edit"));
        Assert.DoesNotContain(auto.Calls, c => c.Contains("--no-ff"));
    }

    [Fact]
    public async Task AnAutoMergeWaitsForTrackedEditsButNotUntrackedFiles()
    {
        var reference = Ready();
        var status = " M a.cs\n?? build.log\n";
        var fake = new Fake
        {
            Answer = args => args.StartsWith("rev-list") ? (0, "0\t1\n")
                : args.StartsWith("status --porcelain --untracked-files") ? (0, "")
                : args.StartsWith("status") ? (0, status)
                : args.StartsWith("symbolic-ref") ? (0, "main\n")
                : args.StartsWith("rev-parse main") ? (0, "one\n")
                : args.StartsWith("rev-parse dsh/fix") ? (0, "two\n")
                : (0, ""),
        };
        var git = fake.Make();
        Assert.Equal(new WorktreeAutoMergeResult.SkippedUncommitted(1), await git.AutoMerge(reference, "x"));
        status = "?? build.log\n";
        Assert.Equal(new WorktreeAutoMergeResult.MergeCommit(1), await git.AutoMerge(reference, "x")); // the base had moved on
    }

    // MARK: Ignored files worth keeping

    [Fact]
    public void BuildOutputIsNotWorthKeeping()
    {
        Assert.Equal(["fixtures/", "with space.txt"],
            GitWorktrees.IgnoredWorthKeeping("!! .build/\n!! fixtures/\n?? new.txt\n!! a/.DS_Store\n!! \"with space.txt\"\n"));
        Assert.Equal([".env.local"], GitWorktrees.IgnoredWorthKeeping("!! bin/\r\n!! obj/\r\n!! .env.local\r\n"));
        Assert.Equal(["notes/todo.md"],
            GitWorktrees.IgnoredWorthKeeping("!! src/App/bin/Debug/app.dll\n!! .vs/\n!! Thumbs.db\n!! x/desktop.ini\n!! node_modules/\n!! a.pyc\n!! notes/todo.md\n"));
    }

    [Fact]
    public async Task AGoneWorktreeHasNoIgnoredFiles()
    {
        var reference = new WorktreeRef(_root.Path, Path.Combine(_root.Path, "missing"), "dsh/x", "main");
        var fake = new Fake { Answer = _ => (0, "!! .env.local\n") };
        Assert.Empty(await fake.Make().IgnoredFiles(reference));
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task StatusCanCallAWorktreeCleanThatHoldsIgnoredFiles()
    {
        var reference = Ready();
        var fake = new Fake
        {
            Answer = args => args.StartsWith("rev-list") ? (0, "0\t0\n")
                : args == "status --porcelain --ignored" ? (0, "!! .env.local\n!! node_modules/\n")
                : args.StartsWith("status") ? (0, "")
                : (0, ""),
        };
        var git = fake.Make();
        Assert.False((await git.Status(reference)).HasWork);
        Assert.Equal([".env.local"], await git.IgnoredFiles(reference));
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
