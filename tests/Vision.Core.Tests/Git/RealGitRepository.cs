using System.Diagnostics;

namespace Vision.Core.Tests.Git;

/// <summary>A throwaway git repository for the tests that run real git: <c>app</c> on <c>main</c> with one commit (README.md),
/// in a temp folder of its own. Line endings are kept as written and nothing is signed, so it behaves the same on every
/// machine. <see cref="Available"/> is false where there is no git (the tests then return early).</summary>
internal sealed class RealGitRepository : IDisposable
{
    private readonly TempDirectory _temp = new("vision-realgit");

    public RealGitRepository()
    {
        var repo = Path.Combine(_temp.Path, "app");
        Directory.CreateDirectory(repo);
        Run(repo, "init", "-q", "-b", "main");
        Run(repo, "config", "user.email", "t@example.com");
        Run(repo, "config", "user.name", "T");
        Run(repo, "config", "commit.gpgsign", "false");
        Run(repo, "config", "core.autocrlf", "false");
        File.WriteAllText(Path.Combine(repo, "README.md"), "hello\n");
        Run(repo, "add", "-A");
        Run(repo, "commit", "-qm", "first");
        // Git reports real paths (the temp folder may sit behind a link): use the ones it does.
        Repo = Path.GetFullPath(Run(repo, "rev-parse", "--show-toplevel").Output.Trim());
        Root = Path.GetDirectoryName(Repo)!;
    }

    public string Repo { get; }
    public string Root { get; }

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

    /// <summary>Run git in <paramref name="folder"/> (the repository by default).</summary>
    public (int Code, string Output) Git(params string[] args) => Run(Repo, args);

    public (int Code, string Output) GitIn(string folder, params string[] args) => Run(folder, args);

    public static (int Code, string Output) Run(string folder, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        process.WaitForExit(30_000);
        return (process.ExitCode, output.Result + error.Result);
    }

    public void Write(string folder, string name, string text) => File.WriteAllText(Path.Combine(folder, name), text);

    public void Commit(string folder, string name, string text, string message)
    {
        Write(folder, name, text);
        Run(folder, "add", "-A");
        Run(folder, "commit", "-qm", message);
    }

    public string Rev(string reference) => Git("rev-parse", reference).Output.Trim();

    public void Dispose()
    {
        // Git marks its objects read-only: clear that so the folder can go.
        try
        {
            foreach (var file in Directory.EnumerateFiles(_temp.Path, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        _temp.Dispose();
    }
}
