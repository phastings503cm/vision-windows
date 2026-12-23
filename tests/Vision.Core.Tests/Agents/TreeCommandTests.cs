using System.Text.Json.Nodes;

namespace Vision.Core.Tests;

/// <summary>Reading from a command's text whether git would change the whole folder, and what that could throw away (Vision for
/// macOS 0.26: TreeCommandTests.swift), in bash and in PowerShell.</summary>
public sealed class TreeCommandTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-tree");

    public TreeCommandTests()
    {
        Directory.CreateDirectory(_root[".git"]);
        _root.Write("Sources/A.cs", "a");
        _root.Write("README.md", "a");
    }

    public void Dispose() => _root.Dispose();

    private IReadOnlyList<TreeCommand> Read(string command, ShellKind shell = ShellKind.Bash) => TreeCommand.Read(command, _root.Path, shell);

    /// <summary>"git stash!" for one that can throw work away.</summary>
    private List<string> Names(string command, ShellKind shell = ShellKind.Bash) =>
        Read(command, shell).Where(t => t.Paths.Count == 0).Select(t => t.Name + (t.IsDestructive ? "!" : "")).ToList();

    [Theory]
    [InlineData("git checkout main", "git checkout main")]
    [InlineData("git checkout -b feature", "git checkout")]
    [InlineData("git checkout -", "git checkout -")]
    [InlineData("git switch main", "git switch")]
    [InlineData("git switch -c feature", "git switch")]
    [InlineData("git reset", "git reset")]
    [InlineData("git reset --soft HEAD~1", "git reset")]
    [InlineData("git stash pop", "git stash pop")]
    [InlineData("git rebase main", "git rebase")]
    [InlineData("git merge feature", "git merge")]
    [InlineData("git pull --rebase origin main", "git pull")]
    [InlineData("git cherry-pick abc123", "git cherry-pick")]
    [InlineData("git revert HEAD", "git revert")]
    [InlineData("git am fix.patch", "git am")]
    [InlineData("git commit -a -m 'all of it'", "git commit -a")]
    [InlineData("git commit -am wip", "git commit -a")]
    [InlineData("git commit --all --message wip", "git commit -a")]
    [InlineData("git add -A", "git add -A")]
    [InlineData("git add --all", "git add -A")]
    [InlineData("git add .", "git add .")]
    [InlineData("git add -u", "git add -u")]
    [InlineData("gh pr checkout 12", "gh pr checkout")]
    // These can throw away what isn't committed.
    [InlineData("git reset --hard", "git reset --hard!")]
    [InlineData("git reset --hard origin/main", "git reset --hard!")]
    [InlineData("git stash", "git stash!")]
    [InlineData("git stash -u", "git stash!")]
    [InlineData("git stash push -m 'before the change'", "git stash!")]
    [InlineData("git clean -fdx", "git clean!")]
    [InlineData("git checkout -f main", "git checkout --force!")]
    [InlineData("git checkout .", "git checkout .!")]
    [InlineData("git checkout -- .", "git checkout .!")]
    [InlineData("git checkout HEAD -- .", "git checkout .!")]
    [InlineData("git restore .", "git restore .!")]
    [InlineData("git restore --source HEAD~1 .", "git restore .!")]
    [InlineData("git switch --discard-changes main", "git switch!")]
    public void CommandsThatChangeTheWholeFolder(string command, string name)
    {
        Assert.Equal([name], Names(command));
        // PowerShell reads the same words.
        Assert.Equal([name], Names(command, ShellKind.PowerShell));
    }

    [Fact]
    public void TheWaysACommandIsWritten()
    {
        Assert.Equal(["git stash!"], Names("cd Sources && git stash && npm test"));
        Assert.Equal(["git rebase"], Names("GIT_EDITOR=true git rebase main"));
        Assert.Equal(["git pull"], Names("sudo env A=1 git pull"));
        Assert.Equal(["git pull"], Names("/usr/bin/git pull"));
        Assert.Equal(["git merge"], Names("git -c user.name=x --no-pager merge a"));
        Assert.Equal(["git add -A"], Names("git add -A; git commit -m 'a && b' | cat; git push"));
        Assert.Equal(["git stash!"], Names("(cd Sources && git stash) && git status"));
        Assert.Equal(["git reset --hard!"], Names("bash -lc 'git reset --hard'"));
        Assert.Equal(["git pull"], Names("if true; then git pull; fi"));
        Assert.Equal(["git stash!"], Names("git stash > /dev/null 2>&1"));
        Assert.Equal([_root.Path], Read("git stash").Select(t => t.Folder));
        Assert.Equal([FileEdits.Resolve("../other", _root.Path)], Read("git -C ../other pull").Select(t => t.Folder));
        Assert.Equal(["/tmp/elsewhere"], Read("cd /tmp/elsewhere && git pull").Select(t => t.Folder));
    }

    [Fact]
    public void ThePowerShellWaysACommandIsWritten()
    {
        Assert.Equal(["git stash!"], Names("Set-Location Sources; git stash; npm test", ShellKind.PowerShell));
        Assert.Equal(["git stash!"], Names("cd Sources; git stash", ShellKind.PowerShell));
        Assert.Equal(["git pull"], Names("& git pull", ShellKind.PowerShell));
        Assert.Equal(["git pull"], Names("git.exe pull", ShellKind.PowerShell));
        Assert.Equal(["git reset --hard!"], Names("git reset --hard 2>&1 | Out-Null", ShellKind.PowerShell));
        Assert.Equal(["git rebase"], Names("$env:GIT_EDITOR = 'true'; git rebase main", ShellKind.PowerShell));
        Assert.Equal(["git reset --hard!"], Names("pwsh -Command \"git reset --hard\"", ShellKind.PowerShell));
        Assert.Equal(["git stash!"], Names("cmd /c git stash", ShellKind.PowerShell));
        Assert.Equal([FileEdits.Resolve("Sources", _root.Path)], Read("Push-Location Sources; git pull", ShellKind.PowerShell).Select(t => t.Folder));
        // Where it runs can't be told.
        Assert.Empty(Read("cd $env:PROJECT; git stash", ShellKind.PowerShell));
    }

    [Theory]
    [InlineData("git status")]
    [InlineData("git log -5")]
    [InlineData("git diff HEAD")]
    [InlineData("git show HEAD")]
    [InlineData("git branch")]
    [InlineData("git branch -D old")]
    [InlineData("git fetch")]
    [InlineData("git push origin main")]
    [InlineData("git stash list")]
    [InlineData("git stash show -p")]
    [InlineData("git clean -n")]
    [InlineData("git commit -m 'git add -A'")]
    [InlineData("git commit -m x README.md")]
    [InlineData("git add README.md")]
    [InlineData("git add Sources")]
    [InlineData("git reset README.md")]
    [InlineData("git reset -- README.md")]
    [InlineData("git reset HEAD README.md")]
    [InlineData("git restore --staged README.md")]
    [InlineData("git add -n .")]
    [InlineData("echo git stash")]
    [InlineData("grep -r 'git reset --hard' .")]
    [InlineData("git checkout --help")]
    [InlineData("ls && pwd")]
    [InlineData("")]
    // It can't be told where these run.
    [InlineData("cd $PROJECT && git stash")]
    [InlineData("git -C \"$DIR\" stash")]
    [InlineData("git --git-dir=/x/.git stash")]
    public void WhatOnlyReadsOrNamesFilesIsLetThrough(string command) => Assert.Empty(Read(command));

    /// <summary><c>git checkout -- file</c> throws away one file's changes: that is that file's business, not the folder's.</summary>
    [Theory]
    [InlineData("git checkout -- Sources/A.cs")]
    [InlineData("git checkout Sources/A.cs")]
    [InlineData("git checkout HEAD~1 -- Sources/A.cs")]
    [InlineData("git restore Sources/A.cs")]
    [InlineData("cd Sources && git restore A.cs")]
    [InlineData("git stash push -- Sources/A.cs")]
    public void GoingBackOnNamedFilesNamesThem(string command)
    {
        var file = ClaimPath.KeyOf(_root["Sources/A.cs"]);
        var found = Read(command);
        var tree = Assert.Single(found);
        Assert.Equal([file], tree.Paths.Select(ClaimPath.KeyOf));
        Assert.True(tree.IsDestructive);
    }

    [Fact]
    public void WhatAGlobNamesIsntKnownHere() => Assert.Empty(Read("git checkout -- '*.cs'"));
}

/// <summary>The order of a fan-out, worked out before anything starts (Vision for macOS 0.26: DelegatePlanTests.swift).</summary>
public sealed class DelegatePlanTests
{
    private static readonly string Workspace = Path.Combine(Path.GetTempPath(), "vision-plan");

    private static IReadOnlyList<ClaimPath> Files(params string[] names) =>
        names.Select(n => ClaimPath.Reserving(n, Workspace)).OfType<ClaimPath>().ToList();

    private static DelegatePlan Make(IReadOnlyList<IReadOnlyList<int>> after, IReadOnlyList<IReadOnlyList<ClaimPath>>? files = null)
    {
        var (plan, problem) = DelegatePlan.Make(after, files ?? after.Select(_ => (IReadOnlyList<ClaimPath>)[]).ToList());
        return plan ?? throw new Xunit.Sdk.XunitException(problem);
    }

    /// <summary>Tasks by number, as the model sees them.</summary>
    private static List<int>? Numbers(string json, int task = 3)
    {
        var (places, _) = DelegatePlan.AfterFrom(JsonNode.Parse($$"""{"after":{{json}}}""")!["after"], task - 1, ["api", "Write the docs", "tests"]);
        return places?.Select(p => p + 1).ToList();
    }

    private static string Problem(string json, int task = 3) =>
        DelegatePlan.AfterFrom(JsonNode.Parse($$"""{"after":{{json}}}""")!["after"], task - 1, ["api", "docs", "tests"]).Problem ?? "";

    [Fact]
    public void TasksThatShareAFileWaitForEachOtherInTheOrderGiven()
    {
        var plan = Make([[], [], []], [Files("src/a.ts"), Files("docs/"), Files("src/*.ts", "docs/x.md")]);
        Assert.Equal([[], [], [0, 1]], plan.Behind.Select(b => b.ToArray()));
        Assert.Equal(DelegatePlan.Turn.Start, plan.TurnOf(0, [null, null, null]));
        Assert.Equal(DelegatePlan.Turn.Start, plan.TurnOf(1, [null, null, null]));
        Assert.Equal(DelegatePlan.Turn.Wait, plan.TurnOf(2, [true, null, null]));
        Assert.Equal(DelegatePlan.Turn.Start, plan.TurnOf(2, [false, false, null])); // it only had to wait: it needs nothing from them
    }

    /// <summary>The first may only run after the third: sharing a file mustn't make them wait for each other.</summary>
    [Fact]
    public void AfterDecidesTheOrderOfTasksThatShareAFile()
    {
        var shared = Files("src/a.ts");
        var plan = Make([[2], [], []], [shared, shared, shared]);
        Assert.Equal([[2], [], []], plan.After.Select(a => a.ToArray()));
        Assert.Equal([[], [0], []], plan.Behind.Select(b => b.ToArray()));
        // 3, then 1, then 2.
        Assert.Equal([DelegatePlan.Turn.Wait, DelegatePlan.Turn.Wait, DelegatePlan.Turn.Start], Enumerable.Range(0, 3).Select(t => plan.TurnOf(t, [null, null, null])));
        Assert.Equal([DelegatePlan.Turn.Start, DelegatePlan.Turn.Wait], Enumerable.Range(0, 2).Select(t => plan.TurnOf(t, [null, null, true])));
        Assert.Equal(DelegatePlan.Turn.Start, plan.TurnOf(1, [true, null, true]));
    }

    [Fact]
    public void ATaskIsSkippedOnlyWhenNothingCameOfAnyItNeeds()
    {
        var plan = Make([[], [], [0, 1]]);
        Assert.Equal(DelegatePlan.Turn.Wait, plan.TurnOf(2, [false, null, null]));
        Assert.Equal(DelegatePlan.Turn.Start, plan.TurnOf(2, [false, true, null]));
        Assert.Equal(DelegatePlan.Turn.Skip, plan.TurnOf(2, [false, false, null]));
    }

    [Fact]
    public void ACircleIsAnErrorThatNamesIt()
    {
        var (plan, problem) = DelegatePlan.Make([[], [2], [3], [1]], [[], [], [], []]);
        Assert.Null(plan);
        Assert.Contains("2 → 3 → 4 → 2", problem);
    }

    [Fact]
    public void AfterIsReadHoweverItIsSent()
    {
        Assert.Equal([1, 2], Numbers("[1, 2]"));
        Assert.Equal([1], Numbers("1"));
        Assert.Equal([2], Numbers("2.0"));
        Assert.Equal([1], Numbers("\"1\""));
        Assert.Equal([1, 2], Numbers("\"1, 2\""));
        Assert.Equal([1, 2], Numbers("\"[1, 2]\""));
        Assert.Equal([1, 2], Numbers("[\"1\", 2, \"1\"]"));
        Assert.Equal([2], Numbers("\"task 2\""));
        Assert.Equal([1, 2], Numbers("[\"#1\", \"Task 2\"]"));
        Assert.Equal([2], Numbers("\"write the docs\""));
        Assert.Equal([1], Numbers("[\"API\"]"));
        Assert.Equal([], Numbers("null"));
        Assert.Equal([], Numbers("\"\""));
        Assert.Equal([], Numbers("[]"));
    }

    [Fact]
    public void ABadNumberIsAnErrorThatSaysWhatIsWrong()
    {
        Assert.Contains("there is no task 4", Problem("[4]"));
        Assert.Contains("there is no task 0", Problem("0"));
        Assert.Contains("task 3 comes after itself", Problem("[3]"));
        Assert.Contains("numbers of other tasks", Problem("\"the first one\""));
        Assert.Contains("numbers of other tasks", Problem("[1.5]"));
        Assert.Contains("there is no task", Problem("-2147483648"));
    }
}
