using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Vision.Core;

// MARK: - The pictures and clips of a chat's work, on disk
//
// A chat shows its work after each turn, so these add up in a way that attachments never did. They are kept in the chat's own folder
// (%APPDATA%\Vision\attachments\<chat>\), so they go when the chat is deleted: its pictures under images\ as before, its clips under
// clips\. Every clip the agent recorded is kept in takes\ in there as well, also the tries nobody looked at again. A take that goes on a
// card is kept with the cards too, under a second name for the same file (a hard link), so the oldest takes can be cleared out when
// they fill more than RoomForTakes. (Vision for macOS keeps the same under attachments/work/<chat>/: WorkFiles.swift, 0.26.)

/// <summary>Where record_video keeps the clips it makes in one chat (its takes), by content: the same clip is kept once.</summary>
public sealed class ClipStore(string folder)
{
    public string Folder { get; } = folder;

    /// <summary>Keep a video file (too large to hold in memory): moved here when <paramref name="moving"/>, copied otherwise. Named by its
    /// content like everything else, so the same clip is kept once. Null when it can't be read or the disk refuses. Reads the whole file,
    /// so not for the UI thread.</summary>
    public RecordedClip? Keep(string file, string name, double seconds, bool isWorkFile = false, bool moving = false)
    {
        if (Digest(file) is not { } digest) return null;
        var kept = Path.Combine(Folder, $"{digest}-{AttachmentStore.SafeFileName(name)}");
        try
        {
            if (File.Exists(kept))
            {
                if (moving) TryDelete(file);
            }
            else
            {
                Directory.CreateDirectory(Folder);
                // By way of another name: half a file must never be taken for the whole one.
                var partial = Path.Combine(Folder, $".{Guid.NewGuid():N}");
                try
                {
                    if (moving) File.Move(file, partial);
                    else File.Copy(file, partial);
                    // (Dated by when it was kept, not by when it was made: old copies are cleared out by age.)
                    File.SetLastWriteTimeUtc(partial, DateTime.UtcNow);
                    File.Move(partial, kept, overwrite: false);
                }
                catch (IOException) when (File.Exists(kept))
                {
                    // Kept meanwhile by another call with the same clip.
                }
                finally
                {
                    TryDelete(partial);
                }
            }
            return new RecordedClip(name, kept, seconds, isWorkFile, new FileInfo(kept).Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The first 16 hex digits of a file's SHA-256, read a piece at a time.</summary>
    internal static string? Digest(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20);
            return Convert.ToHexStringLower(SHA256.HashData(stream))[..16];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

public sealed class WorkFiles(string attachmentsRoot)
{
    /// <summary>The app's attachments folder, which holds one folder per chat.</summary>
    public string Root { get; } = attachmentsRoot;

    public const string TakesName = "takes";
    public const string ClipsName = "clips";
    /// <summary>The most the takes of all chats may fill, in bytes.</summary>
    public const long RoomForTakes = 2L << 30;

    /// <summary>The chat's own folder (the one its AttachmentStore keeps).</summary>
    public string FolderOf(string chat) => AttachmentStore.ForChat(chat, Root).Directory;

    /// <summary>Where record_video keeps the clips it makes in the chat.</summary>
    public ClipStore TakesOf(string chat) => new(Path.Combine(FolderOf(chat), TakesName));

    /// <summary>Whether a folder is a chat's takes (which a backup leaves out: they can be gigabytes, and the ones on a card are kept
    /// beside them).</summary>
    public static bool IsTakes(string folder)
    {
        var name = Path.GetFileName(folder.TrimEnd('\\', '/'));
        var chat = Path.GetDirectoryName(folder.TrimEnd('\\', '/'));
        var root = chat is null ? null : Path.GetDirectoryName(chat);
        return name == TakesName && root is not null && Path.GetFileName(root) == "attachments";
    }

    /// <summary>A take that goes on a card of the chat: kept with the cards from now on, under clips\. Its path relative to the chat's
    /// folder ("clips/…", forward slashes), or null when the disk refuses it a second name and a copy as well. A clip that is somewhere
    /// else (a video the work made, kept in the takes like the others) is put there the same way.</summary>
    public string? PutOnCard(string clip, string chat)
    {
        var folder = Path.Combine(FolderOf(chat), ClipsName);
        var name = Path.GetFileName(clip);
        var place = Path.Combine(folder, name);
        try
        {
            if (!File.Exists(place))
            {
                Directory.CreateDirectory(folder);
                if (!HardLink(clip, place))
                {
                    // (A disk that knows no second names: a copy, then.)
                    var partial = place + $".{Guid.NewGuid():N}.tmp";
                    try
                    {
                        File.Copy(clip, partial);
                        File.Move(partial, place, overwrite: false);
                    }
                    catch (IOException) when (File.Exists(place))
                    {
                        // Put there meanwhile.
                    }
                    finally
                    {
                        ClipStore.TryDelete(partial);
                    }
                }
            }
            return $"{ClipsName}/{name}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The absolute path a card's clip names inside the chat's clips folder, without looking whether it is there; null when it
    /// would point anywhere else.</summary>
    public string? ClipPath(string chat, string relative)
    {
        try
        {
            var directory = FolderOf(chat);
            var root = Path.GetFullPath(Path.Combine(directory, ClipsName));
            var path = Path.GetFullPath(Path.Combine(directory, relative.Replace('/', Path.DirectorySeparatorChar)));
            return path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? path : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>Clear out the oldest takes, of any chat, until the rest fits. (A take on a card has its second name in clips\, which
    /// stays.) Reads the disk, so not for the UI thread.</summary>
    public void TrimTakes(long room = RoomForTakes)
    {
        var takes = new List<FileInfo>();
        try
        {
            if (!Directory.Exists(Root)) return;
            foreach (var chat in new DirectoryInfo(Root).EnumerateDirectories())
            {
                var folder = new DirectoryInfo(Path.Combine(chat.FullName, TakesName));
                if (!folder.Exists) continue;
                takes.AddRange(folder.EnumerateFiles().Where(f => !f.Name.StartsWith('.')));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var filled = takes.Sum(t => t.Length);
        foreach (var take in takes.OrderBy(t => t.LastWriteTimeUtc))
        {
            if (filled <= room) return;
            ClipStore.TryDelete(take.FullName);
            filled -= take.Length;
        }
    }

    private static bool HardLink(string existing, string link)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            return CreateHardLinkW(link, existing, IntPtr.Zero);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);
}
