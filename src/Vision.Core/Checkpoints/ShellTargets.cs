namespace Vision.Core;

// MARK: - The files a command line names, before it runs
//
// Git finds what a command changed only among the files it tracks or would track: not one it ignores (.env), and nothing at
// all outside a repository. For those the command line itself is read (ShellEdits), just before it runs, and the files it is
// about to delete, move or write over are kept as they are. What its text doesn't say can't be kept: a script's own work, a
// variable, `Get-ChildItem … | Remove-Item`, `find -delete`.
//
// A folder deleted, moved or copied over is kept file by file, up to a limit: a bigger one is left alone, as is one git ignores
// as a whole (build output, node_modules), which is never looked at. In a repository only the files git ignores one by one are
// looked for in a folder, since git knows the rest.

/// <summary>A command line about to run: where, in which shell, and the tool that runs it.</summary>
/// <param name="Background">It keeps running after its call has answered: nobody can say when it is done, so git isn't asked
/// what changed meanwhile (that could as well be the person's own work) and only the files it names are kept.</param>
public sealed record ShellCommandLine(string Text, string Folder, ShellKind Kind, string By, bool Background = false);

public static class ShellTargets
{
    /// <summary>Files kept for one command, and in one folder of it; more than that and the folder (or pattern) is left alone.</summary>
    public const int MaxFiles = 500;
    /// <summary>What the files of one folder or pattern may come to.</summary>
    public const long MaxBytes = 32L * 1024 * 1024;
    /// <summary>A longer command line is a script, not a line that names files.</summary>
    public const int MaxCommandLength = 20_000;

    /// <summary>The full paths of the files <paramref name="command"/> evidently deletes, moves or writes, whether they are there or
    /// not (one that isn't is one it creates). <paramref name="repoRoot"/>: the repository the command's workspace is in.</summary>
    public static IReadOnlyList<string> Of(ShellCommandLine command, string? repoRoot = null)
    {
        if (command.Text.Length > MaxCommandLength) return [];
        var files = new HashSet<string>(TurnRecorder.PathComparer);
        try
        {
            foreach (var edit in ShellEdits.OnDisk(command.Text, command.Folder, command.Kind))
            {
                if (!Path.IsPathFullyQualified(edit.Path)) continue;
                foreach (var path in Matching(edit.Path))
                {
                    // (Something put into a folder, or a folder made: which file isn't said.)
                    var found = !Directory.Exists(path) ? [path] : edit.Operation == FileEditOperation.Deleted ? Inside(path, repoRoot) : null;
                    if (found is null || files.Count + found.Count > MaxFiles) continue;
                    files.UnionWith(found);
                }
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
        return Listed(() => new DirectoryInfo(folder).EnumerateFileSystemInfos(Path.GetFileName(path), Look(recursive: false))) ?? [];
    }

    /// <summary>Every file in a folder and the folders in it, or null when that is too much to keep (or the folder is a link:
    /// deleting it leaves what it points to).</summary>
    internal static IReadOnlyList<string>? FilesIn(string folder) =>
        Listed(() => new DirectoryInfo(folder) is { LinkTarget: null } real ? real.EnumerateFiles("*", Look(recursive: true)) : []);

    private static IReadOnlyList<string>? Inside(string folder, string? repoRoot)
    {
        if (repoRoot is null || !IsIn(folder, repoRoot)) return FilesIn(folder);
        if (GitFiles.IsIgnored(repoRoot, folder)) return null;
        return GitFiles.IgnoredFiles(repoRoot, folder) is { } ignored ? Listed(() => ignored.Select(path => new FileInfo(path))) : FilesIn(folder);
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

    /// <summary>The full paths, or null when there are too many or they come to too much (a file too large to keep takes no room).</summary>
    private static List<string>? Listed(Func<IEnumerable<FileSystemInfo>> list)
    {
        try
        {
            var found = new List<string>();
            long bytes = 0;
            foreach (var entry in list())
            {
                found.Add(entry.FullName);
                if (entry is FileInfo { Exists: true, Length: <= CheckpointStore.MaxFileBytes } file) bytes += file.Length;
                if (found.Count > MaxFiles || bytes > MaxBytes) return null;
            }
            return found;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
