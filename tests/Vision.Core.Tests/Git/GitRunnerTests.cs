using System.Diagnostics;
using Vision.Core;
using Xunit;

namespace Vision.Core.Tests.Git;

/// <summary>Ported from GitSyncTests.swift and ChildProcessTests.swift: Stop during a git sync stops reads, fetch and push at
/// once, never kills a rebase, merge or commit part-way, starts nothing that changes the branch afterwards, and says
/// nothing. The real runner never stalls on big output and names the subcommand it stopped.</summary>
public sealed class GitRunnerTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-gitrunner");

    public void Dispose() => _root.Dispose();

    /// <summary>A fake git that may cancel the run it is part of.</summary>
    private sealed class Fake(CancellationTokenSource stop, Func<string, List<string>, (int Code, string Output)> answer)
    {
        public List<string> Calls { get; } = [];

        public GitSync Make() => new(async (cwd, args, timeout, cancellationToken) =>
        {
            var joined = string.Join(" ", args);
            (int, string) reply;
            lock (Calls)
            {
                Calls.Add(joined);
                reply = answer(joined, Calls);
            }
            await Task.Yield();
            return reply;
        });

        public void Stop() => stop.Cancel();
    }

    [Fact]
    public async Task StoppingDuringTheFetchSaysNothingAndChangesNothing()
    {
        // The user pressed Stop while the sync ran: the fetch that was stopped failing is not a notice, and the (possibly
        // cut-short) reads must not lead to a merge.
        using var stop = new CancellationTokenSource();
        Fake? fake = null;
        fake = new Fake(stop, (args, _) =>
        {
            if (args.Contains("rev-parse")) return (0, "true");
            if (args == "remote") return (0, "origin");
            if (args.StartsWith("status")) return (0, "## main...origin/main [behind 2]\n");
            if (args.StartsWith("fetch"))
            {
                fake!.Stop();
                return (130, "git fetch was cancelled");
            }
            return (0, "");
        });
        var report = await fake.Make().CheckAsync(_root.Path, stop.Token);
        Assert.IsType<GitSyncReport.Outcome.Cancelled>(report.Result);
        Assert.Null(report.Notice);
        Assert.DoesNotContain(fake.Calls, c => c.Contains("merge"));
    }

    [Fact]
    public async Task StoppingAfterTheReadsStartsNoMerge()
    {
        using var stop = new CancellationTokenSource();
        Fake? fake = null;
        fake = new Fake(stop, (args, calls) =>
        {
            if (args.Contains("rev-parse")) return (0, "true");
            if (args == "remote") return (0, "origin");
            if (args.StartsWith("status"))
            {
                if (calls.Count(c => c.StartsWith("status")) == 2) fake!.Stop();
                return (0, "## main...origin/main [behind 2]\n");
            }
            return (0, "");
        });
        var report = await fake.Make().CheckAsync(_root.Path, stop.Token);
        Assert.IsType<GitSyncReport.Outcome.Cancelled>(report.Result);
        Assert.Equal("main", report.Branch);
        Assert.Null(report.Notice);
        Assert.DoesNotContain(fake.Calls, c => c.Contains("merge") || c.Contains("push") || c.Contains("pull"));
    }

    [Fact]
    public async Task AFailureThatIsNotAStopIsStillReported()
    {
        using var stop = new CancellationTokenSource();
        var fake = new Fake(stop, (args, _) =>
            args.Contains("rev-parse") ? (0, "true")
            : args == "remote" ? (0, "origin")
            : args.StartsWith("status") ? (0, "## main...origin/main [behind 2]\n")
            : args.StartsWith("fetch") ? (128, "fatal: unable to access")
            : (0, ""));
        var report = await fake.Make().CheckAsync(_root.Path, stop.Token);
        Assert.IsType<GitSyncReport.Outcome.Failed>(report.Result);
        Assert.NotNull(report.Notice);
    }

    [Fact]
    public void WhichGitCommandsChangeTheRepository()
    {
        Assert.True(GitSync.ChangesTheRepository(["pull", "--rebase", "--quiet"]));
        Assert.True(GitSync.ChangesTheRepository(["-c", "user.name=x", "-C", "/tmp", "commit", "-q", "-m", "m"]));
        Assert.True(GitSync.ChangesTheRepository(["rebase", "--abort"]));
        Assert.True(GitSync.ChangesTheRepository(["worktree", "add", "x"]));
        Assert.False(GitSync.ChangesTheRepository(["status", "--porcelain", "-b"]));
        Assert.False(GitSync.ChangesTheRepository(["fetch", "origin", "--quiet"]));
        Assert.False(GitSync.ChangesTheRepository(["-c", "alias.merge=x", "diff"]));
        Assert.False(GitSync.ChangesTheRepository([]));
    }

    [Fact]
    public void SubcommandSkipsGlobalOptions()
    {
        Assert.Equal("hang", GitSync.Subcommand(["-c", "alias.hang=!sleep 1", "hang"]));
        Assert.Equal("status", GitSync.Subcommand(["--git-dir", ".git", "--work-tree", ".", "--no-pager", "status"]));
        Assert.Null(GitSync.Subcommand(["--version"]));
    }

    // MARK: The real runner

    /// <summary>git runs without prompts or a sign-in window, and without the optional index lock `status` takes: a read
    /// Stop ends is TerminateProcess on Windows, which leaves any lock git held behind.</summary>
    [Fact]
    public async Task TheGitRunnerAsksNothingAndTakesNoOptionalLocks()
    {
        var run = GitSync.ProcessRunner();
        var result = await run(_root.Path,
            ["-c", "alias.vars=!echo $GIT_TERMINAL_PROMPT $GCM_INTERACTIVE $GIT_OPTIONAL_LOCKS", "vars"], 15, CancellationToken.None);
        Assert.True(result.Code == 0, result.Output);
        Assert.Equal("0 never 0", result.Output.Trim());
    }

    [Fact]
    public async Task TheGitRunnerSurvivesHugeOutput()
    {
        var line = new string('x', 99) + "\n";
        File.WriteAllText(_root["big.txt"], string.Concat(Enumerable.Repeat(line, 3_000))); // ~300 KB
        File.WriteAllText(_root["empty.txt"], "");
        var run = GitSync.ProcessRunner();
        var clock = Stopwatch.StartNew();
        var diff = await run(_root.Path, ["diff", "--no-color", "--no-index", "--", "empty.txt", "big.txt"], 15, CancellationToken.None);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"a diff bigger than the pipe buffer doesn't stall git ({clock.Elapsed})");
        Assert.Equal(1, diff.Code); // --no-index exits 1 when the files differ
        Assert.True(diff.Output.Length > 300_000, $"{diff.Output.Length} chars");
    }

    [Fact]
    public async Task TheGitRunnerStopsWhenCancelledAndNamesTheSubcommand()
    {
        // `git -c alias` running a shell command that never ends stands in for a hung fetch or hook. The cancel waits for the
        // alias's shell to be running: cancelling after a fixed wait cancelled git at some point in its start-up, a different
        // case each run. (Ending what git started after its parent has gone is ChildProcessTests'
        // AStopReachesWhatTheProgramStartedAsItWent.) On Windows the alias runs Windows PowerShell, which writes its own
        // process id: Git for Windows' sh has ids of its own.
        var (marker, ready) = Strays.Marked(_root, "git-cancel");
        var pidFile = _root[$"{marker}.pid"];
        var powerShell = Strays.PowerShell.Replace('\\', '/');
        var alias = OperatingSystem.IsWindows()
            ? $"!{powerShell} -NoLogo -NoProfile -NonInteractive -EncodedCommand " + Strays.Encoded(
                string.Join(Environment.NewLine, $"[System.IO.File]::WriteAllText({Strays.Quote(pidFile)}, [string]$PID)",
                    Strays.Touch(ready), "Start-Sleep -Seconds 30"))
            : $"!touch '{ready}'; sleep 30; : {marker}";
        var run = GitSync.ProcessRunner();
        Stray? stray = null;
        try
        {
            using var stop = new CancellationTokenSource();
            var call = run(_root.Path, ["-c", $"alias.hang={alias}", "hang"], 60, stop.Token);
            Assert.True(await Strays.WaitUntil(() => File.Exists(ready), 30), "git started the alias's shell");
            if (OperatingSystem.IsWindows())
            {
                stray = Stray.Track(await Strays.WaitForPid(pidFile, 5));
                Assert.True(stray is not null, "the alias's program is running");
            }
            var clock = Stopwatch.StartNew();
            stop.Cancel();
            var result = await call;
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1.5), $"took {clock.Elapsed}");
            Assert.Equal(130, result.Code);
            Assert.Equal("git hang was cancelled", result.Output);
            var stopped = OperatingSystem.IsWindows()
                ? await Strays.WaitUntil(() => !stray!.Running, 6)
                : await Strays.WaitUntil(() => !Strays.Running(marker), 6);
            Assert.True(stopped, $"git and what it started are stopped; left: {(OperatingSystem.IsWindows() ? stray!.Describe() : Strays.Leftovers(marker))}");
        }
        finally
        {
            stray?.Kill();
            if (!OperatingSystem.IsWindows()) Strays.Reap(marker);
        }
    }

    [Fact]
    public async Task ATimeoutNamesTheSubcommandNotItsOptions()
    {
        var run = GitSync.ProcessRunner();
        var result = await run(_root.Path, ["-c", "alias.hang=!sleep 30", "hang"], 1, CancellationToken.None);
        Assert.Equal(124, result.Code);
        Assert.Equal("git hang timed out after 1s", result.Output);
    }

    [Fact]
    public async Task ACommitRunsToTheEndEvenWhenCancelled()
    {
        // A commit (or rebase, or merge) stopped part-way leaves the checkout broken: Stop waits for it instead.
        var run = GitSync.ProcessRunner();
        var dir = _root.Path;
        var initialized = await run(dir, ["init", "-q"], 15, CancellationToken.None);
        Assert.True(initialized.Code == 0, initialized.Output);
        File.WriteAllText(_root["a.txt"], "x\n");
        // A slow pre-commit hook: the commit is still running when the cancel lands. (Git for Windows runs it with its sh.)
        var hook = _root[".git/hooks/pre-commit"];
        Directory.CreateDirectory(Path.GetDirectoryName(hook)!);
        File.WriteAllText(hook, "#!/bin/sh\nsleep 1\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await run(dir, ["add", "-A"], 15, CancellationToken.None);
        using var stop = new CancellationTokenSource();
        var call = run(dir, ["-c", "user.name=Vision Tests", "-c", "user.email=tests@example.invalid", "-c", "commit.gpgsign=false",
            "-c", "core.hooksPath=.git/hooks", "commit", "-q", "-m", "one"], 15, stop.Token);
        await Task.Delay(300);
        stop.Cancel();
        var result = await call;
        Assert.True(result.Code == 0, result.Output);
        var log = await run(dir, ["log", "--oneline"], 15, CancellationToken.None);
        Assert.Contains("one", log.Output);
    }
}
