using System.Diagnostics;
using System.Text;

namespace Vision.Core.Tests;

/// <summary>Ported from ChildProcessTests.swift: a helper program can't wedge its caller. Big output on both pipes, a cap, a
/// deadline, Stop, a program that can't start, and a quick run that lets go of its handles at once. Commands are written for
/// /bin/sh on Linux and macOS and for Windows PowerShell or cmd on Windows. In the timing-sensitive collection (which runs on
/// its own) because several assert how quickly an answer comes.</summary>
[Collection(TimingSensitive.Name)]
public sealed class ChildProcessTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-child");

    public void Dispose() => _root.Dispose();

    /// <summary>A script for this OS's shell: /bin/sh -c on Linux and macOS, Windows PowerShell -Command on Windows.</summary>
    private static (string File, string[] Arguments) Script(string sh, string powershell) => OperatingSystem.IsWindows()
        ? (Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
           ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", powershell])
        : ("/bin/sh", ["-c", sh]);

    private static Task<ChildProcessResult> Run((string File, string[] Arguments) script, double seconds,
                                                bool mergeError = false, int outputCap = ChildProcess.DefaultOutputCap,
                                                CancellationToken cancellationToken = default) =>
        ChildProcess.RunAsync(script.File, script.Arguments, TimeSpan.FromSeconds(seconds), mergeError: mergeError,
            outputCap: outputCap, cancellationToken: cancellationToken);

    private static bool Alive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static async Task<bool> WaitUntil(Func<bool> condition, double seconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(50);
        }
        return condition();
    }

    /// <summary>What is left of the process with id <paramref name="pid"/>, for a failure.</summary>
    private static string Left(int pid) => Alive(pid) && Stray.Track(pid) is { } left ? left.Describe() : $"{pid} gone";

    private static int ReadPid(string file) =>
        File.Exists(file) && int.TryParse(File.ReadAllText(file).Trim().TrimStart('﻿'), out var pid) ? pid : 0;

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

    [Fact]
    public async Task OutputFarBeyondThePipeBufferOnBothPipesDoesNotDeadlock()
    {
        // 400 KB on stdout and 300 KB on stderr: a reader that waits on one pipe stalls the program on the other.
        var clock = Stopwatch.StartNew();
        var result = await Run(Script(
            "head -c 300000 /dev/zero | tr '\\0' e >&2 & head -c 400000 /dev/zero | tr '\\0' o; wait",
            "[Console]::Error.Write('e' * 300000); [Console]::Out.Write('o' * 400000)"), 30);
        // A deadlock would run into the 30 s limit; PowerShell alone can take several seconds to start on a busy Windows runner.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(OperatingSystem.IsWindows() ? 20 : 10), $"took {clock.Elapsed}");
        Assert.True(result.Ok, $"{result.Status} {result.LaunchError}");
        Assert.Equal(400_000, result.Output.Length);
        Assert.Equal(300_000, result.Error.Length);
    }

    [Fact]
    public async Task OutputBeyondTheCapIsReadAndDropped()
    {
        var result = await Run(Script("head -c 500000 /dev/zero", "[Console]::Out.Write('x' * 500000)"), 30, outputCap: 1_000);
        Assert.True(result.Ok, $"{result.Status} {result.LaunchError}");
        Assert.Equal(1_000, result.Output.Length);
    }

    [Fact]
    public async Task ADeadlineEndsAProgramThatNeverExitsAndKeepsWhatItPrinted()
    {
        var pidFile = _root["deadline.pid"];
        // Prints far more than a pipe holds, then never exits.
        var script = Script(
            $"echo $$ > '{pidFile}'; head -c 300000 /dev/zero | tr '\\0' x; exec sleep 30",
            $"Set-Content -LiteralPath '{pidFile}' -Value $PID; [Console]::Out.Write('x' * 300000); Start-Sleep 30");
        var limit = OperatingSystem.IsWindows() ? 8 : 1;
        var clock = Stopwatch.StartNew();
        var result = await Run(script, limit);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(limit + 6), $"stopped at the deadline, not after the sleep ({clock.Elapsed})");
        Assert.True(result.TimedOut);
        Assert.False(result.Ok);
        Assert.Equal(-1, result.Status);
        Assert.Equal(300_000, result.Output.Length);
        var pid = ReadPid(pidFile);
        Assert.True(pid > 0, "the program wrote its pid");
        Assert.True(await WaitUntil(() => !Alive(pid), 6), $"the program is ended; left: {Left(pid)}");
    }

    [Fact]
    public async Task CancellationStopsTheProgramAndItsTreeAtOnce()
    {
        var pidFile = _root["grandchild.pid"];
        // The inner shell is a grandchild: stopping only the direct child would leave it holding the pipe. (On Windows its
        // script goes as -EncodedCommand: quotes passed through cmd /c arrive as \" and would turn it into a plain string.)
        var inner = Convert.ToBase64String(Encoding.Unicode.GetBytes($"Set-Content -LiteralPath '{pidFile}' -Value $PID; Start-Sleep 30"));
        var script = OperatingSystem.IsWindows()
            ? (Path.Combine(Environment.SystemDirectory, "cmd.exe"),
               new[] { "/d", "/c", "powershell", "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", inner })
            : ("/bin/sh", new[] { "-c", $"sh -c 'echo $$ > \"{pidFile}\"; exec sleep 30' & wait" });
        using var cts = new CancellationTokenSource();
        var call = ChildProcess.RunAsync(script.Item1, script.Item2, TimeSpan.FromSeconds(60), cancellationToken: cts.Token);
        Assert.True(await WaitUntil(() => ReadPid(pidFile) > 0, 15), "the grandchild started");
        var pid = ReadPid(pidFile);
        Assert.True(Alive(pid));
        var clock = Stopwatch.StartNew();
        cts.Cancel();
        var result = await call;
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1.5), $"cancelling answers at once ({clock.Elapsed})");
        Assert.True(result.Cancelled);
        Assert.False(result.Ok);
        Assert.True(await WaitUntil(() => !Alive(pid), 6), $"the whole tree is stopped; left: {Left(pid)}");
    }

    /// <summary>Ported from testAStopReachesWhatTheProgramStartedAsItWent: what the program started is stopped even when the
    /// program has gone, or its parent has, by the time the stop reaches it. On the Mac the program dies of the stop's
    /// SIGTERM, but only after starting a child the signal never reached (git forking a hook or an alias's shell as the stop
    /// lands), and that child ignores SIGTERM from birth, so only the SIGKILL to the group, which must not be skipped because
    /// the program has gone, ends it. On Windows the stop is TerminateProcess, which no program can answer by starting
    /// anything, so the child here is one whose parent has already gone (started through a second PowerShell that exited),
    /// on a console of its own: a walk down the program's tree never finds it, and only the program's job ends it.</summary>
    [Fact]
    public async Task AStopReachesWhatTheProgramStartedAsItWent()
    {
        var (marker, ready) = Strays.Marked(_root, "late");
        var pidFile = _root[$"{marker}.pid"];
        var (file, arguments) = OperatingSystem.IsWindows()
            ? (Strays.PowerShell, new[]
            {
                "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand",
                Strays.Encoded(string.Join(Environment.NewLine,
                    Strays.StartOrphan(pidFile), Strays.Touch(ready), "while ($true) { Start-Sleep -Seconds 1 }")),
            })
            : ("/bin/sh", new[]
            {
                "-c",
                $"trap 'trap \"\" TERM; sh -c \"sleep 30; : {marker}\" & exit 0' TERM\ntouch '{ready}'\nwhile :; do sleep 1; done",
            });
        Stray? stray = null;
        try
        {
            using var cts = new CancellationTokenSource();
            var call = ChildProcess.RunAsync(file, arguments, TimeSpan.FromSeconds(120), cancellationToken: cts.Token);
            // Two cold PowerShells on a busy runner take a while.
            Assert.True(await WaitUntil(() => File.Exists(ready), 60), "the program started");
            if (OperatingSystem.IsWindows())
            {
                stray = Stray.Track(await Strays.WaitForPid(pidFile, 10));
                Assert.True(stray is not null, "the child whose parent has gone is running");
            }
            var clock = Stopwatch.StartNew();
            cts.Cancel();
            var result = await call;
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1.5), $"cancelling answers at once ({clock.Elapsed})");
            Assert.True(result.Cancelled);
            var stopped = OperatingSystem.IsWindows()
                ? await WaitUntil(() => !stray!.Running, 6)
                : await WaitUntil(() => !Strays.Running(marker), 6);
            Assert.True(stopped, $"what it started as it went is stopped too; left: {(OperatingSystem.IsWindows() ? stray!.Describe() : Strays.Leftovers(marker))}");
        }
        finally
        {
            stray?.Kill();
            if (!OperatingSystem.IsWindows()) Strays.Reap(marker);
        }
    }

    /// <summary>The other side of the job: a helper that finishes by itself leaves running what it started on purpose (a
    /// credential helper, a daemon), its parent gone or not. Letting go of the job ends nothing; only a stop does.</summary>
    [WindowsFact]
    public async Task AHelperThatFinishesLeavesWhatItStartedRunning()
    {
        var pidFile = _root["kept.pid"];
        Stray? stray = null;
        try
        {
            var result = await ChildProcess.RunAsync(Strays.PowerShell,
                ["-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", Strays.Encoded(Strays.StartOrphan(pidFile))],
                TimeSpan.FromSeconds(120));
            Assert.True(result.Ok, $"the helper finished: {result.Status} {result.LaunchError}");
            stray = Stray.Track(await Strays.WaitForPid(pidFile, 10));
            Assert.True(stray is not null, "what it started is running");
            // The run lets go of the job once the pipes have had their grace (the program it left holds them).
            await Task.Delay(ChildProcess.DrainGrace + TimeSpan.FromSeconds(2));
            Assert.True(stray.Running, $"what a finished helper started keeps running; {stray.Describe()}");
        }
        finally
        {
            stray?.Kill();
        }
    }

    [Fact]
    public async Task AnAlreadyCancelledRunStartsNothing()
    {
        var marker = _root["ran.txt"];
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var result = await Run(Script($"echo ran > '{marker}'", $"Set-Content -LiteralPath '{marker}' -Value ran"), 10,
            cancellationToken: cts.Token);
        Assert.True(result.Cancelled);
        Assert.Equal(-1, result.Status);
        await Task.Delay(300);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task AQuickHelperAnswersAsSoonAsItExits()
    {
        // The answer comes on end of output, not after the grace period for children that keep the pipe open.
        var (file, arguments) = OperatingSystem.IsWindows()
            ? (Path.Combine(Environment.SystemDirectory, "cmd.exe"), new[] { "/d", "/c", "echo hi" })
            : ("/bin/echo", new[] { "hi" });
        await ChildProcess.RunAsync(file, arguments, TimeSpan.FromSeconds(30)); // warm up
        var clock = Stopwatch.StartNew();
        var result = await ChildProcess.RunAsync(file, arguments, TimeSpan.FromSeconds(30));
        Assert.True(result.Ok);
        Assert.Equal(OperatingSystem.IsWindows() ? "hi\r\n" : "hi\n", Encoding.UTF8.GetString(result.Output));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task AnUnboundedLimitIsNoDeadline()
    {
        var (file, arguments) = OperatingSystem.IsWindows()
            ? (Path.Combine(Environment.SystemDirectory, "cmd.exe"), new[] { "/d", "/c", "echo hi" })
            : ("/bin/echo", new[] { "hi" });
        foreach (var limit in new[] { TimeSpan.MaxValue, Timeout.InfiniteTimeSpan, TimeSpan.FromDays(100) })
        {
            var result = await ChildProcess.RunAsync(file, arguments, limit);
            Assert.True(result.Ok, $"{limit}: {result.Status} {result.LaunchError} timed out {result.TimedOut}");
            Assert.Contains("hi", Encoding.UTF8.GetString(result.Output));
        }
    }

    // Unix only: there the count is open file descriptors, exactly the pipes this is about. Windows' HandleCount also counts
    // the runtime's own thread, event and wait handles, which moved by about one per run on the CI runner.
    [UnixFact]
    public async Task AFinishedRunDoesNotHoldItsHandlesUntilTheDeadline()
    {
        // Dozens of quick git calls, each with a long limit, must not pile up open handles.
        var (file, arguments) = OperatingSystem.IsWindows()
            ? (Path.Combine(Environment.SystemDirectory, "cmd.exe"), new[] { "/d", "/c", "echo hi" })
            : ("/bin/echo", new[] { "hi" });
        await ChildProcess.RunAsync(file, arguments, TimeSpan.FromSeconds(120));
        await Task.Delay(300);
        var before = OpenHandles();
        for (var i = 0; i < 60; i++) await ChildProcess.RunAsync(file, arguments, TimeSpan.FromSeconds(120));
        await Task.Delay(3_000);
        var after = OpenHandles();
        Assert.True(after - before < 50, $"{before} open before, {after} after");
    }

    [Fact]
    public async Task AProgramThatCannotStartIsAnErrorNotACrash()
    {
        var missing = Path.Combine(_root.Path, "vision-no-such-binary" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        var result = await ChildProcess.RunAsync(missing, [], TimeSpan.FromSeconds(5));
        Assert.NotNull(result.LaunchError);
        Assert.Contains("couldn't be started", result.LaunchError);
        Assert.StartsWith("vision-no-such-binary", result.LaunchError);
        Assert.False(result.Ok);
        Assert.Equal(-1, result.Status);
    }

    [Fact]
    public async Task ExitStatusAndStreamsAreReported()
    {
        var failed = await Run(Script("echo out; echo err >&2; exit 3",
            "[Console]::Out.WriteLine('out'); [Console]::Error.WriteLine('err'); exit 3"), 30);
        Assert.Equal(3, failed.Status);
        Assert.False(failed.Ok);
        Assert.Equal("out", Encoding.UTF8.GetString(failed.Output).Trim());
        Assert.Equal("err", Encoding.UTF8.GetString(failed.Error).Trim());

        var merged = await Run(Script("echo out; echo err >&2",
            "[Console]::Out.WriteLine('out'); [Console]::Error.WriteLine('err')"), 30, mergeError: true);
        Assert.Contains("err", Encoding.UTF8.GetString(merged.Output));
        Assert.Contains("out", Encoding.UTF8.GetString(merged.Output));
        Assert.Empty(merged.Error);
    }

    [UnixFact]
    public async Task ASignalIsReportedAs128PlusTheSignal()
    {
        var killed = await ChildProcess.RunAsync("/bin/sh", ["-c", "kill -9 $$"], TimeSpan.FromSeconds(10));
        Assert.Equal(128 + 9, killed.Status);
    }
}
