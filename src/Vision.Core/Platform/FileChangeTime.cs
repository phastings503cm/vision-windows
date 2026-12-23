using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Vision.Core;

// MARK: - When a file really changed
//
// A file's "last modified" is only what the program that made it says: Copy-Item, Move-Item and tools that unpack archives give
// a file the date of what it came from. NTFS also keeps the time of the last change of any kind, which no program sets in passing.

public static class FileChangeTime
{
    /// <summary>When the file at <paramref name="path"/> last changed in any way, or null where nobody keeps that (not Windows, or a
    /// drive without NTFS). Throws when the file can't be opened.</summary>
    public static DateTime? Utc(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return GetFileInformationByHandleEx(file, 0 /* FileBasicInfo */, out var info, Marshal.SizeOf<FILE_BASIC_INFO>()) && info.ChangeTime > 0
            ? DateTime.FromFileTimeUtc(info.ChangeTime) : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_BASIC_INFO
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle hFile, int infoClass, out FILE_BASIC_INFO info, int length);
}
