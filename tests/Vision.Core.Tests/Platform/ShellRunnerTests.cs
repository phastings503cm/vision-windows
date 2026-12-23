using System.Diagnostics;

namespace Vision.Core.Tests;

/// <summary>Commands written for the shell the runner uses on this OS: bash on Linux/macOS, PowerShell
/// on Windows (AgentShell.Default).</summary>
internal static class Sh
{
    public static string Pick(string bash, string powershell) => OperatingSystem.IsWindows() ? powershell : bash;
}

/// <summary>Ported from the runCommand tests in PTYTests.swift (the Mac ran commands on a pty; the
/// Windows port pipes them through <see cref="ShellRunner"/>), plus new ones for what the runner
/// promises: stdin is closed, output is cleaned, cancellation stops the command.</summary>
public sealed class ShellRunnerTests : IDisposable
{
    private readonly TempDirectory _cwd = new("vision-shell");

    public void Dispose() => _cwd.Dispose();

    private Task<ShellResult> Run(string command, double timeoutSeconds = 10, int maxCapture = 200_000,
                                  Action<string>? onOutput = null, CancellationToken cancellationToken = default) =>
        ShellRunner.RunAsync(command, _cwd.Path, AgentShell.Default, TimeSpan.FromSeconds(timeoutSeconds), maxCapture,
            onOutput, cancellationToken);

    [Fact]
    public async Task RunCommandCapturesOutputAndExitStatus()
    {
        var result = await Run("echo hi-shell-run; exit 0");
        Assert.False(result.TimedOut);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("hi-shell-run", result.Output);
    }

    [Fact]
    public async Task RunCommandReportsNonZeroExit()
    {
        var result = await Run("exit 7");
        Assert.False(result.TimedOut);
        Assert.Equal(7, result.ExitCode);
    }

    /// <summary>A quiet-but-legitimately-slow command (no output) must NOT be killed on the idle limit —
    /// only on the full timeout. This is the "don't kill my slow build" guarantee.</summary>
    [Fact]
    public async Task RunCommandAllowsQuietSlowCommandUntilFullTimeout()
    {
        var result = await Run(Sh.Pick("sleep 2.5; echo finished-quietly",
            "Start-Sleep -Milliseconds 2500; Write-Output 'finished-quietly'"), timeoutSeconds: 6);
        Assert.False(result.TimedOut, "a quiet command that finishes in time must not be stopped");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("finished-quietly", result.Output);
    }

    [Fact]
    public async Task StdinIsClosedSoReadsGetEndOfFile()
    {
        var result = await Run(Sh.Pick("read x; echo \"got:$x\"", "$x = [Console]::In.ReadLine(); \"got:$x\""));
        Assert.False(result.TimedOut, "a read must see end-of-file, not wait for input");
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("got:", result.Output.Trim());
    }

    [Fact]
    public async Task RunsInTheWorkingDirectory()
    {
        _cwd.Write("sentinel.txt", "hello");
        var result = await Run(Sh.Pick("ls", "Get-ChildItem -Name"));
        Assert.Contains("sentinel.txt", result.Output);
    }

    [Fact]
    public async Task StdoutAndStderrAreBothCaptured()
    {
        var result = await Run(Sh.Pick("echo to-out; echo to-err 1>&2", "Write-Output 'to-out'; [Console]::Error.WriteLine('to-err')"));
        Assert.Contains("to-out", result.Output);
        Assert.Contains("to-err", result.Output);
    }

    [Fact]
    public async Task AnsiEscapesAreStrippedFromTheCapture()
    {
        var result = await Run(Sh.Pick(@"printf 'a\033[31mred\033[0m\n'", "Write-Output \"a$([char]27)[31mred$([char]27)[0m\""));
        Assert.Equal("ared", result.Output.Trim());
    }

    [Fact]
    public async Task OutputIsStreamedAndTheCaptureKeepsTheTail()
    {
        var streamed = new LockedList();
        var result = await Run(Sh.Pick("head -c 5000 /dev/zero | tr '\\0' 'x'; echo; echo END", "'x' * 5000; 'END'"),
            maxCapture: 100, onOutput: streamed.Add);

        Assert.Contains("END", string.Concat(streamed.Items));
        Assert.True(result.Output.Length <= 100);
        Assert.EndsWith("END", result.Output.TrimEnd());
    }

    [Fact]
    public async Task AMissingWorkingDirectoryIsReportedNotThrown()
    {
        var result = await ShellRunner.RunAsync("echo hi", _cwd["does-not-exist"], AgentShell.Default, TimeSpan.FromSeconds(5));
        Assert.Equal(-1, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.StartsWith("Could not start", result.Output);
    }

    [Fact]
    public async Task CancellationStopsTheCommand()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Run(Sh.Pick("sleep 30", "Start-Sleep 30"), timeoutSeconds: 60, cancellationToken: cts.Token));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"cancellation took {clock.Elapsed}");
    }

    /// <summary>Ported from testCancellingACommandStopsEveryGroupInItsSession: a part of the command out of reach of a kill
    /// sent to the shell alone is ended too. On the Mac that part put itself in a process group of its own (job control, or
    /// GNU timeout); here it is a program whose parent has already gone (a script that launched it and returned), which a
    /// walk down the shell's tree never finds. Off Windows the runner's tree walk reaches the job-control case already.</summary>
    [Fact]
    public async Task CancellingACommandStopsEverythingItStarted()
    {
        var (marker, ready) = Strays.Marked(_cwd, "session");
        var pidFile = _cwd[$"{marker}.pid"];
        var command = OperatingSystem.IsWindows()
            ? string.Join(Environment.NewLine, Strays.StartOrphan(pidFile), Strays.Touch(ready), "Start-Sleep -Seconds 60")
            : $"set -m; sh -c 'sleep 30; : {marker}' & touch '{ready}'; wait";
        Stray? stray = null;
        try
        {
            using var cts = new CancellationTokenSource();
            var call = Run(command, timeoutSeconds: 120, cancellationToken: cts.Token);
            // Two cold PowerShells on a busy runner take a while.
            Assert.True(await Strays.WaitUntil(() => File.Exists(ready), 60), "the command started");
            if (OperatingSystem.IsWindows())
            {
                stray = Stray.Track(await Strays.WaitForPid(pidFile, 10));
                Assert.True(stray is not null, "the program whose parent has gone is running");
            }
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
            var stopped = OperatingSystem.IsWindows()
                ? await Strays.WaitUntil(() => !stray!.Running, 6)
                : await Strays.WaitUntil(() => !Strays.Running(marker), 6);
            Assert.True(stopped, $"everything the command started is stopped; left: {(OperatingSystem.IsWindows() ? stray!.Describe() : Strays.Leftovers(marker))}");
        }
        finally
        {
            stray?.Kill();
            if (!OperatingSystem.IsWindows()) Strays.Reap(marker);
        }
    }

    /// <summary>The other side of the job: a command that finishes by itself leaves running what it started on purpose (a
    /// server it launched and returned from). Letting go of the job ends nothing; only a cancel or a time limit does.</summary>
    [WindowsFact]
    public async Task ACommandThatFinishesLeavesWhatItStartedRunning()
    {
        var pidFile = _cwd["kept.pid"];
        Stray? stray = null;
        try
        {
            var result = await Run(Strays.StartOrphan(pidFile), timeoutSeconds: 120);
            Assert.False(result.TimedOut, result.Output);
            Assert.Equal(0, result.ExitCode);
            stray = Stray.Track(await Strays.WaitForPid(pidFile, 10));
            Assert.True(stray is not null, "what it started is running");
            await Task.Delay(TimeSpan.FromSeconds(2));
            Assert.True(stray.Running, $"what a finished command started keeps running; {stray.Describe()}");
        }
        finally
        {
            stray?.Kill();
        }
    }

    [Fact]
    public void IdleLimitIsNinetyPercentCappedAt45Seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(5.4), ShellRunner.IdleLimit(TimeSpan.FromSeconds(6)));
        Assert.Equal(TimeSpan.FromSeconds(9), ShellRunner.IdleLimit(TimeSpan.FromSeconds(10)));
        Assert.Equal(TimeSpan.FromSeconds(45), ShellRunner.IdleLimit(TimeSpan.FromSeconds(120)));
    }

    /// <summary>Ported from testIdleLimitGrowsWithAnExplicitTimeout: a timeout the model chose says how long quiet stretches
    /// may be, up to a quarter of it.</summary>
    [Fact]
    public void IdleLimitGrowsWithAnExplicitTimeout()
    {
        Assert.Equal(45, ShellRunner.IdleLimit(TimeSpan.FromSeconds(600)).TotalSeconds, 3);
        Assert.Equal(45, ShellRunner.IdleLimit(TimeSpan.FromSeconds(600), explicitTimeout: false).TotalSeconds, 3);
        Assert.Equal(150, ShellRunner.IdleLimit(TimeSpan.FromSeconds(600), explicitTimeout: true).TotalSeconds, 3);
        Assert.Equal(45, ShellRunner.IdleLimit(TimeSpan.FromSeconds(120), explicitTimeout: true).TotalSeconds, 3);
        Assert.Equal(9, ShellRunner.IdleLimit(TimeSpan.FromSeconds(10), explicitTimeout: true).TotalSeconds, 3);
    }

    /// <summary>Ported from testPromptHeuristic (there is no terminal echo to look at on pipes, so only the line test).</summary>
    [Theory]
    [InlineData("Password: ", true)]
    [InlineData("Compiling 50%\r", true)]
    [InlineData("Continue? [y/N] ", true)]
    [InlineData("Linking App\r\n", false)]
    [InlineData("Build step done\n\u001b[0m", false)] // a colour reset after the newline doesn't make it a prompt
    [InlineData("", false)]
    public void PromptHeuristic(string tail, bool prompt) =>
        Assert.Equal(prompt, ShellRunner.LooksLikePrompt(System.Text.Encoding.UTF8.GetBytes(tail)));
}

/// <summary>The sleep-proof clock the command limits run on. Timing-sensitive, so it runs on its own.</summary>
[Collection(TimingSensitive.Name)]
public sealed class AwakeClockTests
{
    [Fact]
    public async Task AwakeClockIsMonotonicAndKeepsTime()
    {
        var start = AwakeClock.Now;
        var previous = start;
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 200)
        {
            var now = AwakeClock.Now;
            Assert.True(now >= previous, $"went back from {previous} to {now}");
            previous = now;
            await Task.Delay(10);
        }
        var elapsed = AwakeClock.Now - start;
        Assert.InRange(elapsed.TotalMilliseconds, 150, 2_000);
    }
}

/// <summary>Ported: the regression the idle limit targets — a command that prints a prompt and waits
/// for input used to block for the whole timeout. It runs on its own (Timing-sensitive collection) so
/// the rest of the suite can't skew the clock.</summary>
[Collection(TimingSensitive.Name)]
public sealed class ShellRunnerPromptTests : IDisposable
{
    private readonly TempDirectory _cwd = new("vision-shell-prompt");

    public void Dispose() => _cwd.Dispose();

    [Fact]
    public async Task RunCommandStopsOnInteractivePrompt()
    {
        var timeout = TimeSpan.FromSeconds(6); // idle limit 0.9 × 6 = 5.4 s
        var clock = Stopwatch.StartNew();
        var result = await ShellRunner.RunAsync(
            Sh.Pick("printf 'Password: '; sleep 30", "Write-Host -NoNewline 'Password: '; Start-Sleep 30"),
            _cwd.Path, AgentShell.Default, timeout);
        clock.Stop();

        Assert.True(result.TimedOut, "a prompt-waiting command must be flagged as stopped");
        Assert.NotEqual(0, result.ExitCode); // killed, not exited cleanly
        Assert.Contains("Password:", result.Output);
        if (OperatingSystem.IsWindows())
        {
            // PowerShell's start-up delays the prompt, so the idle and total limits nearly coincide;
            // what matters is that the 30 s sleep was cut short.
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"took {clock.Elapsed}");
        }
        else
        {
            // bash prints at once, so the idle limit (5.4 s) fires before the 6 s timeout.
            Assert.True(clock.Elapsed < timeout, $"should stop on the idle limit, not the full timeout ({clock.Elapsed})");
        }
    }

    [Fact]
    public async Task CommandJobReadsTheCpuTimeACommandUses()
    {
        var shell = AgentShell.Default;
        // Busy for longer than the test looks (bash's SECONDS ticks whole seconds, so this is 3-4 s): off Windows the time
        // is the shell's own, which can't be read once it has exited.
        var busy = Sh.Pick("end=$((SECONDS+4)); while [ $SECONDS -lt $end ]; do :; done",
            "$end = (Get-Date).AddSeconds(4); while ((Get-Date) -lt $end) { }");
        using var process = new Process { StartInfo = shell.CreateStartInfo(busy, _cwd.Path) };
        process.Start();
        using var job = CommandJob.For(process);
        if (OperatingSystem.IsWindows())
        {
            Assert.True(job.CountsTheTree, "the shell is in a job that counts its whole tree");
            // Only counting: a program that starts a child with CREATE_BREAKAWAY_FROM_JOB still can.
            Assert.True(job.AllowsBreakaway, "the job lets its programs break away");
        }
        var first = job.CpuTime();
        Assert.NotNull(first);
        await Task.Delay(1_500);
        var later = job.CpuTime();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotNull(later);
        // A busy loop for a second and a half: at least a little of it lands on a CPU, however loaded the machine is.
        Assert.True(later > first + TimeSpan.FromMilliseconds(50), $"{first} then {later}");
    }

    /// <summary>Handles (Windows) or file descriptors (Linux, macOS) this process holds open.</summary>
    private static int OpenHandles()
    {
        if (OperatingSystem.IsWindows())
        {
            using var self = Process.GetCurrentProcess();
            return self.HandleCount;
        }
        var folder = Directory.Exists("/proc/self/fd") ? "/proc/self/fd" : "/dev/fd";
        return Directory.GetFileSystemEntries(folder).Length;
    }

    /// <summary>Ported from testOneShotCommandsGiveBackTheirDescriptors: each command closes its pipes when it ends, not
    /// when the garbage collector gets to them (a busy chat runs hundreds).</summary>
    // Unix only: there the count is open file descriptors, exactly the pipes this is about. Windows' HandleCount also counts
    // the runtime's own thread, event and wait handles, which moved by about one per run on the CI runner.
    [UnixFact]
    public async Task OneShotCommandsGiveBackTheirHandles()
    {
        await ShellRunner.RunAsync("echo warm-up", _cwd.Path, AgentShell.Default, TimeSpan.FromSeconds(30));
        await Task.Delay(300);
        var before = OpenHandles();
        for (var i = 0; i < 12; i++)
        {
            var result = await ShellRunner.RunAsync($"echo run-{i}", _cwd.Path, AgentShell.Default, TimeSpan.FromSeconds(30));
            Assert.Equal(0, result.ExitCode);
        }
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (OpenHandles() - before >= 12 && DateTime.UtcNow < deadline) await Task.Delay(100);
        // Twelve runs that each kept their two pipes would hold 24 more.
        Assert.True(OpenHandles() - before < 12, $"{before} open before, {OpenHandles()} after");
    }

    private Task<ShellResult> Run(string command, double timeoutSeconds, double idleSeconds) =>
        ShellRunner.RunAsync(command, _cwd.Path, AgentShell.Default, TimeSpan.FromSeconds(timeoutSeconds),
            idleLimit: TimeSpan.FromSeconds(idleSeconds));

    /// <summary>PowerShell takes a moment to start; what matters is that the long sleep was cut short.</summary>
    private static TimeSpan Quickly => TimeSpan.FromSeconds(OperatingSystem.IsWindows() ? 10 : 5);

    [Fact]
    public async Task AQuietCommandWhoseLastLineEndedIsNotTakenForAPrompt()
    {
        var result = await Run(Sh.Pick("echo working; sleep 2.5; echo finished",
            "Write-Output 'working'; Start-Sleep -Milliseconds 2500; Write-Output 'finished'"), 10, 1);
        Assert.False(result.TimedOut, result.Output);
        Assert.Contains("finished", result.Output);
    }

    [Fact]
    public async Task APromptWithoutANewlineIsStoppedOnTheIdleLimit()
    {
        var clock = Stopwatch.StartNew();
        var result = await Run(Sh.Pick("printf 'Continue? [y/N] '; sleep 8",
            "Write-Host -NoNewline 'Continue? [y/N] '; Start-Sleep 8"), 10, 1);
        Assert.True(result.TimedOut);
        Assert.True(result.StoppedAtPrompt);
        Assert.True(clock.Elapsed < Quickly, $"took {clock.Elapsed}");
        Assert.Contains("Continue?", result.Output);
    }

    [Fact]
    public async Task AQuietCommandStillUsingCPUIsLeftToWork()
    {
        // Prints without a newline (prompt-like), then computes for ~3 s without printing.
        var result = await Run(Sh.Pick(
            "printf 'crunching'; end=$((SECONDS+3)); while [ $SECONDS -lt $end ]; do :; done; echo; echo finished",
            "Write-Host -NoNewline 'crunching'; $end = (Get-Date).AddSeconds(3); while ((Get-Date) -lt $end) { }; Write-Host ''; Write-Host 'finished'"),
            15, 1);
        Assert.False(result.TimedOut, $"killed while it was working: {result.Output}");
        Assert.Contains("finished", result.Output);
    }

    [Fact]
    public async Task AnIdleStopAtAPromptSaysSoAndTheFullTimeoutDoesNot()
    {
        var prompt = await Run(Sh.Pick("printf 'Continue? [y/N] '; sleep 8",
            "Write-Host -NoNewline 'Continue? [y/N] '; Start-Sleep 8"), 10, 1);
        Assert.True(prompt.TimedOut);
        Assert.True(prompt.StoppedAtPrompt);
        var slow = await Run(Sh.Pick("echo start; sleep 8", "Write-Output 'start'; Start-Sleep 8"),
            OperatingSystem.IsWindows() ? 4 : 2, 1);
        Assert.True(slow.TimedOut);
        Assert.False(slow.StoppedAtPrompt, "the full timeout ran out; no prompt was seen");
    }

    /// <summary>A command still printing when its time runs out is slow, not stuck at a prompt: telling the model it
    /// "appears to be waiting for interactive input" sends it looking for a prompt that isn't there.</summary>
    [Fact]
    public async Task ATimeoutWhileStillPrintingIsNotReportedAsAPrompt()
    {
        var context = new ToolContext
        {
            Workspace = _cwd.Path,
            Policy = new PermissionPolicy(PermissionPreset.FullAccess, _cwd.Path),
            Client = new ScriptedClient(),
            Registry = new ToolRegistry([]),
        };
        var command = Sh.Pick("while :; do echo tick; sleep 0.5; done", "while ($true) { 'tick'; Start-Sleep -Milliseconds 500 }");
        var result = await new RunShellCommandTool().ExecuteAsync(Args.Json(new { command, timeout = 5 }), context, CancellationToken.None);
        Assert.Contains("timed out after 5s", result.Output);
        Assert.DoesNotContain("interactive input", result.Output);
        Assert.Contains("tick", result.Output);
    }
}

/// <summary>New: run_shell_command's formatting of the runner's result.</summary>
public sealed class RunShellCommandToolTests : IDisposable
{
    private readonly TempDirectory _cwd = new("vision-shell-tool");

    public void Dispose() => _cwd.Dispose();

    private async Task<string> Execute(string arguments)
    {
        var context = new ToolContext
        {
            Workspace = _cwd.Path,
            Policy = new PermissionPolicy(PermissionPreset.FullAccess, _cwd.Path),
            Client = new ScriptedClient(),
            Registry = new ToolRegistry([]),
        };
        return (await new RunShellCommandTool().ExecuteAsync(arguments, context, CancellationToken.None)).Output;
    }

    [Fact]
    public async Task OutputIsReturnedTrimmed()
    {
        Assert.Equal("hi", await Execute("""{"command":"echo hi"}"""));
    }

    [Fact]
    public async Task SilentSuccessSaysSo()
    {
        Assert.Equal("(no output)", await Execute("""{"command":"exit 0"}"""));
    }

    [Fact]
    public async Task NonZeroExitIsReported()
    {
        Assert.StartsWith("Command exited with code 3.", await Execute("""{"command":"exit 3","timeout":"20"}"""));
    }

    [Fact]
    public async Task CommandIsRequired()
    {
        Assert.Equal("Error: command is required.", await Execute("""{"command":"  "}"""));
    }

    [Fact]
    public void ATimeoutIsWordedForTheLimitThatRanOut()
    {
        var idle = TimeSpan.FromSeconds(45);
        Assert.Equal("Command timed out after 120s (it produced no output).\n",
            RunShellCommandTool.Describe(new ShellResult("", -1, TimedOut: true), 120, idle));
        Assert.Equal("Stopped — the command appears to be waiting for interactive input (silent at a prompt for ~45s). " +
                     "Rerun with flags that answer the prompt, or tell the user what input it needs.\nPassword:",
            RunShellCommandTool.Describe(new ShellResult("Password: ", -1, TimedOut: true, StoppedAtPrompt: true), 120, idle));
        Assert.Equal("Command timed out after 120s while still running. If it needs longer, rerun with a larger timeout " +
                     "(up to 600), or start it with process_start and follow it with process_read.\nstep 3 of 9",
            RunShellCommandTool.Describe(new ShellResult("step 3 of 9\n", -1, TimedOut: true), 120, idle));
    }

    [Fact]
    public void TheWatchdogWaitsALittleLongerThanTheCommandsOwnLimit()
    {
        Assert.Equal(TimeSpan.FromSeconds(135), RunShellCommandTool.WatchdogLimit("{\"command\":\"x\"}"));
        Assert.Equal(TimeSpan.FromSeconds(615), RunShellCommandTool.WatchdogLimit("{\"command\":\"x\",\"timeout\":600}"));
        Assert.Equal(TimeSpan.FromSeconds(615), RunShellCommandTool.WatchdogLimit("{\"command\":\"x\",\"timeout\":9000}"));
        Assert.Equal(TimeSpan.FromSeconds(20), RunShellCommandTool.WatchdogLimit("{\"command\":\"x\",\"timeout\":1}"));
    }

    [Fact]
    public void SpecNamesTheShellAndItsSyntax()
    {
        var cmd = RunShellCommandTool.SpecFor(new AgentShell(ShellKind.Cmd, @"C:\Windows\System32\cmd.exe", "Command Prompt (cmd.exe)"));
        Assert.Contains("Command Prompt (cmd.exe)", cmd.Description);
        Assert.Contains("cmd syntax", cmd.Description);
        Assert.Contains("stdin is closed", cmd.Description);
        Assert.Equal(RunShellCommandTool.ToolName, cmd.Name);
    }
}
