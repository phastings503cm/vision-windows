using System.Diagnostics;
using Vision.Core.Tests.Soak;

namespace Vision.Core.Tests;

/// <summary>A fact for the child-process probe, which reads Windows' Toolhelp snapshot or Linux's /proc (macOS has neither).</summary>
public sealed class ChildProbeFactAttribute : FactAttribute
{
    public ChildProbeFactAttribute()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) Skip = "Child processes are counted on Windows and Linux only.";
    }
}

/// <summary>The soak's probes and its UI-thread lag monitor. The ones that count this process's children run on their own
/// (a test starting processes beside them would move the count).</summary>
[Collection(TimingSensitive.Name)]
public sealed class SoakProbeTests
{
    [Fact]
    public void AReadingHasThisProcesssNumbers()
    {
        var reading = ProcessProbe.Take();
        Assert.True(reading.Threads > 0, $"threads {reading.Threads}");
        Assert.True(reading.MemoryMB > 0, $"memory {reading.MemoryMB}");
        Assert.True(reading.WorkingSetMB > 0, $"working set {reading.WorkingSetMB}");
        Assert.True(reading.ManagedMB > 0, $"managed {reading.ManagedMB}");
        Assert.True(reading.CpuSeconds > 0, $"cpu {reading.CpuSeconds}");
        Assert.True(reading.Children >= 0 && reading.Consoles >= 0);
    }

    [WindowsFact]
    public void WindowsCountsHandlesGuiObjectsAndWhatWasWritten()
    {
        Assert.True(ProcessProbe.Handles() > 0);
        Assert.True(ProcessProbe.Take().GdiObjects >= 0);
        using var folder = new TempDirectory("vision-soak-io");
        var before = ProcessProbe.IoBytesWritten();
        using (var file = new FileStream(Path.Combine(folder.Path, "data.bin"), FileMode.Create, FileAccess.Write, FileShare.None, 4096,
                                         FileOptions.WriteThrough))
        {
            file.Write(new byte[2 * 1024 * 1024]);
            file.Flush(flushToDisk: true);
        }
        Assert.True(ProcessProbe.IoBytesWritten() - before >= 2 * 1024 * 1024);
    }

    [Fact]
    public void FolderBytesAddsUpEveryFileUnderAFolder()
    {
        using var folder = new TempDirectory("vision-soak-folder");
        folder.Write("a.txt", new string('a', 1000));
        folder.Write("deep/er/b.txt", new string('b', 24));
        Assert.Equal(1024, ProcessProbe.FolderBytes(folder.Path));
        Assert.Equal(0, ProcessProbe.FolderBytes(Path.Combine(folder.Path, "missing")));
    }

    private static async Task WaitFor(Func<bool> condition, string what, double seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"timed out waiting for {what}");
            await Task.Delay(50);
        }
    }

    [ChildProbeFact]
    public async Task AChildIsCountedWhileItRuns()
    {
        var before = ProcessProbe.Children().Total;
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/d /c ping -n 30 127.0.0.1 >nul")
            : new ProcessStartInfo("sleep", "30");
        start.CreateNoWindow = true;
        start.UseShellExecute = false;
        using var child = Process.Start(start)!;
        try
        {
            // A child an earlier test left behind can end meanwhile, so "one more than before" may never come; at least one counts.
            await WaitFor(() => ProcessProbe.Children().Total >= 1, "the child to be counted", seconds: 20);
        }
        finally
        {
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
        }
        await WaitFor(() => ProcessProbe.Children().Total <= before, "the child to go");
    }

    [WindowsFact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task APseudoConsoleIsOneConsoleHostUntilItCloses()
    {
        var before = ProcessProbe.Children().Consoles;
        var cmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var session = PseudoConsoleSession.Start($"\"{cmd}\" /d /q /k", Path.GetTempPath(), 80, 24);
        try
        {
            await WaitFor(() => ProcessProbe.Children().Consoles >= before + 1, "the pseudo console's host to be counted");
        }
        finally
        {
            session.Dispose();
        }
        await WaitFor(() => ProcessProbe.Children().Consoles <= before, "the pseudo console's host to go");
    }

    [Fact]
    public async Task TheLagMonitorTimesTheRoundTripOfWhatItPosts()
    {
        using var monitor = new LagMonitor(action => _ = Task.Delay(60).ContinueWith(_ => action(), TaskScheduler.Default))
        {
            Interval = TimeSpan.FromMilliseconds(10),
        };
        monitor.Start();
        await WaitFor(() => monitor.Summary().Count >= 3, "three pings");
        monitor.Stop();
        var summary = monitor.Summary();
        Assert.True(summary.P50 >= 50, $"p50 {summary.P50}");
        Assert.True(summary.Max >= summary.P50);
        Assert.True(monitor.TakeWindowMax() >= 50);
    }

    [Fact]
    public async Task APingStillWaitingCountsTowardTheWindow()
    {
        // The thread watched never answers: a frozen window.
        using var monitor = new LagMonitor(_ => { });
        monitor.Start();
        // The ping goes out once the monitor's thread runs; from then on the wait only grows, read after read.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        double waited;
        while ((waited = monitor.TakeWindowMax()) < 300 && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.True(waited >= 300, $"waited {waited} ms");
        Assert.Equal(0, monitor.Summary().Count);
        monitor.Stop();
    }

    [Fact]
    public void LagIsSummedUpWithTheMacsPercentiles()
    {
        var summary = LagMonitor.Summarize(Enumerable.Range(1, 1000).Select(i => (double)i).ToList());
        Assert.Equal(new LagSummary(1000, 501, 991, 1000, 1000, 900, 750, 0, 0), summary);
        var monitor = new LagMonitor(_ => { });
        monitor.Record(120);
        monitor.Record(2500);
        monitor.Record(30);
        Assert.Equal(2500, monitor.TakeWindowMax());
        Assert.Equal(0, monitor.TakeWindowMax());
        Assert.Equal(new LagSummary(3, 120, 2500, 2500, 2500, 2, 1, 1, 1), monitor.Summary());
    }
}
