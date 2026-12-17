using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Vision.Core;

// MARK: - The CPU time a command uses
//
// A command that went quiet may be waiting for input, or busy: a link step, one slow test, a compiler that prints nothing
// for a minute. Only the first should be stopped. So run_shell_command watches how much CPU the command and everything it
// started has used: time spent working moves its idle clock on like output does. On Windows the command's shell is put in a
// job object, whose accounting counts every process that was ever in it (a compiler that finished between two looks still
// counts), as the Mac counts a process group's time including the children it reaped.

/// <summary>Reads the CPU time used by one command and the processes it starts. Dispose it when the command is done; the
/// processes themselves are not affected (the job does not kill on close).</summary>
public sealed class CommandJob : IDisposable
{
    private readonly Process _process;
    private readonly SafeJobHandle? _job;

    private CommandJob(Process process, SafeJobHandle? job)
    {
        _process = process;
        _job = job;
    }

    /// <summary>Whether the CPU time comes from a job holding the whole tree (else from the command's own process).</summary>
    public bool CountsTheTree => _job is not null;

    /// <summary>Starts accounting for <paramref name="process"/>, which has just been started. A child it created before
    /// this call is not counted; the shell is the only process at that moment.</summary>
    public static CommandJob For(Process process)
    {
        SafeJobHandle? job = null;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                job = CreateJobObjectW(IntPtr.Zero, null);
                if (job.IsInvalid || !AssignProcessToJobObject(job, process.Handle))
                {
                    job.Dispose();
                    job = null;
                }
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or EntryPointNotFoundException
                                           or DllNotFoundException)
            {
                job?.Dispose();
                job = null;
            }
        }
        return new CommandJob(process, job);
    }

    /// <summary>User plus kernel time used so far, or null when it can't be read (the process is gone and was never in a
    /// job).</summary>
    public TimeSpan? CpuTime()
    {
        if (_job is { IsInvalid: false, IsClosed: false } job && OperatingSystem.IsWindows())
        {
            if (QueryInformationJobObject(job, JobObjectBasicAccountingInformation, out var info,
                                          Marshal.SizeOf<JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>(), IntPtr.Zero))
                return TimeSpan.FromTicks(info.TotalUserTime + info.TotalKernelTime);
        }
        try
        {
            return _process.TotalProcessorTime;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    public void Dispose() => _job?.Dispose();

    // MARK: Native

    private const int JobObjectBasicAccountingInformation = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_ACCOUNTING_INFORMATION
    {
        public long TotalUserTime;
        public long TotalKernelTime;
        public long ThisPeriodTotalUserTime;
        public long ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount;
        public uint TotalProcesses;
        public uint ActiveProcesses;
        public uint TotalTerminatedProcesses;
    }

    private sealed class SafeJobHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeJobHandle CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeJobHandle hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(SafeJobHandle hJob, int infoClass,
                                                         out JOBOBJECT_BASIC_ACCOUNTING_INFORMATION info, int length,
                                                         IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
