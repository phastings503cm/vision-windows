using System.Diagnostics;
using System.Runtime.Versioning;

namespace Vision.Core.Tests;

/// <summary>The job a stop ends a command's whole tree with (see <see cref="ProcessJob"/>): it reaches what the tree walk
/// can't, it changes nothing until a stop, and a pseudo console's shell is in it before it runs.</summary>
public sealed class ProcessJobTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-job");

    public void Dispose() => _root.Dispose();

    /// <summary>Windows PowerShell running <paramref name="script"/> on a hidden console of its own.</summary>
    private static Process StartPowerShell(string script)
    {
        var info = new ProcessStartInfo(Strays.PowerShell) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", Strays.Encoded(script) })
            info.ArgumentList.Add(argument);
        return Process.Start(info)!;
    }

    [UnixFact]
    public void ThereIsNoJobOffWindows()
    {
        Assert.Null(ProcessJob.Create());
        using var process = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", "exit 0"]) { UseShellExecute = false })!;
        Assert.Null(ProcessJob.Adopt(process));
        process.WaitForExit();
    }

    [WindowsFact]
    public void AJobThatHeldNothingEndsNothing()
    {
        var job = ProcessJob.Create();
        Assert.NotNull(job);
        Assert.False(job.Holds);
        Assert.False(job.End());
        Assert.False(job.EndAndRelease(), "nothing to end: the caller's tree walk is all there is");
        job.Dispose();
    }

    [WindowsFact]
    public async Task EndingTheJobReachesWhatTheProgramStartedThroughAParentThatHasGone()
    {
        var pidFile = _root["orphan.pid"];
        var ready = _root["orphan.ready"];
        using var program = StartPowerShell(string.Join(Environment.NewLine,
            Strays.StartOrphan(pidFile), Strays.Touch(ready), "Start-Sleep -Seconds 60"));
        var job = ProcessJob.Adopt(program);
        Stray? stray = null;
        try
        {
            Assert.NotNull(job);
            Assert.True(job.Holds);
            Assert.True(job.AllowsBreakaway, "until a stop its programs may leave it, as they can outside Vision");
            Assert.True(await Strays.WaitUntil(() => File.Exists(ready), 60), "the program started");
            stray = Stray.Track(await Strays.WaitForPid(pidFile, 10));
            Assert.True(stray is not null, "the program whose parent has gone is running");
            Assert.True(job.ActiveProcesses >= 2, $"{job.ActiveProcesses} in the job");

            Assert.True(job.EndAndRelease());
            Assert.True(await Strays.WaitUntil(() => !stray.Running, 6), $"the job ends it; left: {stray.Describe()}");
            Assert.True(program.WaitForExit(6_000), "and the program itself");
            // Once everything has gone the stop lets go of the job.
            Assert.True(await Strays.WaitUntil(() => !job.Holds, ProcessJob.Settle.TotalSeconds + 3), "the job is let go of");
        }
        finally
        {
            stray?.Kill();
            if (!program.HasExited) program.Kill(entireProcessTree: true);
            job?.Dispose();
        }
    }

    [WindowsFact]
    public async Task LettingGoOfAJobWithoutAStopLeavesItsProgramsRunning()
    {
        using var program = StartPowerShell("Start-Sleep -Seconds 60");
        try
        {
            var job = ProcessJob.Adopt(program);
            Assert.NotNull(job);
            job.Dispose();
            await Task.Delay(500);
            Assert.False(program.HasExited, "a command that finished normally leaves what it meant to leave");
            Assert.False(job.End(), "a job let go of ends nothing");
        }
        finally
        {
            if (!program.HasExited) program.Kill(entireProcessTree: true);
        }
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public async Task APseudoConsoleShellIsInTheJobBeforeItRuns()
    {
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var job = ProcessJob.Create();
        Assert.NotNull(job);
        using var session = PseudoConsoleSession.Start($"\"{cmd}\" /d /c ping -n 60 127.0.0.1", Path.GetTempPath(), 80, 24,
            exited: code => exited.TrySetResult(code), job: job);
        try
        {
            Assert.True(job.Holds, "the shell went in the job");
            Assert.True(job.ActiveProcesses >= 1, $"{job.ActiveProcesses} in the job");
            Assert.True(job.EndAndRelease());
            var finished = await Task.WhenAny(exited.Task, Task.Delay(TimeSpan.FromSeconds(30)));
            Assert.Same(exited.Task, finished);
        }
        finally
        {
            job.Dispose();
        }
    }
}
