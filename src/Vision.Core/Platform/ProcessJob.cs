using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Vision.Core;

// MARK: - Everything a command started, in one place
//
// Stopping a command (Stop on git, process_stop, a run_shell_command cancelled or out of time) has to end what it started
// too. Vision for macOS sends the stop's signals to the process group or session the command leads, and keeps at it after
// the command itself has gone: a child that ignored the first signal, or one that was being started as it landed, is still in
// that group, and the group is what decides that a stop is done (ChildProcess.swift, PTY.signalSession).
//
// Windows has no process groups to signal. Walking the tree by parent ids (Process.Kill(entireProcessTree)) misses a process
// whose parent has already exited (cmd's `start`, a script that launches something and returns), can't start at all once the
// command itself has gone, and races a child being created as it walks. A job object has none of these gaps: every process
// a member creates is a member from the moment it exists, wherever its parent is by then, and the job ends all of them at
// once. A program that leaves the job on purpose (CREATE_BREAKAWAY_FROM_JOB, as a daemon starts a session of its own on the
// Mac) is let go, as the Mac leaves a daemon alone.

/// <summary>A job object holding a program and every process it starts, so that a stop can end all of it, even what outlived
/// the program. Nothing happens to the processes until <see cref="End"/>: closing the job leaves them running, so a command
/// that finishes normally leaves what it meant to leave (a credential helper, a server started on purpose). Windows only;
/// <see cref="Create"/> gives null elsewhere.</summary>
public sealed class ProcessJob : IDisposable
{
    /// <summary>How long a stop keeps ending what is left in the job before it lets go of it (a process being torn down still
    /// counts until it has gone). The Mac gives a command that won't die five seconds too.</summary>
    internal static readonly TimeSpan Settle = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SettleStep = TimeSpan.FromMilliseconds(100);

    private readonly SafeJobHandle _handle;
    private readonly Lock _gate = new();
    /// <summary>A process was put in the job.</summary>
    private bool _holds;
    /// <summary>A stop is under way (<see cref="EndAndRelease"/>): it lets go of the job once it is done.</summary>
    private bool _finishing;
    private bool _disposed;

    private ProcessJob(SafeJobHandle handle) => _handle = handle;

    /// <summary>An empty job, or null when there can't be one (not Windows, or the system refused). Its programs may still
    /// start a child outside it with CREATE_BREAKAWAY_FROM_JOB, as they can when run outside Vision; without this such a
    /// start fails with "access denied".</summary>
    public static ProcessJob? Create()
    {
        if (!OperatingSystem.IsWindows()) return null;
        SafeJobHandle? handle = null;
        try
        {
            handle = CreateJobObjectW(IntPtr.Zero, null);
            if (handle.IsInvalid)
            {
                handle.Dispose();
                return null;
            }
            // A failure only costs the breakaway; holding and ending work either way.
            SetLimits(handle, JOB_OBJECT_LIMIT_BREAKAWAY_OK, 0);
            return new ProcessJob(handle);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            handle?.Dispose();
            return null;
        }
    }

    /// <summary>A job holding <paramref name="process"/>, which has just been started, or null when it can't be put in one.
    /// What it starts from now on is in the job too. (A child it started before this call is not; the caller's tree walk
    /// still reaches that one while the program is there to start from.)</summary>
    public static ProcessJob? Adopt(Process process)
    {
        var job = Create();
        if (job is null) return null;
        try
        {
            if (job.Assign(process.Handle)) return job;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Gone already, or never started.
        }
        job.Dispose();
        return null;
    }

    /// <summary>Puts the process behind <paramref name="process"/> (a handle with PROCESS_SET_QUOTA and PROCESS_TERMINATE)
    /// in the job. False when it can't be.</summary>
    public bool Assign(IntPtr process)
    {
        if (process == IntPtr.Zero) return false;
        lock (_gate)
        {
            if (_disposed) return false;
            if (!AssignProcessToJobObject(_handle, process)) return false;
            _holds = true;
            return true;
        }
    }

    /// <summary>Whether a process was put in the job (and it hasn't been let go of).</summary>
    public bool Holds
    {
        get
        {
            lock (_gate) return _holds && !_disposed;
        }
    }

    /// <summary>How many processes are in the job now, or -1 when that can't be read.</summary>
    public int ActiveProcesses => Accounting() is { } info ? (int)info.ActiveProcesses : -1;

    /// <summary>User plus kernel time used by every process that was ever in the job, or null when it can't be read.</summary>
    public TimeSpan? CpuTime() => Accounting() is { } info ? TimeSpan.FromTicks(info.TotalUserTime + info.TotalKernelTime) : null;

    /// <summary>Whether a program in the job may start a child outside it (CREATE_BREAKAWAY_FROM_JOB).</summary>
    internal bool AllowsBreakaway
    {
        get
        {
            lock (_gate)
            {
                if (_disposed || !OperatingSystem.IsWindows()) return false;
                return QueryJobLimits(_handle, JobObjectExtendedLimitInformation, out var limits,
                                      Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>(), IntPtr.Zero)
                       && (limits.BasicLimitInformation.LimitFlags & JOB_OBJECT_LIMIT_BREAKAWAY_OK) != 0;
            }
        }
    }

    /// <summary>Ends every process in the job now. The job is sealed first: from then on no process in it can start another,
    /// in the job or out of it, so a child being created as the stop lands can't outlive it. False when the job never held
    /// anything (or was let go of): the caller has only its tree walk.</summary>
    public bool End()
    {
        lock (_gate)
        {
            if (_disposed || !_holds) return false;
            // A failure here leaves the termination to do it alone, which it still does for everything in the job now.
            SetLimits(_handle, JOB_OBJECT_LIMIT_ACTIVE_PROCESS | JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE, 1);
            TerminateJobObject(_handle, unchecked((uint)-1));
            return true;
        }
    }

    /// <summary>Ends every process in the job now (<see cref="End"/>), and again for as long as anything is still in it, up
    /// to <see cref="Settle"/>, then lets go of the job (which ends whatever is left). Returns at once; true when the job held
    /// the program, false when it never held anything (it is let go of at once, and the caller has only its tree walk).
    /// <see cref="Dispose"/> after this leaves the letting go to the stop.</summary>
    public bool EndAndRelease()
    {
        bool started;
        lock (_gate)
        {
            if (_disposed) return false;
            if (!_holds)
            {
                DisposeLocked();
                return false;
            }
            // Asked again while under way (a force stop after a polite one): ending once more now costs nothing.
            started = !_finishing;
            _finishing = true;
        }
        End();
        if (started) _ = Task.Run(FinishAsync);
        return true;
    }

    private async Task FinishAsync()
    {
        var clock = Stopwatch.StartNew();
        try
        {
            while (clock.Elapsed < Settle)
            {
                await Task.Delay(SettleStep).ConfigureAwait(false);
                if (ActiveProcesses <= 0) break;
                // Something is still in the job: one being torn down, or (had the seal failed) one created as the first end
                // landed. Ending it again is harmless either way.
                End();
            }
        }
        finally
        {
            lock (_gate) DisposeLocked();
        }
    }

    /// <summary>Lets go of the job; its processes keep running. During a stop (<see cref="EndAndRelease"/>) the stop does this
    /// itself once it is done.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_finishing) return;
            DisposeLocked();
        }
    }

    private void DisposeLocked()
    {
        if (_disposed) return;
        _disposed = true;
        _handle.Dispose();
    }

    private JOBOBJECT_BASIC_ACCOUNTING_INFORMATION? Accounting()
    {
        lock (_gate)
        {
            if (_disposed || !OperatingSystem.IsWindows()) return null;
            return QueryInformationJobObject(_handle, JobObjectBasicAccountingInformation, out var info,
                                             Marshal.SizeOf<JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>(), IntPtr.Zero)
                ? info
                : null;
        }
    }

    private static void SetLimits(SafeJobHandle job, uint flags, uint activeProcessLimit)
    {
        var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = flags,
                ActiveProcessLimit = activeProcessLimit,
            },
        };
        SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref limits, Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>());
    }

    // MARK: Native

    private const int JobObjectBasicAccountingInformation = 1;
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_ACTIVE_PROCESS = 0x00000008;
    private const uint JOB_OBJECT_LIMIT_BREAKAWAY_OK = 0x00000800;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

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
    private static extern bool TerminateJobObject(SafeJobHandle hJob, uint uExitCode);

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
