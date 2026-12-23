using System.Diagnostics;
using System.Text;

namespace Vision.Core.Tests;

/// <summary>Processes a test starts that a stop has to end, and how to tell whether any of them is left. On Linux and macOS
/// they carry a marker in their command line, as the Mac's tests do (pgrep, ps, pkill). On Windows a process's command line
/// can't be read without WMI, so the script writes the process id to a file instead, and the process is told apart from a
/// later one given the same id by when it started.</summary>
internal static class Strays
{
    // MARK: Linux and macOS: a marker in the command line

    /// <summary>A marker for a test's processes, and a file the script touches once it is under way.</summary>
    public static (string Marker, string Ready) Marked(TempDirectory folder, string name)
    {
        var marker = $"vision-{name}-{Guid.NewGuid():N}"[..(16 + name.Length)];
        return (marker, folder[$"{marker}.ready"]);
    }

    /// <summary>Runs <paramref name="tool"/>, waits for it and gives its exit status (-1 when it couldn't be started).</summary>
    public static int Run(string tool, params string[] arguments)
    {
        try
        {
            var info = new ProcessStartInfo(tool) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in arguments) info.ArgumentList.Add(argument);
            using var process = Process.Start(info);
            if (process is null) return -1;
            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return -1;
        }
    }

    /// <summary>Whether a process whose command line contains <paramref name="marker"/> is still running.</summary>
    public static bool Running(string marker) => Run("pgrep", "-f", marker) == 0;

    /// <summary>What still runs with <paramref name="marker"/> in its command line (pid, parent, group, state, command): a
    /// failure says what was left and whose group it was in.</summary>
    public static string Leftovers(string marker)
    {
        try
        {
            var info = new ProcessStartInfo("ps") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { "-axww", "-o", "pid=,ppid=,pgid=,stat=,command=" }) info.ArgumentList.Add(argument);
            using var ps = Process.Start(info);
            if (ps is null) return "";
            var listing = ps.StandardOutput.ReadToEnd();
            ps.StandardError.ReadToEnd();
            ps.WaitForExit();
            return string.Join("\n", listing.Split('\n').Where(line => line.Contains(marker, StringComparison.Ordinal)));
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return "";
        }
    }

    /// <summary>Kills anything a failed test left behind.</summary>
    public static void Reap(string marker) => Run("pkill", "-9", "-f", marker);

    // MARK: Windows: the id a script wrote

    /// <summary>Windows PowerShell, on every Windows.</summary>
    public static string PowerShell => Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    /// <summary><paramref name="script"/> for -EncodedCommand (UTF-16LE base64), which no quoting rule on the way can
    /// change.</summary>
    public static string Encoded(string script) => Convert.ToBase64String(Encoding.Unicode.GetBytes(script));

    /// <summary>A PowerShell single-quoted string.</summary>
    public static string Quote(string text) => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";

    /// <summary>PowerShell that writes a file, for "the script is under way".</summary>
    public static string Touch(string path) => $"[System.IO.File]::WriteAllText({Quote(path)}, 'ready')";

    /// <summary>PowerShell that starts a PowerShell which sleeps <paramref name="seconds"/> on a hidden console of its own,
    /// so neither a Ctrl+C typed into the caller's console nor that console closing reaches it (it is born out of their
    /// reach, as the Mac's late child is born ignoring SIGTERM), and writes its process id to <paramref name="pidFile"/>.
    /// Only .NET calls, no cmdlets: it runs in a <c>finally</c> after Ctrl+C has stopped the script, where PowerShell may refuse
    /// to start a command.</summary>
    public static string StartChild(string pidFile, int seconds = 60)
    {
        var sleep = Encoded($"Start-Sleep -Seconds {seconds}");
        return string.Join(Environment.NewLine,
            $"$visionChild = [System.Diagnostics.ProcessStartInfo]::new({Quote(PowerShell)})",
            $"$visionChild.Arguments = '-NoLogo -NoProfile -NonInteractive -EncodedCommand {sleep}'",
            "$visionChild.UseShellExecute = $false",
            "$visionChild.CreateNoWindow = $true",
            "$visionStarted = [System.Diagnostics.Process]::Start($visionChild)",
            // Written aside and moved into place, so a reader never sees half an id.
            $"[System.IO.File]::WriteAllText({Quote(pidFile + ".tmp")}, [string]$visionStarted.Id)",
            $"[System.IO.File]::Move({Quote(pidFile + ".tmp")}, {Quote(pidFile)})");
    }

    /// <summary>PowerShell that leaves a sleeping PowerShell behind whose parent has already gone: a second PowerShell starts
    /// it (<see cref="StartChild"/>) and exits, and the caller waits for that. A walk down the caller's tree by parent ids
    /// never finds it, as a kill sent to the Mac's process group never reached a job in a group of its own.</summary>
    public static string StartOrphan(string pidFile, int seconds = 60) => string.Join(Environment.NewLine,
        $"$visionMiddle = [System.Diagnostics.ProcessStartInfo]::new({Quote(PowerShell)})",
        $"$visionMiddle.Arguments = '-NoLogo -NoProfile -NonInteractive -EncodedCommand {Encoded(StartChild(pidFile, seconds))}'",
        "$visionMiddle.UseShellExecute = $false",
        "$visionMiddle.CreateNoWindow = $true",
        "[System.Diagnostics.Process]::Start($visionMiddle).WaitForExit()");

    /// <summary>The id written to <paramref name="pidFile"/>, once it is there; 0 if it never comes.</summary>
    public static async Task<int> WaitForPid(string pidFile, double seconds)
    {
        var pid = 0;
        await WaitUntil(() => (pid = ReadPid(pidFile)) > 0, seconds);
        return pid;
    }

    private static int ReadPid(string file)
    {
        try
        {
            return File.Exists(file) && int.TryParse(File.ReadAllText(file).Trim().TrimStart('\uFEFF'), out var pid) ? pid : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    /// <summary>Polls <paramref name="condition"/> until it holds or <paramref name="seconds"/> have passed.</summary>
    public static async Task<bool> WaitUntil(Func<bool> condition, double seconds)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            if (condition()) return true;
            await Task.Delay(50);
        }
        return condition();
    }
}

/// <summary>A process a test started, known by its id and when it started: an id that came round again isn't taken for
/// it.</summary>
internal sealed record Stray(int Pid, DateTime Started)
{
    /// <summary>The process with id <paramref name="pid"/> as it is now; null when it has gone already.</summary>
    public static Stray? Track(int pid)
    {
        if (pid <= 0) return null;
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited ? null : new Stray(pid, process.StartTime);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    public bool Running
    {
        get
        {
            try
            {
                using var process = Process.GetProcessById(Pid);
                return !process.HasExited && process.StartTime == Started;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return false;
            }
        }
    }

    /// <summary>What it is, for a failure: id, program and start time while it runs, "gone" once it doesn't.</summary>
    public string Describe()
    {
        if (!Running) return $"{Pid} gone";
        try
        {
            using var process = Process.GetProcessById(Pid);
            return $"{Pid} {process.ProcessName} started {Started:HH:mm:ss.fff}";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return $"{Pid} gone";
        }
    }

    /// <summary>Ends it, if a failed test left it running.</summary>
    public void Kill()
    {
        if (!Running) return;
        try
        {
            using var process = Process.GetProcessById(Pid);
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception
                                       or NotSupportedException or AggregateException)
        {
            // Gone meanwhile.
        }
    }
}
