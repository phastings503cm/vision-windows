using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace Vision.Core.Tests.Soak;

// MARK: - What the soak measures about its own process
//
// The Windows counterparts of Vision for macOS's ProcessProbe (SoakProbes.swift), reported under the Mac's names so the two
// reports line up: "mem" is private bytes (the Mac: phys_footprint), "fds" is the handle count, "ptys" is the console hosts
// (conhost.exe or OpenConsole.exe) this process started — each ConPTY has one, as each Mac pty has a master descriptor — and
// "zombies" is always 0 (Windows has none). New on Windows: the working set, the managed heap (a .NET leak told apart from a
// native one) and GDI and USER objects. Off Windows (the core tests on Linux and macOS) what .NET itself gives is used, and the
// Windows-only numbers are 0.
//
// Every read is cheap (no NtQuerySystemInformation per field) but the Toolhelp snapshot and the folder walk are not free:
// the soak takes them off the UI thread.

/// <summary>One reading of the process (see <see cref="ProcessProbe.Take"/>).</summary>
/// <param name="MemoryMB">Private bytes (Task Manager's "Commit size").</param>
/// <param name="Children">Direct child processes still running.</param>
/// <param name="Consoles">Of those, console hosts: one per pseudo console still open.</param>
/// <param name="IoBytesWritten">Every byte written through Windows I/O so far: files, pipes, consoles — not only the disk.</param>
public sealed record ProbeReading(double MemoryMB, double WorkingSetMB, double ManagedMB, int Handles, int Threads, int Children,
                                  int Consoles, long IoBytesWritten, double CpuSeconds, int GdiObjects, int UserObjects);

/// <summary>Process-level measurements for the soak (see the file comment).</summary>
public static class ProcessProbe
{
    private const double MB = 1_048_576;

    /// <summary>Everything at once (one Toolhelp snapshot for the children and the thread count).</summary>
    public static ProbeReading Take()
    {
        var (children, consoles, threads) = Family();
        return new ProbeReading(MemoryMB(), WorkingSetMB(), ManagedMB(), Handles(), threads, children, consoles, IoBytesWritten(),
                                CpuSeconds(), GuiObjects(GdiObjectsFlag), GuiObjects(UserObjectsFlag));
    }

    /// <summary>Private bytes, in MB.</summary>
    public static double MemoryMB()
    {
        if (OperatingSystem.IsWindows() && Memory() is { } counters) return counters.PrivateUsage / MB;
        using var process = Process.GetCurrentProcess();
        return (process.PrivateMemorySize64 > 0 ? process.PrivateMemorySize64 : process.WorkingSet64) / MB;
    }

    /// <summary>The working set, in MB.</summary>
    public static double WorkingSetMB()
    {
        if (OperatingSystem.IsWindows() && Memory() is { } counters) return counters.WorkingSetSize / MB;
        using var process = Process.GetCurrentProcess();
        return process.WorkingSet64 / MB;
    }

    /// <summary>The managed heap, in MB.</summary>
    public static double ManagedMB() => GC.GetTotalMemory(false) / MB;

    /// <summary>Open handles (the Mac: file descriptors).</summary>
    public static int Handles()
    {
        if (OperatingSystem.IsWindows()) return GetProcessHandleCount(GetCurrentProcess(), out var count) ? (int)count : -1;
        using var process = Process.GetCurrentProcess();
        return process.HandleCount;
    }

    /// <summary>Threads of this process.</summary>
    public static int Threads()
    {
        if (OperatingSystem.IsWindows()) return Family().Threads;
        using var process = Process.GetCurrentProcess();
        return process.Threads.Count;
    }

    /// <summary>Direct child processes, and how many of them are console hosts.</summary>
    public static (int Total, int Consoles) Children()
    {
        var (children, consoles, _) = Family();
        return (children, consoles);
    }

    /// <summary>Every byte this process has written through Windows I/O (files, pipes, consoles). Off Windows: what the disk was
    /// written on Linux, 0 elsewhere.</summary>
    public static long IoBytesWritten()
    {
        if (OperatingSystem.IsWindows()) return GetProcessIoCounters(GetCurrentProcess(), out var io) ? (long)io.WriteTransferCount : 0;
        try
        {
            if (!File.Exists("/proc/self/io")) return 0;
            foreach (var line in File.ReadLines("/proc/self/io"))
            {
                if (line.StartsWith("write_bytes:", StringComparison.Ordinal)
                    && long.TryParse(line["write_bytes:".Length..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var bytes))
                    return bytes;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        return 0;
    }

    /// <summary>User and kernel CPU seconds so far.</summary>
    public static double CpuSeconds()
    {
        using var process = Process.GetCurrentProcess();
        return process.TotalProcessorTime.TotalSeconds;
    }

    /// <summary>Bytes under a folder (the chat logs); 0 for one that isn't there.</summary>
    public static long FolderBytes(string folder)
    {
        long total = 0;
        try
        {
            if (!Directory.Exists(folder)) return 0;
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                try
                {
                    total += file.Length;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // Deleted while it was counted.
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // What could be counted.
        }
        return total;
    }

    // MARK: Children

    /// <summary>The children still running, the console hosts among them, and this process's thread count. Windows: one Toolhelp
    /// snapshot; a process whose parent id is ours but that started before we did is a child of an earlier process that had our
    /// id, not ours. Linux: /proc. Elsewhere: none known.</summary>
    private static (int Children, int Consoles, int Threads) Family()
    {
        if (OperatingSystem.IsWindows()) return WindowsFamily();
        using var process = Process.GetCurrentProcess();
        var threads = process.Threads.Count;
        return (OperatingSystem.IsLinux() ? LinuxChildren() : 0, 0, threads);
    }

    private static (int Children, int Consoles, int Threads) WindowsFamily()
    {
        var self = (uint)Environment.ProcessId;
        var started = SelfStarted();
        var children = 0;
        var consoles = 0;
        var threads = 0;
        var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1)) return (-1, -1, -1);
        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            if (!Process32First(snapshot, ref entry)) return (-1, -1, -1);
            do
            {
                if (entry.ProcessId == self) threads = (int)entry.Threads;
                if (entry.ParentProcessId != self || entry.ProcessId == self) continue;
                if (StartedBefore(entry.ProcessId, started)) continue;
                children++;
                if (entry.ExeFile.Equals("conhost.exe", StringComparison.OrdinalIgnoreCase)
                    || entry.ExeFile.Equals("OpenConsole.exe", StringComparison.OrdinalIgnoreCase))
                    consoles++;
            }
            while (Process32Next(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return (children, consoles, threads);
    }

    private static long SelfStarted() => GetProcessTimes(GetCurrentProcess(), out var created, out _, out _, out _) ? created : 0;

    /// <summary>Whether the process started before <paramref name="self"/> (FILETIME ticks); false when it can't be asked.</summary>
    private static bool StartedBefore(uint processId, long self)
    {
        var handle = OpenProcess(QueryLimitedInformation, false, processId);
        if (handle == IntPtr.Zero) return false;
        try
        {
            return GetProcessTimes(handle, out var created, out _, out _, out _) && self > 0 && created < self;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static int LinuxChildren()
    {
        var self = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        var count = 0;
        try
        {
            foreach (var folder in Directory.EnumerateDirectories("/proc"))
            {
                try
                {
                    // /proc/<pid>/stat: "pid (name) state ppid …" — the name may hold spaces and parentheses.
                    var stat = File.ReadAllText(Path.Combine(folder, "stat"));
                    var fields = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (fields.Length > 1 && fields[1] == self && fields[0] != "Z") count++;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // Gone, or not ours to read.
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        return count;
    }

    // MARK: Native

    private const uint SnapProcess = 0x2;
    private const uint QueryLimitedInformation = 0x1000;
    private const uint GdiObjectsFlag = 0;
    private const uint UserObjectsFlag = 1;

    private static ProcessMemoryCounters? Memory()
    {
        var counters = new ProcessMemoryCounters { Size = (uint)Marshal.SizeOf<ProcessMemoryCounters>() };
        return GetProcessMemoryInfo(GetCurrentProcess(), ref counters, counters.Size) ? counters : null;
    }

    private static int GuiObjects(uint flag)
    {
        if (!OperatingSystem.IsWindows()) return 0;
        try
        {
            return (int)GetGuiResources(GetCurrentProcess(), flag);
        }
        catch (DllNotFoundException)
        {
            return 0;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCounters
    {
        public uint Size;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
        public nuint PrivateUsage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessHandleCount(IntPtr process, out uint count);

    [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessMemoryInfo(IntPtr process, ref ProcessMemoryCounters counters, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr process, uint flags);
}
