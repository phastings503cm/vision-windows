using System.Diagnostics;
using System.IO;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>Real git for the worktree tests: a repository on <c>main</c> with one commit, made in a test's own folder. Tests that
/// need it return early where there is no git.</summary>
internal static class WorktreeGit
{
    public static bool Available { get; } = Probe();

    private static bool Probe()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("git", "--version")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            });
            process!.WaitForExit(5000);
            return process.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>A repository at <paramref name="folder"/> (README.md committed on main); its path as git reports it, or null
    /// without git.</summary>
    public static string? Repository(string folder)
    {
        if (!Available) return null;
        Directory.CreateDirectory(folder);
        Run(folder, "init", "-q", "-b", "main");
        Run(folder, "config", "user.email", "t@example.com");
        Run(folder, "config", "user.name", "T");
        Run(folder, "config", "commit.gpgsign", "false");
        Run(folder, "config", "core.autocrlf", "false");
        File.WriteAllText(Path.Combine(folder, "README.md"), "hello\n");
        Run(folder, "add", "-A");
        Run(folder, "commit", "-qm", "first");
        return Path.GetFullPath(Run(folder, "rev-parse", "--show-toplevel").Output.Trim());
    }

    public static (int Code, string Output) Run(string folder, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        process.WaitForExit(30_000);
        return (process.ExitCode, output.Result + error.Result);
    }

    public static void Commit(string folder, string name, string text, string message)
    {
        File.WriteAllText(Path.Combine(folder, name), text);
        Run(folder, "add", "-A");
        Run(folder, "commit", "-qm", message);
    }
}

/// <summary>A scripted git over one repository (<see cref="Repo"/>, on main with a commit): a worktree add makes its folder, and
/// can be held on <see cref="AddGate"/>; <see cref="RemoveGate"/> holds a worktree remove. Every call is recorded.</summary>
internal sealed class ScriptedGit
{
    public ScriptedGit(string repo)
    {
        Repo = repo;
        Directory.CreateDirectory(repo);
    }

    public string Repo { get; }
    public bool Detached { get; set; }
    public TaskCompletionSource? AddGate { get; set; }
    public TaskCompletionSource? RemoveGate { get; set; }
    /// <summary>Answer for <c>status --porcelain --ignored</c> (before it, an optional gate).</summary>
    public string Ignored { get; set; } = "";
    public TaskCompletionSource? IgnoredGate { get; set; }
    private readonly List<string> _calls = [];

    public IReadOnlyList<string> Calls
    {
        get
        {
            lock (_calls) return [.. _calls];
        }
    }

    private bool Inside(string cwd) =>
        cwd.StartsWith(Repo, StringComparison.OrdinalIgnoreCase) || cwd.StartsWith(GitWorktrees.Container(Repo), StringComparison.OrdinalIgnoreCase);

    public GitWorktrees Make() => new(async (cwd, args, timeout, cancellationToken) =>
    {
        var joined = string.Join(" ", args);
        lock (_calls) _calls.Add(joined);
        await Task.Yield();
        if (joined.StartsWith("rev-parse --path-format=absolute --git-common-dir", StringComparison.Ordinal))
            return Inside(cwd) ? (0, Path.Combine(Repo, ".git") + "\n") : (128, "fatal: not a git repository");
        if (joined == "rev-parse --verify --quiet HEAD") return (0, "abc123\n");
        if (joined.StartsWith("symbolic-ref", StringComparison.Ordinal)) return Detached ? (1, "") : (0, "main\n");
        if (joined.StartsWith("for-each-ref", StringComparison.Ordinal)) return (0, "");
        if (joined.StartsWith("worktree add", StringComparison.Ordinal))
        {
            if (AddGate is { } gate) await gate.Task;
            Directory.CreateDirectory(args[4]);
            return (0, "");
        }
        if (joined.StartsWith("worktree remove", StringComparison.Ordinal))
        {
            if (RemoveGate is { } gate) await gate.Task;
            var path = args[^1];
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            return (0, "");
        }
        if (joined.StartsWith("rev-list", StringComparison.Ordinal)) return (0, "0\t0\n");
        if (joined == "status --porcelain --ignored")
        {
            if (IgnoredGate is { } gate) await gate.Task;
            return (0, Ignored);
        }
        return (0, "");
    });
}
