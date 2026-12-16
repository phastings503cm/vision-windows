using System.Diagnostics;
using Vision.Core;
using Xunit;

namespace Vision.Core.Tests.Git;

/// <summary>"Use worktree": the branch a first message names, when a chat gets one, and when the app merges it back by itself.
/// The same cases as Vision for macOS's AutoWorktreeTests.</summary>
public sealed class AutoWorktreeTests
{
    // MARK: Names

    [Theory]
    [InlineData("Fix the login bug", "fix-login-bug")]
    [InlineData("Please can you fix the login bug on Safari?", "fix-login-bug-on-safari")]
    [InlineData("Let's add dark mode", "add-dark-mode")]
    [InlineData("I want to RENAME UserService → AccountService", "rename-userservice")]
    public void ThePromptNamesTheBranch(string prompt, string slug) => Assert.Equal(slug, AutoWorktree.Slug(prompt));

    [Fact]
    public void OnlyTheFirstLineAndAFewWordsCount()
    {
        Assert.Equal("refactor-parser", AutoWorktree.Slug("\n\n  Refactor parser\nThen run every test and tell me"));
        Assert.Equal("refactor-parser", AutoWorktree.Slug("\r\n  Refactor parser\r\nThen run every test"));
        Assert.Equal("one-two-three-four-five", AutoWorktree.Slug("one two three four five six seven"));
        var longOne = AutoWorktree.Slug("internationalization localization accessibility");
        Assert.True(longOne.Length <= AutoWorktree.MaxLength);
        Assert.Equal("internationalization", longOne);
        Assert.Equal(32, AutoWorktree.Slug(new string('x', 80)).Length);
    }

    [Theory]
    [InlineData("", "chat")]
    [InlineData("😀 ¿¡!!", "chat")]
    [InlineData("please", "chat")]
    [InlineData("../../etc/passwd; rm -rf ~", "etc-passwd-rm-rf")]
    [InlineData("/deploy staging", "deploy-staging")]
    [InlineData("fix what you broke", "fix-what-you-broke")]
    public void ANameIsAlwaysSafeAndNeverEmpty(string prompt, string slug) => Assert.Equal(slug, AutoWorktree.Slug(prompt));

    [Theory]
    [InlineData("Fix café menü", "fix-cafe-menu")]
    [InlineData("Réparer le menu", "reparer-le-menu")]
    [InlineData("Straße für Ærø", "strasse-fur-aero")]
    [InlineData("ｆｉｘ ｉｔ", "fix-it")]
    public void AccentsFoldRatherThanBreakTheWords(string prompt, string slug) => Assert.Equal(slug, AutoWorktree.Slug(prompt));

    [Fact]
    public void LinkedPathsAndTheGoalCommandDontNameTheBranch()
    {
        var sent = PromptPaths.Compose("Tidy the importer", [@"C:\Users\pat\code\app\importer.cs"]);
        Assert.Equal("tidy-importer", AutoWorktree.Slug(AutoWorktree.NamingText(sent)));
        // A message that is only linked files names the branch "chat", never the path (or the username in it).
        var filesOnly = PromptPaths.Compose("", [@"C:\Users\pat\secret-project\notes.md"]);
        Assert.Equal("chat", AutoWorktree.Slug(AutoWorktree.NamingText(filesOnly)));
        Assert.Equal("ship-search-page", AutoWorktree.Slug(AutoWorktree.NamingText("/goal ship the search page")));
    }

    [Fact]
    public void TakenNamesGetASuffix()
    {
        Assert.Equal("fix", AutoWorktree.UniqueName("fix", _ => false));
        Assert.Equal("fix-2", AutoWorktree.UniqueName("fix", n => n == "fix"));
        Assert.Equal("fix-4", AutoWorktree.UniqueName("fix", n => n is "fix" or "fix-2" or "fix-3"));
    }

    // MARK: When

    private static readonly AutoWorktree.ChatFacts FirstMessage = new(IsCodeChat: true, HasProject: true);

    [Fact]
    public void TheFirstMessageOfACodeChatGetsAWorktree()
    {
        Assert.True(AutoWorktree.ShouldCreate(true, FirstMessage));
        Assert.False(AutoWorktree.ShouldCreate(false, FirstMessage)); // the checkbox is off
    }

    [Fact]
    public void OnlyAnUnstartedCodeChatInAProject()
    {
        Assert.False(AutoWorktree.ShouldCreate(true, FirstMessage with { HasMessages = true })); // began in the checkout: stays there
        Assert.False(AutoWorktree.ShouldCreate(true, FirstMessage with { InWorktree = true })); // already has one
        Assert.False(AutoWorktree.ShouldCreate(true, FirstMessage with { IsCodeChat = false })); // a Chat mode conversation
        Assert.False(AutoWorktree.ShouldCreate(true, FirstMessage with { IsAgent = true })); // an Agent thread
        Assert.False(AutoWorktree.ShouldCreate(true, FirstMessage with { HasProject = false })); // no project
        Assert.False(AutoWorktree.ShouldCreate(true, FirstMessage with { OptedOut = true })); // chose the main checkout
    }

    [Theory]
    [InlineData("fix the login bug", true)]
    [InlineData("/deploy staging", true)] // a skill by name: it works in the project
    [InlineData("/goal ship it", true)]
    [InlineData("/goal", false)] // nothing to pick back up in a new chat
    [InlineData("/think high", false)]
    [InlineData("/help", false)]
    public void PromptsMakeTheWorktreeAndSettingsDont(string text, bool makes) =>
        Assert.Equal(makes, AutoWorktree.MessageMakesWorktree(text, hasAttachments: false));

    // MARK: Auto-merge after a turn

    [Fact]
    public void OnlyAFinishedTurnInAWorktreeWithAutoMergeOnMerges()
    {
        Assert.True(WorktreeAutoMerge.AfterTurn(true, true, PromptOutcome.Completed, PermissionPreset.WorkspaceWrite));
        Assert.True(WorktreeAutoMerge.AfterTurn(true, true, PromptOutcome.Completed, PermissionPreset.FullAccess));
        Assert.False(WorktreeAutoMerge.AfterTurn(false, true, PromptOutcome.Completed, PermissionPreset.WorkspaceWrite)); // switch off
        Assert.False(WorktreeAutoMerge.AfterTurn(true, false, PromptOutcome.Completed, PermissionPreset.WorkspaceWrite)); // the prompt's job
        Assert.False(WorktreeAutoMerge.AfterTurn(true, true, PromptOutcome.Completed, PermissionPreset.Plan)); // changes nothing
        foreach (var unfinished in new[] { PromptOutcome.Failed, PromptOutcome.Stopped, PromptOutcome.Issues, PromptOutcome.NeedsYou })
            Assert.False(WorktreeAutoMerge.AfterTurn(true, true, unfinished, PermissionPreset.WorkspaceWrite));
        // Completed, but the run didn't get to the end of the work (the step limit, a stall).
        Assert.False(WorktreeAutoMerge.AfterTurn(true, true, PromptOutcome.Completed, PermissionPreset.WorkspaceWrite, finished: false));
    }

    private static RunResult Result(string reply = "Done.", bool hitLimit = false, bool stalled = false) =>
        new([], null, 0, reply, HitIterationLimit: hitLimit, Stalled: stalled);

    [Fact]
    public void ATurnCutOffOrStalledIsntFinishedWhateverItSaid()
    {
        Assert.True(WorktreeAutoMerge.Finished(Result(), validated: true));
        Assert.True(WorktreeAutoMerge.Finished(Result(), validated: false));
        // Vision for macOS: finished = !hitIterationLimit.
        Assert.False(WorktreeAutoMerge.Finished(Result("All done.", hitLimit: true), validated: true));
        Assert.False(WorktreeAutoMerge.Finished(Result("All done.", stalled: true), validated: true));
        Assert.False(WorktreeAutoMerge.Finished(Result(hitLimit: true), validated: false));
    }

    [Fact]
    public void ATurnNothingValidatedIsHeldToItsClosingWords()
    {
        const string failing = "The agents finished.\nBuild FAILED: 2 errors in Totals.cs";
        // A validated turn's verdict is its outcome (Issues), not this.
        Assert.True(WorktreeAutoMerge.Finished(Result(failing), validated: true));
        // The harness's own turn after background agents isn't validated: a failure it reports keeps it from merging.
        Assert.False(WorktreeAutoMerge.Finished(Result(failing), validated: false));
        // Quoted in a code block while explaining, it isn't a failure.
        Assert.True(WorktreeAutoMerge.Finished(Result("Fixed it; it used to say:\n```\nError: totals\n```\nNow it builds."), validated: false));
    }

    [Fact]
    public void AWorktreeChatHearsThatVisionMergesNotThatItShould()
    {
        Assert.Equal(AutoMerge.WorktreePromptSection, AutoMerge.SectionFor(true, PermissionPreset.WorkspaceWrite, inWorktree: true));
        Assert.Equal(AutoMerge.PromptSection, AutoMerge.SectionFor(true, PermissionPreset.WorkspaceWrite, inWorktree: false));
        Assert.Null(AutoMerge.SectionFor(true, PermissionPreset.Plan, inWorktree: true));
        Assert.Null(AutoMerge.SectionFor(false, PermissionPreset.WorkspaceWrite, inWorktree: true));
        Assert.Contains("Don't merge into that branch", AutoMerge.WorktreePromptSection, StringComparison.Ordinal);
    }

    [Fact]
    public void TheConflictNoticesAdviceIsWhatThePromptAllows()
    {
        var reference = new WorktreeRef("/r", "/r-worktrees/x", "vision/x", "main");
        var notice = new WorktreeAutoMergeResult.Conflict(["a.txt"]).Notice(reference)!;
        // The notice tells the user to have the agent merge the base into this branch; the prompt must not forbid that.
        Assert.Contains("Ask the agent to merge “main” into this branch", notice, StringComparison.Ordinal);
        Assert.Contains("Merging that branch into this one is fine", AutoMerge.WorktreePromptSection, StringComparison.Ordinal);
        Assert.DoesNotContain("Don't merge, rebase", AutoMerge.WorktreePromptSection, StringComparison.Ordinal);
    }

    [Fact]
    public void WhatEachResultSays()
    {
        var reference = new WorktreeRef("/r", "/r-worktrees/x", "vision/x", "main");
        Assert.Null(new WorktreeAutoMergeResult.NothingToMerge().Notice(reference));
        Assert.Equal("🔀 Auto-merge: fast-forwarded “main” to “vision/x” (1 commit). Nothing was pushed.",
            new WorktreeAutoMergeResult.FastForwarded(1).Notice(reference));
        Assert.Equal("🔀 Auto-merge: merged “vision/x” into “main” with a merge commit (3 commits). Nothing was pushed.",
            new WorktreeAutoMergeResult.MergeCommit(3).Notice(reference));
        var conflict = new WorktreeAutoMergeResult.Conflict(["a.cs", "b.cs"]);
        Assert.Contains("conflicts (a.cs, b.cs). The merge was aborted, so “main” is unchanged.", conflict.Notice(reference));
        Assert.True(conflict.IsProblem);
        Assert.False(conflict.Merged);
        Assert.True(new WorktreeAutoMergeResult.FastForwarded(1).Merged);
    }
}

/// <summary>The worktree a first message makes and the automatic merge, against a scripted git.</summary>
public sealed class AutoWorktreeScriptedGitTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-autoworktree");

    public void Dispose() => _root.Dispose();

    private sealed class Fake(Func<string, (int Code, string Output)> answer)
    {
        public List<string> Calls { get; } = [];

        public GitWorktrees Make() => new(async (cwd, args, timeout) =>
        {
            var joined = string.Join(" ", args);
            lock (Calls) Calls.Add(joined);
            await Task.Yield();
            return answer(joined);
        });
    }

    private string Repo()
    {
        var repo = Path.Combine(_root.Path, "app");
        Directory.CreateDirectory(repo);
        return repo;
    }

    private (int, string) Basics(string repo, string args) =>
        args.Contains("--git-common-dir") ? (0, Path.Combine(repo, ".git") + "\n")
        : args.StartsWith("rev-parse --verify --quiet HEAD", StringComparison.Ordinal) ? (0, "abc123\n")
        : args.StartsWith("symbolic-ref", StringComparison.Ordinal) ? (0, "main\n")
        : (0, "");

    [Fact]
    public async Task TheBranchIsNamedAfterThePromptUnderItsOwnPrefix()
    {
        var repo = Repo();
        var fake = new Fake(args => Basics(repo, args));
        var reference = await fake.Make().CreateForPrompt(repo, "Fix the login bug");

        Assert.Equal("vision/fix-login-bug", reference.Branch);
        Assert.Equal("main", reference.BaseBranch);
        Assert.Equal(Path.Combine(_root.Path, "app-worktrees", "fix-login-bug"), reference.WorktreePath);
        Assert.Contains(fake.Calls, c => c.StartsWith("worktree add -b vision/fix-login-bug", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ANameTakenByABranchOrAFolderIsSkipped()
    {
        var repo = Repo();
        Directory.CreateDirectory(Path.Combine(_root.Path, "app-worktrees", "add-search-2"));
        var fake = new Fake(args => args.StartsWith("for-each-ref", StringComparison.Ordinal)
            ? (0, "refs/heads/vision/add-search\nrefs/heads/vision/other\n")
            : Basics(repo, args));
        var reference = await fake.Make().CreateForPrompt(repo, "add search");
        Assert.Equal("vision/add-search-3", reference.Branch);
    }

    [Fact]
    public async Task ANameAnotherChatTookMeanwhileMovesOnToTheNext()
    {
        var repo = Repo();
        var fake = new Fake(args =>
            args.StartsWith("worktree add -b vision/fix-login-bug ", StringComparison.Ordinal)
                ? (255, "fatal: a branch named 'vision/fix-login-bug' already exists")
                : Basics(repo, args));
        var reference = await fake.Make().CreateForPrompt(repo, "Fix the login bug");
        Assert.Equal("vision/fix-login-bug-2", reference.Branch);
    }

    [Fact]
    public async Task AnyOtherGitRefusalIsReportedNotRetried()
    {
        var repo = Repo();
        var fake = new Fake(args => args.StartsWith("worktree add", StringComparison.Ordinal)
            ? (128, "fatal: invalid reference: main")
            : Basics(repo, args));
        var error = await Assert.ThrowsAsync<WorktreeException>(() => fake.Make().CreateForPrompt(repo, "x"));
        Assert.Contains("invalid reference", error.Message);
        Assert.Single(fake.Calls, c => c.StartsWith("worktree add", StringComparison.Ordinal));
    }

    private WorktreeRef Ready()
    {
        var path = Path.Combine(_root.Path, "wt");
        Directory.CreateDirectory(path);
        return new WorktreeRef(Path.Combine(_root.Path, "app"), path, "vision/fix", "main");
    }

    [Fact]
    public async Task WhatTheTurnLeftUncommittedIsCommittedThenFastForwarded()
    {
        var reference = Ready();
        var committed = false;
        var fake = new Fake(args =>
        {
            if (args.StartsWith("commit", StringComparison.Ordinal)) committed = true;
            return args.StartsWith("rev-list", StringComparison.Ordinal) ? (0, committed ? "0\t1\n" : "0\t0\n")
                : args.StartsWith("status --porcelain --untracked-files", StringComparison.Ordinal) ? (0, "")
                : args.StartsWith("status", StringComparison.Ordinal) ? (0, committed ? "" : " M a.cs\n")
                : args.StartsWith("symbolic-ref", StringComparison.Ordinal) ? (0, "main\n")
                : args.StartsWith("rev-parse main", StringComparison.Ordinal) || args.StartsWith("rev-parse vision/fix", StringComparison.Ordinal) ? (0, "tip\n")
                : (0, "");
        });
        var result = await fake.Make().AutoMerge(reference, "Fix the totals");

        Assert.Equal(new WorktreeAutoMergeResult.FastForwarded(1), result);
        Assert.Contains("add -A", fake.Calls);
        Assert.Contains(fake.Calls, c => c.StartsWith("commit -m Vision: Fix the totals", StringComparison.Ordinal));
        Assert.Contains(fake.Calls, c => c.StartsWith("merge --ff --no-edit", StringComparison.Ordinal));
        Assert.DoesNotContain(fake.Calls, c => c.Contains("--force") || c.StartsWith("push", StringComparison.Ordinal));
        // The worktree stays: the chat carries on in it.
        Assert.DoesNotContain(fake.Calls, c => c.StartsWith("worktree remove", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ABaseThatMovedOnGetsAMergeCommit()
    {
        var reference = Ready();
        var fake = new Fake(args =>
            args.StartsWith("rev-list", StringComparison.Ordinal) ? (0, "2\t1\n")
            : args.StartsWith("status", StringComparison.Ordinal) ? (0, "")
            : args.StartsWith("symbolic-ref", StringComparison.Ordinal) ? (0, "main\n")
            : args.StartsWith("rev-parse main", StringComparison.Ordinal) ? (0, "merge-commit\n")
            : args.StartsWith("rev-parse vision/fix", StringComparison.Ordinal) ? (0, "branch-tip\n")
            : (0, ""));
        Assert.Equal(new WorktreeAutoMergeResult.MergeCommit(1), await fake.Make().AutoMerge(reference, "x"));
        Assert.DoesNotContain(fake.Calls, c => c.StartsWith("commit", StringComparison.Ordinal)); // nothing was left uncommitted
    }

    [Fact]
    public async Task NothingNewMeansNothingHappens()
    {
        var reference = Ready();
        var fake = new Fake(args => args.StartsWith("rev-list", StringComparison.Ordinal) ? (0, "0\t0\n") : (0, ""));
        Assert.IsType<WorktreeAutoMergeResult.NothingToMerge>(await fake.Make().AutoMerge(reference, "x"));
        Assert.DoesNotContain(fake.Calls, c => c.StartsWith("merge", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AConflictIsAbortedAndSaid()
    {
        var reference = Ready();
        var fake = new Fake(args =>
            args.StartsWith("rev-list", StringComparison.Ordinal) ? (0, "1\t1\n")
            : args.StartsWith("status", StringComparison.Ordinal) ? (0, "")
            : args.StartsWith("symbolic-ref", StringComparison.Ordinal) ? (0, "main\n")
            : args.StartsWith("merge --ff", StringComparison.Ordinal) ? (1, "CONFLICT (content)\n")
            : args.StartsWith("diff --name-only", StringComparison.Ordinal) ? (0, "src/Totals.cs\n")
            : args.StartsWith("rev-parse --verify --quiet MERGE_HEAD", StringComparison.Ordinal) ? (0, "abc")
            : (0, ""));
        var result = await fake.Make().AutoMerge(reference, "x");
        Assert.Equal(["src/Totals.cs"], Assert.IsType<WorktreeAutoMergeResult.Conflict>(result).Files);
        Assert.Contains("merge --abort", fake.Calls);
    }

    [Fact]
    public async Task AMainCheckoutOnAnotherBranchIsRefusedNotGuessed()
    {
        var reference = Ready();
        var fake = new Fake(args =>
            args.StartsWith("rev-list", StringComparison.Ordinal) ? (0, "0\t1\n")
            : args.StartsWith("status", StringComparison.Ordinal) ? (0, "")
            : args.StartsWith("symbolic-ref", StringComparison.Ordinal) ? (0, "develop\n")
            : (0, ""));
        var result = Assert.IsType<WorktreeAutoMergeResult.Refused>(await fake.Make().AutoMerge(reference, "x"));
        Assert.Contains("not “main”", result.Why);
        Assert.DoesNotContain(fake.Calls, c => c.StartsWith("merge", StringComparison.Ordinal));
    }
}

/// <summary>The same, against real git (skipped where there is none).</summary>
public sealed class AutoWorktreeRealGitTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-autoworktree-git");
    private readonly string _repo;
    private readonly bool _hasGit;
    private readonly GitWorktrees _git = new();

    public AutoWorktreeRealGitTests()
    {
        // The temp folder may be reached through a link (macOS's /var → /private/var): git answers with the real path.
        var real = new DirectoryInfo(_root.Path).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? _root.Path;
        if (OperatingSystem.IsMacOS() && real.StartsWith("/var/", StringComparison.Ordinal)) real = "/private" + real;
        _repo = Path.Combine(real, "app");
        Directory.CreateDirectory(_repo);
        _hasGit = Git("init -q -b main") == 0;
        if (!_hasGit) return;
        Git("config user.email t@example.com");
        Git("config user.name T");
        Git("config commit.gpgsign false");
        Git("config core.autocrlf false");
        File.WriteAllText(Path.Combine(_repo, "README.md"), "hello\n");
        Git("add -A");
        Git("commit -qm first");
    }

    public void Dispose() => _root.Dispose();

    private int Git(string args, string? cwd = null)
    {
        try
        {
            var info = new ProcessStartInfo("git") { WorkingDirectory = cwd ?? _repo, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var arg in args.Split(' ')) info.ArgumentList.Add(arg);
            using var process = Process.Start(info)!;
            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return -1;
        }
    }

    [Fact]
    public async Task ParallelChatsWithTheSamePromptEachGetTheirOwn()
    {
        if (!_hasGit) return;
        var first = await _git.CreateForPrompt(_repo, "Fix the login bug");
        var second = await _git.CreateForPrompt(_repo, "fix login bug");
        Assert.Equal("vision/fix-login-bug", first.Branch);
        Assert.Equal("vision/fix-login-bug-2", second.Branch);
        Assert.True(File.Exists(Path.Combine(first.WorktreePath, "README.md")));
        Assert.NotEqual(first.WorktreePath, second.WorktreePath);
    }

    [Fact]
    public async Task TwoMadeAtTheSameMomentDontCollide()
    {
        if (!_hasGit) return;
        var made = await Task.WhenAll(
            Task.Run(() => _git.CreateForPrompt(_repo, "Fix the login bug")),
            Task.Run(() => _git.CreateForPrompt(_repo, "Fix the login bug")));
        Assert.Equal(new[] { "vision/fix-login-bug", "vision/fix-login-bug-2" }, made.Select(m => m.Branch).Order());
    }

    [Fact]
    public async Task TheManualFlowKeepsItsOwnPrefix()
    {
        if (!_hasGit) return;
        var reference = await _git.Create(_repo, "Fix the login bug");
        Assert.Equal("dsh/fix-the-login-bug", reference.Branch);
    }

    [Fact]
    public async Task AFinishedTurnFastForwardsTheBaseAndKeepsTheWorktree()
    {
        if (!_hasGit) return;
        var reference = await _git.CreateForPrompt(_repo, "add totals");
        File.WriteAllText(Path.Combine(reference.WorktreePath, "totals.txt"), "42\n");

        var result = await _git.AutoMerge(reference, "Add totals");

        Assert.Equal(new WorktreeAutoMergeResult.FastForwarded(1), result);
        Assert.Equal(0, Git("cat-file -e main:totals.txt"));
        Assert.True(Directory.Exists(reference.WorktreePath));
        // Again with nothing new: nothing happens.
        Assert.IsType<WorktreeAutoMergeResult.NothingToMerge>(await _git.AutoMerge(reference, "Add totals"));
    }

    [Fact]
    public async Task AConflictingMergeIsAbortedAndTheBaseIsUnchanged()
    {
        if (!_hasGit) return;
        var reference = await _git.CreateForPrompt(_repo, "reword readme");
        File.WriteAllText(Path.Combine(reference.WorktreePath, "README.md"), "from the chat\n");
        File.WriteAllText(Path.Combine(_repo, "README.md"), "from the checkout\n");
        Git("commit -qam checkout");

        var result = await _git.AutoMerge(reference, "Reword");

        Assert.Equal(["README.md"], Assert.IsType<WorktreeAutoMergeResult.Conflict>(result).Files);
        Assert.Equal("from the checkout\n", File.ReadAllText(Path.Combine(_repo, "README.md")));
        Assert.NotEqual(0, Git("rev-parse --verify --quiet MERGE_HEAD")); // nothing left half-merged
    }

    [Fact]
    public async Task ADetachedHeadIsReported()
    {
        if (!_hasGit) return;
        Git("checkout -q --detach");
        var error = await Assert.ThrowsAsync<WorktreeException>(() => _git.CreateForPrompt(_repo, "anything"));
        Assert.Contains("detached HEAD", error.Message);
    }
}
