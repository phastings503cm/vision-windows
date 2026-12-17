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
                // The job is only for counting: a program that starts a child with CREATE_BREAKAWAY_FROM_JOB (as it may
                // when run outside Vision) must still be able to, so breaking away is allowed. Without this the start fails
                // with "access denied", which it never did before the command was put in a job.
                if (!job.IsInvalid) AllowBreakaway(job);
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

    /// <summary>Whether a program in the job may start a child outside it (CREATE_BREAKAWAY_FROM_JOB). False when there is
    /// no job.</summary>
    internal bool AllowsBreakaway =>
        _job is { IsInvalid: false, IsClosed: false } job && OperatingSystem.IsWindows()
        && QueryJobLimits(job, JobObjectExtendedLimitInformation, out var limits,
                          Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>(), IntPtr.Zero)
        && (limits.BasicLimitInformation.LimitFlags & JOB_OBJECT_LIMIT_BREAKAWAY_OK) != 0;

    private static void AllowBreakaway(SafeJobHandle job)
    {
        var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION { LimitFlags = JOB_OBJECT_LIMIT_BREAKAWAY_OK },
        };
        // A failure only costs the breakaway; the CPU accounting works either way.
        SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref limits, Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>());
    }

    // MARK: Native

    private const int JobObjectBasicAccountingInformation = 1;
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_BREAKAWAY_OK = 0x00000800;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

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

    [DllImport("kernel32.dll", EntryPoint = "QueryInformationJobObject", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryJobLimits(SafeJobHandle hJob, int infoClass, out JOBOBJECT_EXTENDED_LIMIT_INFORMATION info,
                                              int length, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeJobHandle hJob, int infoClass,
                                                       ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
