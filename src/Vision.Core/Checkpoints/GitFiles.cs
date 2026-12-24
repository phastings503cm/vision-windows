using System.Diagnostics;
using System.Text;

namespace Vision.Core;

// MARK: - What a shell command changed, through git
//
// A shell command doesn't say what it changes, so that is found through git when the project is a repository: before it runs,
// every file `git status` lists (changed, and new files git doesn't ignore) is kept as it is; after it, every file listed
// before or after whose content moved is one it changed, and its content before the command is what was kept, else — for a
// file that was clean — the copy in the commit that was checked out then (GitChanges.swift on macOS asks the index, which the
// command may have changed), written out as git would have before the command and only when that is as long as the file was,
// else nothing (the command created it). A command that checks out another commit first (`git pull && npm install`) began with
// what that one brought in (GitMove). Being listed only afterwards doesn't make a file new, nor changed: the command may have
// taken it out of the index (`git rm --cached`), or changed what git ignores or how it compares files, or removed a repository
// inside this one, so what git left out before is noted too (GitListing), and a file nobody wrote to counts as untouched: one that
// still looks as git's index from before the command says (Touched). Git says nothing of what ignored files hold, nor outside a
// repository: there only the files the command line itself names are kept (ShellTargets).

/// <summary>What is known of the files a tool may be about to change, as they were before it ran.</summary>
public sealed class ShellSnapshot
{
    /// <summary>The repository git is asked about again afterwards; null = none, and only <see cref="Named"/> counts.</summary>
    public string? RepoRoot => Git?.Root;
    /// <summary>What git said of that repository before the command.</summary>
    public GitListing? Git { get; init; }
    /// <summary>The repository it runs in, also when git isn't asked what it changed (it goes on in the background).</summary>
    public string? Within { get; init; }
    /// <summary>The commit checked out before the command (null = none yet).</summary>
    public string? Head { get; init; }
    /// <summary>How git wrote files out before the turn's commands (null = git couldn't say).</summary>
    public GitConversion? Conversion { get; init; }
    /// <summary>Git's index as it was before the command: what each file it had checked looked like (<see cref="GitFiles.Touched"/>).
    /// Null when it couldn't be read.</summary>
    public GitIndex? Index { get; init; }
    /// <summary>When git began to be asked: what is written from then on may be missing here, though the command hasn't begun.</summary>
    public DateTime TakenAtUtc { get; init; } = DateTime.UtcNow;
    /// <summary>Full path → what was there before the command, for files git listed as changed (and those that links among them lead to).</summary>
    public IReadOnlyDictionary<string, HeldFile> Dirty { get; init; } = new Dictionary<string, HeldFile>();
    /// <summary>Full path → what was there, for the files the call itself names (and those that links among them lead to).</summary>
    public IReadOnlyDictionary<string, HeldFile> Named { get; init; } = new Dictionary<string, HeldFile>();
    /// <summary>Those of <see cref="Named"/> that could be read: once the call is done, whether it changed them is known.</summary>
    public IReadOnlyList<string> Looked => Named.Where(n => !n.Value.IsUnknown).Select(n => n.Key).ToList();
    /// <summary>The tool whose call this is.</summary>
    public string By { get; init; } = "";
}

/// <summary>A file as it was: its content's hash (null = there was no file) and why the content wasn't kept (null = it was).</summary>
public sealed record HeldFile(string? Hash, string? Skipped)
{
    /// <summary>It was there but couldn't be read (another program had it open): whether it changed since can't be told.</summary>
    public bool IsUnknown => Hash is null && Skipped is not null;
    /// <summary>When it was looked at.</summary>
    public DateTimeOffset At { get; } = DateTimeOffset.Now;
    /// <summary>It was a symbolic link: where it led, as the link says it. The content is that of the file there.</summary>
    public string? Link { get; init; }
}

/// <summary>What `git status` said of a repository at one moment: with the files of the commit checked out, all that was there.
/// Full paths throughout.</summary>
public sealed class GitListing
{
    private readonly List<string> _ignored = [];
    private readonly HashSet<string> _ignoredFolders = new(TurnRecorder.PathComparer);
    private readonly HashSet<string> _repositories = new(TurnRecorder.PathComparer);
    private bool _sorted;

    public GitListing(string root, IEnumerable<(string Status, string Path)> entries)
    {
        Root = root;
        var changed = new HashSet<string>(TurnRecorder.PathComparer);
        foreach (var (status, relative) in entries)
        {
            if (GitFiles.Full(root, relative.TrimEnd('/')) is not { } full) continue;
            var folder = relative.EndsWith('/');
            if (status == "!!")
            {
                if (folder) _ignoredFolders.Add(full);
                else _ignored.Add(full);
            }
            // (A repository inside this one: git names it, never its files.)
            else if (folder || Directory.Exists(full)) _repositories.Add(full);
            else changed.Add(full);
        }
        Changed = [.. changed];
    }

    public string Root { get; }
    /// <summary>The files git lists: changed ones, and new ones it doesn't ignore.</summary>
    public IReadOnlyList<string> Changed { get; }

    /// <summary>Whether git ignores the folder as a whole (build output, node_modules), or one it is in.</summary>
    public bool Ignores(string folder) => IsIn(_ignoredFolders, folder);

    /// <summary>Whether git kept quiet about a file: ignored, or in a folder it doesn't look into. It may have been there.</summary>
    public bool LeftOut(string file) => Ignored.BinarySearch(file, TurnRecorder.PathComparer) >= 0 || IsIn(_ignoredFolders, file) || IsIn(_repositories, file);

    /// <summary>The files in a folder that git ignores one by one (.env, *.local) — not those of a folder it ignores as a whole.</summary>
    public IEnumerable<string> IgnoredIn(string folder)
    {
        var start = Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var at = Ignored.BinarySearch(start, TurnRecorder.PathComparer);
        for (at = at < 0 ? ~at : at; at < _ignored.Count && _ignored[at].StartsWith(start, comparison); at++) yield return _ignored[at];
    }

    /// <summary>The repositories somewhere in a folder: git says nothing of their files either.</summary>
    public IEnumerable<string> RepositoriesIn(string folder)
    {
        var start = Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return _repositories.Where(r => r.StartsWith(start, comparison));
    }

    /// <summary>In order, which is seldom needed.</summary>
    private List<string> Ignored
    {
        get
        {
            if (!_sorted) _ignored.Sort(TurnRecorder.PathComparer);
            _sorted = true;
            return _ignored;
        }
    }

    private bool IsIn(HashSet<string> folders, string path)
    {
        if (folders.Count == 0) return false;
        for (var at = path; at is not null && at.Length > Root.Length; at = Path.GetDirectoryName(at))
            if (folders.Contains(at)) return true;
        return false;
    }
}

/// <summary>Git's index at one moment.</summary>
/// <param name="WrittenUtc">The index file's own date. A file from the same second (any of a fresh checkout) may have changed since
/// and look no different, so git compares what it holds.</param>
public sealed record GitIndex(byte[] Bytes, DateTime WrittenUtc);

/// <summary>How git turns what it has into files, apart from the .gitattributes files: its settings for line endings and for filters
/// such as LFS, as options that make them hold for one git command (<c>-c name=value</c>). Whether only some folders are checked out
/// is among them: a file git was told not to look at counts all the same once it is there, but only in such a repository
/// (<see cref="GitFiles.Touched"/>).</summary>
/// <param name="Links">It makes symbolic links; without the right to, on Windows, it writes a file that says where the link leads.</param>
/// <param name="AttributeSource">It can take the .gitattributes files of a commit instead of those on disk (2.41 and later).</param>
public sealed record GitConversion(IReadOnlyList<string> Options, bool Links = true, bool AttributeSource = true);

/// <summary>Where a command took HEAD by more than commits of its own: a checkout, a pull, a rebase, a reset.</summary>
/// <param name="Commit">The commit the last such step left checked out.</param>
/// <param name="Files">The files that aren't the same in it as in the commit from before the command.</param>
/// <param name="Written">Git wrote them out, so what the command did to them after that it did to this commit's. A reset may as well
/// have left them as they were, and a rebase that stopped on a conflict was changing them itself (then <paramref name="Files"/> are
/// only those that still aren't the same in the commit checked out now).</param>
public sealed record GitMove(string Commit, IReadOnlySet<string> Files, bool Written);

/// <summary>The files of one commit by their full paths, each with the name its content has in git. They are compared and read as git
/// wrote them out before the command: by the commit's own .gitattributes and by the settings of then. The command may have changed
/// both, or deleted a folder with its .gitattributes in it, and what git makes of the commit now is another text (LF for CRLF) or none
/// at all (an LFS pointer).</summary>
public sealed class GitCommit
{
    private readonly Dictionary<string, (string Relative, string Blob, bool IsLink)> _files = new(TurnRecorder.PathComparer);
    private readonly HashSet<string> _submodules = new(TurnRecorder.PathComparer);
    private readonly string _root;
    /// <summary>What makes git compare and write files as before the command; null when that isn't known.</summary>
    private readonly IReadOnlyList<string>? _asThen;
    /// <summary>It goes by the commit's own .gitattributes, whatever is on disk.</summary>
    private readonly bool _attributesAsThen;
    private readonly Lazy<IReadOnlyDictionary<string, uint>?> _sizes;
    private readonly IReadOnlySet<string>? _broughtIn;

    /// <param name="tree">`git ls-tree -r -z`: "mode type name\tpath\0" for each.</param>
    /// <param name="sizes">How long the files were before the command (<see cref="GitFiles.Sizes"/>); asked for only when it matters.</param>
    /// <param name="broughtIn">The files the command itself had git write out from this commit.</param>
    public GitCommit(string root, string tree, string? commit = null, GitConversion? conversion = null, Func<IReadOnlyDictionary<string, uint>?>? sizes = null,
                     IReadOnlySet<string>? broughtIn = null)
    {
        _root = root;
        _broughtIn = broughtIn;
        _sizes = new Lazy<IReadOnlyDictionary<string, uint>?>(() => sizes?.Invoke());
        _attributesAsThen = conversion?.AttributeSource == true && commit is not null;
        if (conversion is not null) _asThen = _attributesAsThen ? ["--attr-source=" + commit, .. conversion.Options] : conversion.Options;
        foreach (var entry in tree.Split('\0'))
        {
            var tab = entry.IndexOf('\t');
            if (tab < 0 || entry[..tab].Split(' ') is not [var mode, _, var blob] || GitFiles.Full(root, entry[(tab + 1)..]) is not { } full) continue;
            if (mode == "160000") _submodules.Add(full);
            else _files[full] = (entry[(tab + 1)..], blob, mode == "120000" && conversion?.Links != false);
        }
    }

    public bool Has(string file) => _files.ContainsKey(file);
    public bool IsLink(string file) => _files.GetValueOrDefault(file).IsLink;
    /// <summary>It came with this commit, which the command checked out: what git knew of the file before says nothing of it.</summary>
    public bool BroughtIn(string file) => _broughtIn?.Contains(file) == true;

    /// <summary>Whether a file is in a submodule: the commit has the submodule, not its files.</summary>
    public bool InSubmodule(string file)
    {
        if (_submodules.Count == 0) return false;
        for (var at = file; at is not null && at.Length > _root.Length; at = Path.GetDirectoryName(at))
            if (_submodules.Contains(at)) return true;
        return false;
    }

    /// <summary>Those of <paramref name="files"/> that hold what the commit has, by git's own measure. (One question for them all:
    /// `git rm -r --cached .` can make a whole project look new.)</summary>
    public IReadOnlySet<string> Unchanged(IEnumerable<string> files)
    {
        // (A name that would need quoting is looked at by itself later.)
        var plain = files.Where(f => Has(f) && !IsLink(f) && File.Exists(f) && _files[f].Relative is var name && !name.Contains('\n') && !name.StartsWith('"'));
        var same = new HashSet<string>(TurnRecorder.PathComparer);
        if (_asThen is null) return same;
        // (In lots: one file that can't be read ends the whole answer.)
        foreach (var asked in plain.Chunk(500))
        {
            var output = GitFiles.Run(_root, [.. _asThen, "hash-object", "--stdin-paths"], string.Concat(asked.Select(f => _files[f].Relative + "\n")));
            var names = output is null ? [] : Encoding.UTF8.GetString(output).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (names.Length != asked.Length) continue;
            for (var i = 0; i < asked.Length; i++)
                if (names[i].Trim() == _files[asked[i]].Blob) same.Add(asked[i]);
        }
        return same;
    }

    /// <summary>What the commit has for each of <paramref name="files"/>, in their order, as it was on disk then (smudge filters and line
    /// endings applied), or null when git can't say. It took them for unchanged, but that only means it would keep the same of them: a
    /// script made with LF stays so where git writes CRLF, and of a notebook without its outputs (nbstripout), or an LFS file fetched
    /// later, git has less than there was. What isn't as long as the file was isn't what it held; but where git only leaves out line
    /// endings, a file that is longer by one byte for each line had CRLF in all of them. With some of each, git has its text but can't say
    /// which line had what: good enough only where the command left no file at all.</summary>
    /// <param name="changed">Whether the command may have changed, made or deleted a file.</param>
    public IEnumerable<(string File, byte[]? Content)> Contents(IEnumerable<string> files, Func<string, bool> changed)
    {
        foreach (var asked in Lots(files))
        {
            var written = _asThen is null ? [] : Read([.. asked.Where(f => Has(f) && (_attributesAsThen || !AttributesChanged(f, changed)))], _asThen);
            var others = written.Where(w => Size(w.Key) is > 0 and var size && size != (uint)w.Value.LongLength).Select(w => w.Key).ToList();
            var kept = Read(others, null);
            var plain = OtherwiseAsTheyAre([.. others.Where(f => kept.GetValueOrDefault(f) is { } blob && blob.LongLength < Size(f))]);
            foreach (var file in others)
            {
                var (blob, size) = (kept.GetValueOrDefault(file), Size(file));
                if (blob is not null && plain.Contains(file))
                {
                    var (more, lines) = (size - blob.LongLength, blob.AsSpan().Count((byte)'\n'));
                    if (more == lines) blob = WithCrLf(blob);
                    else if (more < lines && !Path.Exists(file)) continue; // (as git writes it out)
                }
                if (blob is not null && (uint)blob.LongLength == size) written[file] = blob;
                else written.Remove(file);
            }
            foreach (var file in asked) yield return (file, written.GetValueOrDefault(file));
        }
    }

    /// <summary>How long a file of the commit was before the command; 0 when that isn't known (or it was empty).</summary>
    public uint Size(string file) => !BroughtIn(file) && _files.TryGetValue(file, out var entry) && _sizes.Value is { } sizes ? sizes.GetValueOrDefault(entry.Relative) : 0;

    /// <summary>As many files at a time as may be in memory together, and as git writes out in good time.</summary>
    private IEnumerable<List<string>> Lots(IEnumerable<string> files)
    {
        var lot = new List<string>();
        var bytes = 0L;
        foreach (var file in files)
        {
            if (lot.Count > 0 && (lot.Count == 100 || bytes + Size(file) > 4 * CheckpointStore.MaxFileBytes))
            {
                yield return lot;
                (lot, bytes) = ([], 0);
            }
            lot.Add(file);
            bytes += Size(file);
        }
        if (lot.Count > 0) yield return lot;
    }

    /// <summary>What git writes out for each file, or without <paramref name="asThen"/> what it keeps of it. One question for them all:
    /// starting git for each of a thousand files takes half a minute.</summary>
    private Dictionary<string, byte[]> Read(IReadOnlyList<string> files, IReadOnlyList<string>? asThen)
    {
        var read = new Dictionary<string, byte[]>(TurnRecorder.PathComparer);
        // (A name that can't be said in a line is asked for by itself.)
        var plain = files.Where(f => _files[f].Relative is var name && name.AsSpan().IndexOfAny('\n', '\r') < 0 && !char.IsWhiteSpace(name[0])).ToList();
        // (Git says how long the blob is, not what it makes of it: a line no file has says where each begins.)
        var mark = Guid.NewGuid().ToString("N");
        IReadOnlyList<string> batch = asThen is null ? ["cat-file", "--batch=" + mark] : [.. asThen, "cat-file", "--batch=" + mark, "--filters"];
        if (plain.Count > 0 && GitFiles.Run(_root, batch, string.Concat(plain.Select(f => _files[f].Blob + (asThen is null ? "\n" : $" {_files[f].Relative}\n")))) is { } output
            && Split(output, Encoding.ASCII.GetBytes(mark + "\n")) is { } parts && parts.Count == plain.Count)
            for (var i = 0; i < parts.Count; i++) read[plain[i]] = parts[i];
        // (One that git can't write out ends the whole answer: then each by itself too.)
        foreach (var file in files.Where(f => !read.ContainsKey(f)))
            if (GitFiles.Run(_root, asThen is null ? ["cat-file", "blob", _files[file].Blob] : [.. asThen, "cat-file", "--filters", "--path=" + _files[file].Relative, _files[file].Blob]) is { } content)
                read[file] = content;
        return read;
    }

    /// <summary>Those that git keeps as they are but for their line endings: no filter or encoding makes something else of them.</summary>
    private HashSet<string> OtherwiseAsTheyAre(IReadOnlyList<string> files)
    {
        string[] attributes = ["filter", "ident", "working-tree-encoding"];
        if (files.Count == 0 || GitFiles.Run(_root, [.. _asThen ?? [], "check-attr", "-z", "--stdin", .. attributes],
                string.Concat(files.Select(f => _files[f].Relative + "\0"))) is not { } output) return [];
        // ("name\0attribute\0value\0", for each file in turn.)
        var said = Encoding.UTF8.GetString(output).Split('\0').Chunk(3).Where(entry => entry.Length == 3).Chunk(attributes.Length).ToList();
        return said.Count != files.Count ? []
            : files.Where((_, i) => said[i].All(entry => entry[2] is "unspecified" or "unset")).ToHashSet(TurnRecorder.PathComparer);
    }

    private static byte[] WithCrLf(byte[] text)
    {
        using var output = new MemoryStream();
        foreach (var b in text)
        {
            if (b == '\n') output.WriteByte((byte)'\r');
            output.WriteByte(b);
        }
        return output.ToArray();
    }

    /// <summary>What follows each <paramref name="mark"/>, without the line end git puts after it.</summary>
    private static List<byte[]> Split(ReadOnlySpan<byte> output, ReadOnlySpan<byte> mark)
    {
        var parts = new List<byte[]>();
        while (output.StartsWith(mark))
        {
            output = output[mark.Length..];
            var next = output.IndexOf(mark);
            var part = next < 0 ? output : output[..next];
            if (part.Length == 0) break;
            parts.Add(part[..^1].ToArray());
            output = output[part.Length..];
        }
        return parts;
    }

    /// <summary>A .gitattributes file that counts for <paramref name="file"/> is gone, or another than before the command: a git that
    /// only goes by those on disk can't say how the file was written out.</summary>
    private bool AttributesChanged(string file, Func<string, bool> changed)
    {
        for (var folder = Path.GetDirectoryName(file); folder is not null && folder.Length >= _root.Length; folder = Path.GetDirectoryName(folder))
        {
            var attributes = Path.Combine(folder, ".gitattributes");
            // (One that only looks changed, as in a copied project, still says what the commit's does.)
            if ((Has(attributes) || File.Exists(attributes)) && changed(attributes) && !Unchanged([attributes]).Contains(attributes)) return true;
        }
        return false;
    }
}

/// <summary>The git commands checkpoints need, with a short timeout each. Every method answers null when git isn't installed,
/// the folder isn't a repository, or git takes too long.</summary>
public static class GitFiles
{
    public static TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(15);
    /// <summary>A repository listing more files than this isn't tracked for the command.</summary>
    public const int MaxDirtyFiles = 3_000;

    /// <summary>The repository root that contains <paramref name="folder"/>, or null — spelled from <paramref name="folder"/> (git's
    /// own --show-toplevel resolves links: /var → /private/var on a Mac, a junction on Windows), so the paths found through git
    /// match the paths the file tools use.</summary>
    public static string? RepoRoot(string folder)
    {
        if (!Directory.Exists(folder) || !HasGitAbove(folder)) return null;
        if (Run(folder, ["rev-parse", "--show-cdup"]) is not { } output) return null;
        var up = Encoding.UTF8.GetString(output).Trim();
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(up.Length == 0 ? folder : Path.Combine(folder, up)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static readonly Lazy<bool> AttributeSource = new(() => Run(AppContext.BaseDirectory, ["--attr-source=HEAD", "version"]) is not null);

    private static bool HasGitAbove(string folder)
    {
        for (var dir = new DirectoryInfo(folder); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, ".git")) || File.Exists(Path.Combine(dir.FullName, ".git"))) return true;
        return false;
    }

    /// <summary>`git status` as (two-letter status, path) pairs ("??" = new, not ignored), or null. A path is relative to
    /// <paramref name="root"/>, with forward slashes.</summary>
    public static IReadOnlyList<(string Status, string Path)>? Status(string root) => StatusWith(root, "--ignore-submodules=all");

    /// <summary>What git lists before a command, with what it leaves out: the files and folders it ignores ("!!"; a folder ignored as a
    /// whole stands for all in it), and the repositories inside this one. Null when git can't say.</summary>
    public static GitListing? Listing(string root) =>
        StatusWith(root, "--ignored=matching", "--ignore-submodules=dirty") is { } entries ? new GitListing(root, entries) : null;

    private static IReadOnlyList<(string Status, string Path)>? StatusWith(string root, params string[] more) =>
        Run(root, ["-c", "core.quotepath=off", "status", "--porcelain=v1", "-z", "--untracked-files=all", "--no-renames", .. more]) is { } output
            ? ParseEntries(Encoding.UTF8.GetString(output)) : null;

    /// <summary>The commit checked out, or null when there is none yet.</summary>
    public static string? Head(string root) =>
        Run(root, ["rev-parse", "--verify", "-q", "HEAD"]) is { } output ? Encoding.UTF8.GetString(output).Trim() : null;

    /// <summary>How git writes files out now, by its settings (<see cref="GitConversion"/>), or null when it can't say.</summary>
    public static GitConversion? Conversion(string root)
    {
        if (Run(root, ["config", "-z", "--list"]) is not { } output) return null;
        // (What isn't set is said as well: the command may set it.)
        var options = new List<string> { "-c", "core.autocrlf=false", "-c", "core.eol=native", "-c", "core.sparseCheckout=false" };
        var links = true;
        foreach (var entry in Encoding.UTF8.GetString(output).Split('\0'))
        {
            var end = entry.IndexOf('\n'); // "name\nvalue", or the name alone (which means yes)
            var name = end < 0 ? entry : entry[..end];
            if (name == "core.symlinks") links = end < 0 || entry[(end + 1)..].ToLowerInvariant() is not ("false" or "no" or "off" or "0");
            if (name is "core.autocrlf" or "core.eol" or "core.attributesfile" or "core.sparsecheckout" || name.StartsWith("filter.", StringComparison.Ordinal))
                options.AddRange(["-c", end < 0 ? name : name + "=" + entry[(end + 1)..]]);
        }
        return new GitConversion(options, links, AttributeSource.Value);
    }

    /// <summary>Where git keeps the index of the repository checked out at <paramref name="root"/> (a linked worktree has its own).</summary>
    public static string? IndexFile(string root) =>
        Run(root, ["rev-parse", "--git-path", "index"]) is { } output && Encoding.UTF8.GetString(output).TrimEnd('\r', '\n') is { Length: > 0 } path
            ? Full(root, path) : null;

    /// <summary>What the index holds now, or null when there is none, or it is too large to keep for each command.</summary>
    public static GitIndex? ReadIndex(string? file)
    {
        try
        {
            if (file is null) return null;
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is 0 or > MaxIndexBytes) return null;
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return new GitIndex(bytes, File.GetLastWriteTimeUtc(stream.SafeFileHandle)); // (this very file's: git puts a new one in its place)
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private const int MaxIndexBytes = 64 * 1024 * 1024;

    /// <summary>The files git had that something replaced, wrote to or deleted since <paramref name="before"/>: those that no longer look
    /// (size, times) as its index from then says, whatever their own date claims (a copy often keeps its source's). A file git was told
    /// not to look at (`git update-index --assume-unchanged`) is never among them. Null when git can't say.</summary>
    /// <param name="compare">What is as old as the index, so that size and times can't tell, counts when it holds something else. Git goes
    /// by the .gitattributes there are now for that: only of use with a second look (<see cref="GitCommit.Unchanged"/>).</param>
    public static IReadOnlySet<string>? Touched(ShellSnapshot before, bool compare)
    {
        IReadOnlyList<string> asThen = before.Conversion?.Options ?? [];
        // (Git compares what isn't older than the index.)
        if (RunOnIndex(before, compare ? null : DateTime.UtcNow.AddDays(1), [.. asThen, "diff-files", "--name-only", "-z", "--ignore-submodules=all"]) is not { } output) return null;
        return Encoding.UTF8.GetString(output).Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(name => Full(before.Git!.Root, name)).OfType<string>()
            .ToHashSet(TurnRecorder.PathComparer);
    }

    /// <summary>How long each file git had was when it last looked at it before the command, by git's own names (the last 32 bits; 0 also when
    /// it never did). One it then took for unchanged was that long to the byte: git goes by it. Null when it can't say.</summary>
    public static IReadOnlyDictionary<string, uint>? Sizes(ShellSnapshot before)
    {
        if (RunOnIndex(before, null, ["ls-files", "--debug", "-z"]) is not { } output) return null;
        var sizes = new Dictionary<string, uint>(StringComparer.Ordinal);
        string? name = null;
        // (After each name come lines about it, the last one "  size: 20\tflags: 0", and then the next name.)
        foreach (var part in Encoding.UTF8.GetString(output).Split('\0'))
        {
            var at = part.IndexOf(SizeIs, StringComparison.Ordinal);
            var end = at < 0 ? -1 : part.IndexOf('\n', at);
            if (name is not null && end > 0 && uint.TryParse(part[(at + SizeIs.Length)..end].Split('\t')[0], out var size)) sizes[name] = size;
            name = part[(end + 1)..];
        }
        return sizes;
    }

    private const string SizeIs = "  size: ";

    /// <summary>Ask git with its index as it was before the command, dated <paramref name="written"/> (null = as then).</summary>
    private static byte[]? RunOnIndex(ShellSnapshot before, DateTime? written, IReadOnlyList<string> arguments)
    {
        if (before is not { Git.Root: var root, Index: { } index }) return null;
        var file = Path.Combine(Path.GetTempPath(), $"vision-index-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllBytes(file, index.Bytes);
            File.SetLastWriteTimeUtc(file, written ?? index.WrittenUtc);
            return Run(root, ["-c", "core.fsmonitor=false", .. arguments], index: file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* in the temp folder */ }
        }
    }

    /// <summary>The files that are others in the commits the command itself made on top of the one from before: git no longer lists them.
    /// None when HEAD moved in any other way as well (a pull, a merge, a rebase, a checkout). What those bring in isn't work of the turn's,
    /// however new the commits are — a rebase makes the person's own anew — and with the files alone put back, the project would undo
    /// it.</summary>
    /// <param name="log">HEAD's own log (<see cref="HeadLog"/>), which says how it moved: a commit's dates don't tell.</param>
    /// <param name="first">The commit checked out before the turn's first command, when there was one: a file that is as it was in that
    /// one (the turn checked out another branch and brought it in there) wasn't changed by the turn.</param>
    public static IReadOnlyList<string> Committed(ShellSnapshot before, IReadOnlyList<(string Commit, string How)> log, string? first = null)
    {
        if (before is not { Git.Root: var root, Head: { } head }) return [];
        string? now = null;
        foreach (var (commit, how) in log)
        {
            if (commit == head)
            {
                if (now is null) break;
                var changed = Between(root, head, now);
                return first is null || first == head ? changed : [.. changed.Intersect(Between(root, first, now))];
            }
            if (!how.StartsWith("commit:", StringComparison.Ordinal)) break; // (an amended one is "commit (amend):")
            now ??= commit;
        }
        return [];
    }

    /// <summary>The last step that took HEAD elsewhere than a commit of the command's own does; null when there was none.</summary>
    /// <param name="halfway">Git has stopped on the way (<see cref="Halfway"/>).</param>
    public static GitMove? Moved(ShellSnapshot before, IReadOnlyList<(string Commit, string How)> log, bool halfway)
    {
        if (before is not { Within: { } root, Head: { } head }) return null;
        foreach (var (commit, how) in log)
        {
            if (commit == head) return null;
            if (how.StartsWith("commit:", StringComparison.Ordinal) || how.StartsWith("commit (amend):", StringComparison.Ordinal)) continue;
            var written = !halfway && !how.StartsWith("reset:", StringComparison.Ordinal);
            return new GitMove(commit, Between(root, head, written ? commit : log[0].Commit).ToHashSet(TurnRecorder.PathComparer), written);
        }
        return null;
    }

    /// <summary>Whether a rebase, a merge or a cherry-pick has stopped on the way, most likely on a conflict: what it had changed by then
    /// is in the files, and git lists it like anybody's changes.</summary>
    /// <param name="indexFile">Git's index, which lies beside what git notes of that.</param>
    public static bool Halfway(string indexFile) => Path.GetDirectoryName(indexFile) is { } folder
        && new[] { "rebase-merge", "rebase-apply", "MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD" }.Any(name => Path.Exists(Path.Combine(folder, name)));

    /// <summary>The commits HEAD was at and how it got to each, the newest first.</summary>
    public static IReadOnlyList<(string Commit, string How)> HeadLog(string root) =>
        Run(root, ["log", "-g", "--no-show-signature", "--format=%H %gs", "--max-count=100", "HEAD"]) is { } output
            ? [.. Encoding.UTF8.GetString(output).Split('\n').Select(line => line.Split(' ', 2)).TakeWhile(parts => parts.Length == 2).Select(parts => (parts[0], parts[1]))] : [];

    /// <summary>The files that aren't the same in two commits; none when git can't say.</summary>
    private static IReadOnlyList<string> Between(string root, string one, string other) =>
        Run(root, ["diff-tree", "-r", "-z", "--name-only", "--no-renames", "--ignore-submodules=all", one, other]) is { } names
            ? [.. Encoding.UTF8.GetString(names).Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(name => Full(root, name)).OfType<string>()] : [];

    /// <summary>The files of the commit that was checked out before the command (none when there was no commit) — or, with
    /// <paramref name="moved"/>, of the one the command had git write out — or null when it can't be read any more.</summary>
    public static GitCommit? Commit(ShellSnapshot before, GitMove? moved = null) =>
        before.Git is not { Root: var root } ? null
        : (moved is { Written: true } ? moved.Commit : before.Head) is not { } commit ? new GitCommit(root, "")
        : Run(root, ["ls-tree", "-r", "-z", commit]) is { } output
            ? new GitCommit(root, Encoding.UTF8.GetString(output), commit, before.Conversion, () => Sizes(before), moved is { Written: true } ? moved.Files : null) : null;

    /// <summary>A path as git writes it, made whole.</summary>
    internal static string? Full(string root, string relative) =>
        TurnRecorder.FullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));

    /// <summary>The entries of `git status --porcelain=v1 -z` output: "XY path\0", a rename or copy "XY new\0old\0" (both
    /// paths count — the old one was removed).</summary>
    public static IReadOnlyList<(string Status, string Path)> ParseEntries(string output)
    {
        var entries = new List<(string, string)>();
        var parts = output.Split('\0');
        for (var i = 0; i < parts.Length; i++)
        {
            var entry = parts[i];
            if (entry.Length < 4) continue;
            var status = entry[..2];
            entries.Add((status, entry[3..]));
            if ((status[0] is 'R' or 'C' || status[1] is 'R' or 'C') && i + 1 < parts.Length && parts[i + 1].Length > 0)
                entries.Add((" D", parts[++i]));
        }
        return entries;
    }

    /// <summary>The paths in `git status --porcelain=v1 -z` output (both sides of a rename or copy).</summary>
    public static IReadOnlyList<string> ParseStatus(string output) =>
        ParseEntries(output).Select(e => e.Path).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>Run git in <paramref name="folder"/>, with <paramref name="input"/> on its standard input, and return its standard
    /// output; null on any failure.</summary>
    /// <param name="index">An index to go by instead of the repository's own.</param>
    internal static byte[]? Run(string folder, IReadOnlyList<string> arguments, string? input = null, string? index = null)
    {
        try
        {
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = folder,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            // Reading status must not take the index lock another git (or the person's editor) may be using.
            start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
            start.Environment["GIT_TERMINAL_PROMPT"] = "0";
            if (index is not null) start.Environment["GIT_INDEX_FILE"] = index;
            using var process = Process.Start(start);
            if (process is null) return null;
            using var buffer = new MemoryStream();
            var copy = process.StandardOutput.BaseStream.CopyToAsync(buffer);
            var drain = process.StandardError.ReadToEndAsync();
            // (Its answers are read meanwhile, so neither side waits for the other.)
            var told = input is null || process.StandardInput.BaseStream.WriteAsync(TextUtil.Utf8NoBom.GetBytes(input)).AsTask().Wait(Timeout);
            if (told) process.StandardInput.Close();
            if (!told || !process.WaitForExit((int)Timeout.TotalMilliseconds))
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception) { /* gone already */ }
                return null;
            }
            copy.Wait(Timeout);
            drain.Wait(Timeout);
            return process.ExitCode == 0 ? buffer.ToArray() : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException
                                       or AggregateException or PlatformNotSupportedException)
        {
            return null;
        }
    }
}
