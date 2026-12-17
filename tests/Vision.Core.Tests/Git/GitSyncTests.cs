using Vision.Core;
using Xunit;

namespace Vision.Core.Tests.Git;

/// <summary>Keeping the branch level with origin: fetch, fast-forward, push, rebase — and every case where it refuses to guess.
/// A scripted fake `git` stands in for the real one, as in Vision for macOS's GitSyncTests.</summary>
public sealed class GitSyncTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-gitsync");

    public void Dispose() => _root.Dispose();

    /// <summary>A fake git: a function from the joined args to (code, output), plus the list of everything asked.</summary>
    private sealed class Fake
    {
        public required Func<string, (int Code, string Output)> Answer { get; init; }
        public List<string> Calls { get; } = [];

        public GitSync Make() => new(async (cwd, args, timeout, cancellationToken) =>
        {
            var joined = string.Join(" ", args);
            lock (Calls) Calls.Add(joined);
            await Task.Yield();
            return Answer(joined);
        });
    }

    private static string Status(string head, params string[] changes) =>
        "## " + head + "\n" + string.Join("\n", changes) + (changes.Length > 0 ? "\n" : "");

    [Fact]
    public async Task NotARepositorySaysNothing()
    {
        var fake = new Fake { Answer = args => args.Contains("is-inside-work-tree") ? (1, "") : (0, "") };
        var report = await fake.Make().CheckAsync(_root.Path);
        Assert.IsType<GitSyncReport.Outcome.NotARepository>(report.Result);
        Assert.Null(report.Notice);
    }

    [Fact]
    public async Task NoRemoteSaysNothing()
    {
        var fake = new Fake
        {
            Answer = args => args.Contains("is-inside-work-tree") ? (0, "true")
                : args == "remote" ? (0, "upstream\n") : (0, ""),
        };
        var report = await fake.Make().CheckAsync(_root.Path);
        Assert.IsType<GitSyncReport.Outcome.NoRemote>(report.Result);
        Assert.Null(report.Notice);
    }

    [Fact]
    public async Task AnUpToDateBranchSaysNothing()
    {
        var fake = new Fake
        {
            Answer = args => args.Contains("is-inside-work-tree") ? (0, "true")
                : args == "remote" ? (0, "origin\n")
                : args.StartsWith("status") ? (0, Status("main...origin/main"))
                : args.StartsWith("rev-parse --abbrev-ref") ? (0, "origin/main")
                : (0, ""),
        };
        var report = await fake.Make().CheckAsync(_root.Path);
        Assert.IsType<GitSyncReport.Outcome.UpToDate>(report.Result);
        Assert.Null(report.Notice);
    }

    [Fact]
    public async Task BehindAFastForwardPulls()
    {
        var fake = new Fake
        {
            Answer = args => args.Contains("is-inside-work-tree") ? (0, "true")
                : args == "remote" ? (0, "origin\n")
                : args.StartsWith("status") ? (0, Status("main...origin/main [behind 3]"))
                : args.StartsWith("rev-parse --abbrev-ref") ? (0, "origin/main")
                : (0, ""),
        };
        var report = await fake.Make().CheckAsync(_root.Path);

        Assert.Equal(new GitSyncReport.Outcome.Pulled(3), report.Result);
        Assert.Equal("🔄 Git sync: pulled 3 new commits from origin into “main”.", report.Notice);
        Assert.Contains("merge --ff-only --quiet", fake.Calls);
    }

    [Fact]
    public async Task BehindWithUncommittedChangesIsReportedNotPulled()
    {
        var fake = new Fake
        {
            Answer = args => args.Contains("is-inside-work-tree") ? (0, "true")
                : args == "remote" ? (0, "origin\n")
                : args.StartsWith("status") ? (0, Status("main...origin/main [behind 2]", " M src/App.cs"))
                : args.StartsWith("rev-parse --abbrev-ref") ? (0, "origin/main")
                : (0, ""),
        };
        var report = await fake.Make().CheckAsync(_root.Path);

        var attention = Assert.IsType<GitSyncReport.Outcome.NeedsAttention>(report.Result);
        Assert.Contains("2 new commits", attention.Why);
        Assert.Contains("uncommitted changes", attention.Why);
        Assert.DoesNotContain("merge", fake.Calls);
        Assert.StartsWith("🔄 Git sync (main):", report.Notice);
    }

    [Fact]
    public async Task AheadPushes()
    {
        var fake = new Fake
        {
            Answer = args => args.Contains("is-inside-work-tree") ? (0, "true")
                : args == "remote" ? (0, "origin\n")
                : args.StartsWith("status") ? (0, Status("main...origin/main [ahead 1]"))
                : args.StartsWith("rev-parse --abbrev-ref") ? (0, "origin/main")
                : (0, ""),
        };
        var report = await fake.Make().CheckAsync(_root.Path);

        Assert.Equal(new GitSyncReport.Outcome.Pushed(1), report.Result);
        Assert.Equal("🔄 Git sync: pushed 1 local commit on “main” to origin.", report.Notice);
        Assert.Contains("push --quiet", fake.Calls);
    }

    [Fact]
    public async Task AFirstPushCreatesTheUpstream()
    {
        var statusCalls = 0;
        var fake = new Fake
        {
            Answer = args => args.Contains("is-inside-work-tree") ? (0, "true")
                : args == "remote" ? (0, "origin\n")
                : args.StartsWith("status") ? (0, Status("feature...origin/feature"))
                : args.StartsWith("rev-parse --abbrev-ref") ? (1, "")            // no upstream yet
                : args.StartsWith("rev-list --left-right") ? (0, "0\t2\n")        // 2 local-only commits
                : (0, ""),
        };
        var report = await fake.Make().CheckAsync(_root.Path);

        Assert.Equal(new GitSyncReport.Outcome.Pushed(2), report.Result);
        Assert.Contains("push -u origin feature --quiet", fake.Calls);
    }

    [Fact]
    public async Task ADivergedCleanBranchIsRebasedAndPushed()
    {
        var fake = new Fake
        {
            Answer = args => args.Contains("is-inside-work-tree") ? (0, "true")
                : args == "remote" ? (0, "origin\n")
                : args.StartsWith("status") ? (0, Status("main...origin/main [ahead 1, behind 1]"))
                : args.StartsWith("rev-parse --abbrev-ref") ? (0, "origin/main")
                : (0, ""),
        };
        var report = await fake.Make().CheckAsync(_root.Path);

        Assert.IsType<GitSyncReport.Outcome.DivergedRebased>(report.Result);
        Assert.Contains("pull --rebase --quiet", fake.Calls);
        Assert.Contains("push --quiet", fake.Calls);
    }

    [Fact]
    public async Task AConflictingRebaseIsAbortedAndReported()
    {
        var fake = new Fake
        {
            Answer = args => args.Contains("is-inside-work-tree") ? (0, "true")
                : args == "remote" ? (0, "origin\n")
                : args.StartsWith("status") ? (0, Status("main...origin/main [ahead 1, behind 1]"))
                : args.StartsWith("rev-parse --abbrev-ref") ? (0, "origin/main")
                : args.StartsWith("pull --rebase") ? (1, "CONFLICT (content): Merge conflict in src/App.cs\n")
                : (0, ""),
        };
        var report = await fake.Make().CheckAsync(_root.Path);

        var attention = Assert.IsType<GitSyncReport.Outcome.NeedsAttention>(report.Result);
        Assert.Contains("conflict", attention.Why);
        Assert.Contains("rebase --abort", fake.Calls);
    }

    [Fact]
    public async Task AFailedFetchIsReportedWithTheFirstLine()
    {
        var fake = new Fake
        {
            Answer = args => args.Contains("is-inside-work-tree") ? (0, "true")
                : args == "remote" ? (0, "origin\n")
                : args.StartsWith("status") ? (0, Status("main...origin/main"))
                : args.StartsWith("fetch") ? (128, "fatal: unable to access 'https://example.invalid/': Could not resolve host\nmore\n")
                : (0, ""),
        };
        var report = await fake.Make().CheckAsync(_root.Path);

        var failed = Assert.IsType<GitSyncReport.Outcome.Failed>(report.Result);
        Assert.Contains("Could not resolve host", failed.Why);
        Assert.Contains("couldn't run", report.Notice);
    }

    [Fact]
    public async Task NothingIsEverForcedOrReset()
    {
        var fake = new Fake
        {
            Answer = args => args.Contains("is-inside-work-tree") ? (0, "true")
                : args == "remote" ? (0, "origin\n")
                : args.StartsWith("status") ? (0, Status("main...origin/main [ahead 2, behind 1]"))
                : args.StartsWith("rev-parse --abbrev-ref") ? (0, "origin/main")
                : (0, ""),
        };
        await fake.Make().CheckAsync(_root.Path);

        foreach (var call in fake.Calls)
        {
            Assert.DoesNotContain("--force", call);
            Assert.DoesNotContain("push -f", call);
            Assert.DoesNotContain("reset --hard", call);
            Assert.DoesNotContain("clean -", call);
        }
    }

    [Theory]
    [InlineData("run the tests", false)]
    [InlineData("don't sync this, just build", true)]
    [InlineData("do this without pulling first", true)]
    [InlineData("Do Not Touch Git while you refactor", true)]
    [InlineData("stay offline for now", true)]
    [InlineData("commit and push it", false)]
    public void APromptThatDeclinesSyncIsHonored(string prompt, bool declines) =>
        Assert.Equal(declines, GitSync.PromptDeclinesSync(prompt));

    [Theory]
    [InlineData("## main...origin/main", "main", 0, 0, false)]
    [InlineData("## main...origin/main [ahead 2]", "main", 2, 0, false)]
    [InlineData("## main...origin/main [behind 5]", "main", 0, 5, false)]
    [InlineData("## main...origin/main [ahead 1, behind 2]", "main", 1, 2, false)]
    [InlineData("## feature/x...origin/feature/x [ahead 3]\n M a.cs\n?? b.cs", "feature/x", 3, 0, true)]
    public void StatusParsingReadsTheBranchAndCounts(string status, string branch, int ahead, int behind, bool dirty)
    {
        var parsed = GitSync.Parse(status);
        Assert.NotNull(parsed);
        Assert.Equal((branch, ahead, behind, dirty), parsed!.Value);
    }

    [Fact]
    public void ADetachedHeadIsNotABranch()
    {
        Assert.Null(GitSync.Parse("## HEAD (no branch)"));
    }
}
