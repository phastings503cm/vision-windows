using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Vision.Core;

// MARK: - A clock that stops while the PC sleeps
//
// A command's time limit is about the time it had to work. A laptop whose lid closes in the middle of a build sleeps
// for an hour; counted against the build's ten-minute limit, the sleep would kill every command that was running the
// moment the PC wakes. So the limits are measured on this clock, which does not count sleep or hibernation, as the Mac
// measures them on its uptime clock.

/// <summary>Time since an arbitrary start that does not advance while the PC is asleep or hibernating. Use it for
/// durations (deadlines, idle limits), never as a time of day.</summary>
public static class AwakeClock
{
    /// <summary>The current reading. On Windows it is the unbiased interrupt time (documented to exclude sleep and
    /// hibernation); elsewhere the monotonic stopwatch.</summary>
    public static TimeSpan Now
    {
        get
        {
            if (OperatingSystem.IsWindows() && QueryUnbiasedInterruptTime(out var ticks)) return TimeSpan.FromTicks((long)ticks);
            return Stopwatch.GetElapsedTime(0);
        }
    }

    /// <summary>100-nanosecond units since the system started, not counting time asleep.</summary>
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryUnbiasedInterruptTime(out ulong unbiasedTime);
}
