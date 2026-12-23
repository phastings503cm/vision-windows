using System.Globalization;

namespace Vision.Core;

// MARK: - Files git wrote
//
// What a command made is found by looking for new files (VisualWork.Made). To that look, everything a `git pull`, a checkout or a stash
// writes is new as well, and an agent that was only asked to bring the project up to date would be asked to show a page it never
// touched. Git knows better: a file it keeps, just as the last commit has it, came from there, unless that commit was made meanwhile.
// The same as Vision for macOS (GitWritten.swift, 0.26).

public static class GitWritten
{
    /// <summary>The most repositories one look asks (a project can hold others), and how long each question may take.</summary>
    private const int Repositories = 4;
    private const double Timeout = 5;

    /// <summary><paramref name="paths"/> (all in <paramref name="root"/>) without those that git itself put there since
    /// <paramref name="start"/>. When git can't say, they stay.</summary>
    public static async Task<IReadOnlyList<string>> StripAsync(IReadOnlyList<string> paths, string root, DateTimeOffset start,
                                                               GitSync.Runner? run = null, CancellationToken cancellationToken = default)
    {
        run ??= GitSync.ProcessRunner();
        var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var inside = new Dictionary<string, List<(string Path, string Name)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (Repository(path, known) is not { } repository) continue;
            var name = Path.GetRelativePath(repository, path).Replace('\\', '/');
            if (!inside.TryGetValue(repository, out var files)) inside[repository] = files = [];
            files.Add((path, name));
        }
        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (repository, files) in inside.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Take(Repositories))
        {
            var names = await UntouchedAsync(files.Select(f => f.Name).ToList(), repository, start, run, cancellationToken).ConfigureAwait(false);
            foreach (var file in files.Where(f => names.Contains(f.Name))) written.Add(file.Path);
        }
        return paths.Where(p => !written.Contains(p)).ToList();
    }

    /// <summary>The folder of the repository a file is in: the nearest one up the tree. <paramref name="known"/> remembers it by
    /// folder ("" for none).</summary>
    private static string? Repository(string path, Dictionary<string, string> known)
    {
        var passed = new List<string>();
        string? folder;
        try
        {
            folder = Path.GetDirectoryName(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        var answer = "";
        while (!string.IsNullOrEmpty(folder))
        {
            if (known.TryGetValue(folder, out var earlier))
            {
                answer = earlier;
                break;
            }
            passed.Add(folder);
            // (A worktree and a submodule have a file of that name.)
            var marker = Path.Combine(folder, ".git");
            if (Directory.Exists(marker) || File.Exists(marker))
            {
                answer = folder;
                break;
            }
            folder = Path.GetDirectoryName(folder);
        }
        foreach (var each in passed) known[each] = answer;
        return answer.Length == 0 ? null : answer;
    }

    /// <summary>Those of <paramref name="names"/> that git keeps, that are as the last commit has them, and that no commit since
    /// <paramref name="start"/> touched.</summary>
    private static async Task<HashSet<string>> UntouchedAsync(IReadOnlyList<string> names, string repository, DateTimeOffset start,
                                                              GitSync.Runner run, CancellationToken cancellationToken)
    {
        // (File names as they are, never as patterns; and nothing is written to the repository, not even its index.)
        string[] options = ["--no-optional-locks", "--literal-pathspecs"];
        async Task<HashSet<string>?> Ask(params string[] question)
        {
            var args = options.Concat(question).Concat(["-z", "--"]).Concat(names).ToList();
            var (code, output) = await run(repository, args, Timeout, cancellationToken).ConfigureAwait(false);
            if (code != 0) return null;
            // (A warning, or the empty line where a commit's name would be, can stand in front of a name.)
            return output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "")
                .Where(name => name.Length > 0)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        var since = (start < DateTimeOffset.MinValue.AddSeconds(1) ? start : start.AddSeconds(-1)).ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        if (await Ask("ls-files").ConfigureAwait(false) is not { Count: > 0 } kept) return [];
        if (await Ask("diff", "--name-only", "HEAD").ConfigureAwait(false) is not { } changed) return [];
        if (await Ask("log", "--since=" + since, "--name-only", "--pretty=format:").ConfigureAwait(false) is not { } committed) return [];
        kept.ExceptWith(changed);
        kept.ExceptWith(committed);
        return kept;
    }
}
