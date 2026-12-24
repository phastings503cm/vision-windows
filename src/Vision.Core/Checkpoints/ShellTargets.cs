using System.IO.Enumeration;

namespace Vision.Core;

// MARK: - The files a command line names, before it runs
//
// Git finds what a command changed only among the files it tracks or would track: not one it ignores (.env), and nothing at
// all outside a repository. For those the command line itself is read (ShellEdits), just before it runs, and the files it is
// about to delete, move or write over are kept as they are. What its text doesn't say can't be kept: a script's own work, a
// variable, `Get-ChildItem … | Remove-Item`, `find -delete`.
//
// A folder deleted, moved or copied over is kept file by file, up to a limit: a bigger one is left alone, as is one git ignores
// as a whole (build output, node_modules), which is never looked at. So is a move whose files don't all fit: with some of them
// put back, a project would lie in two folders. In a repository only the files git ignores one by one are looked for in a
// folder, since git knows the rest — if it is asked about the command at all, and unless the folder belongs to a repository of
// its own. What git ignores is read from the one listing made before the command (GitListing), however many folders it names.

/// <summary>A command line about to run: where, in which shell, and the tool that runs it.</summary>
/// <param name="Background">It keeps running after its call has answered: nobody can say when it is done, so git isn't asked
/// what changed meanwhile (that could as well be the person's own work) and only the files it names are kept, those of a folder
/// it names among them.</param>
public sealed record ShellCommandLine(string Text, string Folder, ShellKind Kind, string By, bool Background = false);

public static class ShellTargets
{
    /// <summary>Files kept for one command, and in one folder of it; more than that and the folder (or pattern) is left alone.</summary>
    public const int MaxFiles = 500;
    /// <summary>What the files of one folder or pattern may come to (a pattern's folders share it).</summary>
    public const long MaxBytes = 32L * 1024 * 1024;
    /// <summary>A longer command line is a script, not a line that names files.</summary>
    public const int MaxCommandLength = 20_000;

    /// <summary>What still fits.</summary>
    private sealed class Room(int files, long bytes)
    {
        public int Files { get; set; } = files;
        public long Bytes { get; set; } = bytes;
    }

    /// <summary>The full paths of the files <paramref name="command"/> evidently deletes, moves or writes, whether they are there or
    /// not (one that isn't is one it creates).</summary>
    /// <param name="git">What git says of the repository the command's workspace is in (null = it is in none, or git can't say). Asked
    /// for only when the command deletes a folder.</param>
    /// <param name="gitFindsTheRest">Git is asked again after the command, so what it lists by itself needn't be named.</param>
    public static IReadOnlyList<string> Of(ShellCommandLine command, Func<GitListing?>? git = null, bool gitFindsTheRest = true)
    {
        if (command.Text.Length > MaxCommandLength) return [];
        var files = new HashSet<string>(TurnRecorder.PathComparer);
        var transfers = new List<ShellTransfer>();
        try
        {
            foreach (var edit in ShellEdits.OnDisk(command.Text, command.Folder, command.Kind, transfers))
            {
                if (!Path.IsPathFullyQualified(edit.Path)) continue;
                var room = new Room(0, MaxBytes);
                foreach (var path in Matching(edit.Path))
                {
                    if (files.Count >= MaxFiles) return [.. files];
                    room.Files = MaxFiles - files.Count;
                    // (Something put into a folder, or a folder made: which file isn't said.)
                    var found = !Directory.Exists(path) ? [path] : edit.Operation == FileEditOperation.Deleted ? Inside(path, git?.Invoke(), gitFindsTheRest, room) : null;
                    if (found is not null) files.UnionWith(found);
                }
            }
            foreach (var (to, moved) in transfers)
            {
                if (moved is not null && files.Count + moved.Count <= MaxFiles) files.UnionWith(moved.Where(Path.IsPathFullyQualified));
                // (What the command then writes to there isn't one it creates: it may be all there is of a file it moved.)
                else files.RemoveWhere(file => IsIn(file, to) && !Path.Exists(file));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // A path that isn't one: what was found before it is kept, and the command runs all the same.
        }
        return [.. files];
    }

    /// <summary>A path, or what the <c>*</c> and <c>?</c> in its last part match (nothing when that is too much to keep).</summary>
    internal static IReadOnlyList<string> Matching(string? path)
    {
        if (path is null) return [];
        if (!path.AsSpan().ContainsAny('*', '?')) return [path];
        var folder = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(folder) || folder.AsSpan().ContainsAny('*', '?')) return [];
        return Listed(() => new DirectoryInfo(folder).EnumerateFileSystemInfos(Path.GetFileName(path), Look(recursive: false)), new Room(MaxFiles, MaxBytes)) ?? [];
    }

    /// <summary>Every file in a folder and the folders in it, or null when that is too much to keep (or the folder is a link:
    /// deleting it leaves what it points to).</summary>
    internal static IReadOnlyList<string>? FilesIn(string folder) => FilesIn(folder, new Room(MaxFiles, MaxBytes));

    private static IReadOnlyList<string>? FilesIn(string folder, Room room, GitListing? git = null) => Listed(() => Files(folder, git), room);

    /// <param name="git">Folders this ignores as a whole aren't looked into.</param>
    private static IEnumerable<FileSystemInfo> Files(string folder, GitListing? git) =>
        new DirectoryInfo(folder).LinkTarget is not null ? []
            : new FileSystemEnumerable<FileSystemInfo>(folder, (ref FileSystemEntry entry) => entry.ToFileSystemInfo(), Look(recursive: true))
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory,
                ShouldRecursePredicate = (ref FileSystemEntry entry) => git is null || !git.Ignores(entry.ToFullPath()),
            };

    private static IReadOnlyList<string>? Inside(string folder, GitListing? git, bool gitFindsTheRest, Room room)
    {
        if (git is null || !IsIn(folder, git.Root)) return FilesIn(folder, room);
        if (git.Ignores(folder)) return null;
        if (!gitFindsTheRest || InItsOwnRepository(folder, git.Root)) return FilesIn(folder, room, git);
        return Listed(() => git.IgnoredIn(folder).Select(path => new FileInfo(path)).Concat(git.RepositoriesIn(folder).SelectMany(r => Files(r, git))), room);
    }

    /// <summary>The folder is, or is in, a repository inside the one at <paramref name="root"/>, which knows nothing of its files.</summary>
    private static bool InItsOwnRepository(string folder, string root)
    {
        for (var at = Path.TrimEndingDirectorySeparator(folder); at is not null && at.Length > root.Length; at = Path.GetDirectoryName(at))
            if (Path.Exists(Path.Combine(at, ".git"))) return true;
        return false;
    }

    private static bool IsIn(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    /// <summary>Hidden files too; links aren't followed.</summary>
    private static EnumerationOptions Look(bool recursive) => new()
    {
        RecurseSubdirectories = recursive, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint, MatchType = MatchType.Win32,
    };

    /// <summary>The full paths, or null when there are too many or they come to too much for <paramref name="room"/> (a file too large
    /// to keep takes none); what they come to is taken from it.</summary>
    private static List<string>? Listed(Func<IEnumerable<FileSystemInfo>> list, Room room)
    {
        try
        {
            var found = new List<string>();
            long bytes = 0;
            foreach (var entry in list())
            {
                found.Add(entry.FullName);
                if (entry is FileInfo { Exists: true, Length: <= CheckpointStore.MaxFileBytes } file) bytes += file.Length;
                if (found.Count > room.Files || bytes > room.Bytes) return null;
            }
            room.Bytes -= bytes;
            return found;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
