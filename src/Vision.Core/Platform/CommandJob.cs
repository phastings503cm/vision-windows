using System.ComponentModel;
using System.Diagnostics;

namespace Vision.Core;

// MARK: - The CPU time a command uses, and ending all of it
//
// A command that went quiet may be waiting for input, or busy: a link step, one slow test, a compiler that prints nothing
// for a minute. Only the first should be stopped. So run_shell_command watches how much CPU the command and everything it
// started has used: time spent working moves its idle clock on like output does. On Windows the command's shell is put in a
// job object, whose accounting counts every process that was ever in it (a compiler that finished between two looks still
// counts), as the Mac counts a process group's time including the children it reaped.
//
// The same job is what a cancelled or timed-out command is ended with (see ProcessJob): everything the command started is
// in it, a part whose parent has already gone too, as the Mac ends every process in the session the command's shell leads.

/// <summary>Reads the CPU time used by one command and the processes it starts, and ends all of them when the command is
/// cancelled or out of time (<see cref="End"/>). Dispose it when the command is done; without <see cref="End"/> the processes
/// themselves are not affected (the job does not kill on close).</summary>
public sealed class CommandJob : IDisposable
{
    private readonly Process _process;
    private readonly ProcessJob? _job;

    private CommandJob(Process process, ProcessJob? job)
    {
        _process = process;
        _job = job;
    }

    /// <summary>Whether the CPU time comes from a job holding the whole tree (else from the command's own process).</summary>
    public bool CountsTheTree => _job is not null;

    /// <summary>Starts accounting for <paramref name="process"/>, which has just been started. A child it created before
    /// this call is not counted; the shell is the only process at that moment.</summary>
    public static CommandJob For(Process process) => new(process, ProcessJob.Adopt(process));

    /// <summary>User plus kernel time used so far, or null when it can't be read (the process is gone and was never in a
    /// job).</summary>
    public TimeSpan? CpuTime()
    {
        if (_job?.CpuTime() is { } total) return total;
        try
        {
            return _process.TotalProcessorTime;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Ends everything the command started, wherever it is now: a child whose parent has gone, one created as the
    /// stop landed, the shell itself whether or not it is still there. Keeps at it for a few seconds behind the caller and
    /// lets go of the job when done. False when there is no job (not Windows, or the shell couldn't be put in one): the
    /// caller's tree walk is all there is.</summary>
    public bool End() => _job?.EndAndRelease() == true;

    /// <summary>Lets go of the job; after <see cref="End"/> the stop does this itself once it is done.</summary>
    public void Dispose() => _job?.Dispose();

    /// <summary>Whether a program in the job may start a child outside it (CREATE_BREAKAWAY_FROM_JOB). False when there is
    /// no job.</summary>
    internal bool AllowsBreakaway => _job?.AllowsBreakaway == true;
}
