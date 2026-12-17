using System.Collections.Frozen;
using System.Text;

namespace Vision.Core;

// MARK: - Keeping the working branch in sync with origin
//
// An AI working on a stale branch wastes everyone's time: it "fixes" code that was already fixed upstream, or conflicts
// with a teammate's landed work. When the project has a git remote, the harness tries to keep the checked-out branch
// level with its origin counterpart before work begins — fetch, then fast-forward when clean, push when ahead, rebase
// only when that is safe, and *report* anything it refuses to guess at.
//
// Deliberately conservative:
//   • never forces, never resets, never discards anything
//   • never touches a dirty worktree (only reports)
//   • rebase only when the tree is clean, and aborts on the first conflict
//   • a failure to sync never blocks the turn — the model is just told
//
// "Unless it's been told not to in a prompt": the caller checks `PromptDeclinesSync` (plain phrases like "don't sync" /
// "without pulling"), keeps a per-chat `/git-sync off` override, and a global setting. The same rules and the same words
// as Vision for macOS (GitSync.swift).

/// <summary>What one sync attempt found and did.</summary>
public sealed record GitSyncReport
{
    public abstract record Outcome
    {
        public sealed record NotARepository : Outcome;
        public sealed record NoRemote : Outcome;
        public sealed record UpToDate : Outcome;
        public sealed record Pulled(int NewCommits) : Outcome;
        public sealed record Pushed(int NewCommits) : Outcome;
        public sealed record DivergedRebased : Outcome;
        public sealed record NeedsAttention(string Why) : Outcome;
        public sealed record Failed(string Why) : Outcome;
        /// <summary>The turn was stopped part-way: nothing to say, and nothing that changes the branch was started.</summary>
        public sealed record Cancelled : Outcome;
    }

    public required Outcome Result { get; init; }
    public string? Branch { get; init; }

    /// <summary>The notice to post into the chat (null = nothing worth saying).</summary>
    public string? Notice => Result switch
    {
        Outcome.NotARepository or Outcome.NoRemote or Outcome.UpToDate or Outcome.Cancelled => null,
        Outcome.Pulled pulled => $"🔄 Git sync: pulled {pulled.NewCommits} new commit{(pulled.NewCommits == 1 ? "" : "s")} from origin into “{Branch ?? "?"}”.",
        Outcome.Pushed pushed => $"🔄 Git sync: pushed {pushed.NewCommits} local commit{(pushed.NewCommits == 1 ? "" : "s")} on “{Branch ?? "?"}” to origin.",
        Outcome.DivergedRebased => $"🔄 Git sync: “{Branch ?? "?"}” had diverged from origin — rebased it on top and pushed.",
        Outcome.NeedsAttention attention => $"🔄 Git sync ({Branch ?? "?"}): {attention.Why}",
        Outcome.Failed failed => $"🔄 Git sync ({Branch ?? "?"}) couldn't run: {failed.Why}",
        _ => null,
    };
}

/// <summary>The git layer. The runner is injectable so tests can script a fake `git`.</summary>
public sealed class GitSync
{
    /// <summary>One `git` invocation: args (without the binary), working directory, seconds before the attempt is
    /// abandoned, and the caller's cancellation. Returns the exit code and combined output. A timeout reports as code 124
    /// and a cancellation as 130, each with a message naming the subcommand.</summary>
    public delegate Task<(int Code, string Output)> Runner(string cwd, IReadOnlyList<string> args, double timeout,
                                                          CancellationToken cancellationToken);

    public GitSync(Runner? runner = null) => Run = runner ?? ProcessRunner();

    public Runner Run { get; }
    /// <summary>Seconds allowed for the network commands (fetch/push); local queries are quick.</summary>
    public double NetworkTimeout { get; init; } = 45;
    public double LocalTimeout { get; init; } = 10;

    /// <summary>Phrases in a user prompt that decline the automatic sync.</summary>
    public static readonly IReadOnlyList<string> DeclinePhrases =
    [
        "don't sync", "dont sync", "do not sync", "without syncing", "no sync",
        "don't pull", "dont pull", "do not pull", "without pulling", "no pull",
        "don't push", "dont push", "do not push", "without pushing", "no push",
        "stay offline", "keep offline", "offline mode", "don't touch git",
        "dont touch git", "do not touch git", "don't fetch", "no fetch",
    ];

    /// <summary>True when the prompt asks the harness to leave git alone. Plain substring matching — the point is to be
    /// predictable, not clever.</summary>
    public static bool PromptDeclinesSync(string prompt)
    {
        var lower = prompt.ToLowerInvariant();
        return DeclinePhrases.Any(lower.Contains);
    }

    // MARK: The check

    /// <summary>Fetch and reconcile the branch <paramref name="workspace"/> has checked out. Stopping the turn part-way
    /// (<paramref name="cancellationToken"/>) ends the check quietly: reads, fetch and push stop at once, the git call that
    /// was stopped failing is not news, nothing new is started that changes the branch, and a rebase, merge or commit
    /// already running is never killed part-way.</summary>
    public async Task<GitSyncReport> CheckAsync(string workspace, CancellationToken cancellationToken = default)
    {
        var report = await ReconcileAsync(workspace, cancellationToken).ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested && report.Result is GitSyncReport.Outcome.Failed)
            return report with { Result = new GitSyncReport.Outcome.Cancelled() };
        return report;
    }

    private async Task<GitSyncReport> ReconcileAsync(string workspace, CancellationToken cancellationToken)
    {
        Task<(int Code, string Output)> Local(string cwd, IReadOnlyList<string> args) => this.Local(cwd, args, cancellationToken);
        Task<(int Code, string Output)> Network(string cwd, IReadOnlyList<string> args) => this.Network(cwd, args, cancellationToken);
        if (!await IsRepo(workspace, cancellationToken)) return new GitSyncReport { Result = new GitSyncReport.Outcome.NotARepository() };
        var remotes = await Local(workspace, ["remote"]);
        if (!remotes.Output.Contains("origin", StringComparison.Ordinal))
            return new GitSyncReport { Result = new GitSyncReport.Outcome.NoRemote() };

        // What does the branch look like now?
        var status = await Local(workspace, ["status", "--porcelain", "-b"]);
        if (status.Code != 0)
            return new GitSyncReport { Result = new GitSyncReport.Outcome.Failed(status.Output.Trim()) };
        if (Parse(status.Output) is not { } parsed)
            return new GitSyncReport { Result = new GitSyncReport.Outcome.UpToDate() }; // detached HEAD or an odd status line
        var (branch, ahead, behind, dirty) = parsed;

        // Fetch so ahead/behind from a fresh status is current.
        var fetch = await Network(workspace, ["fetch", "origin", "--quiet"]);
        if (fetch.Code != 0)
            return new GitSyncReport
            {
                Result = new GitSyncReport.Outcome.Failed($"could not fetch origin — {FirstLine(fetch.Output)}"),
                Branch = branch,
            };
        // Does the branch track an upstream? A branch pushed nowhere yet has none — git status then reports no ahead/behind
        // at all, and the counts must come from the remote-tracking ref directly.
        var hasUpstream = true;
        var upstreamProbe = await Local(workspace, ["rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}"]);
        if (upstreamProbe.Code != 0) hasUpstream = false;
        var fresh = await Local(workspace, ["status", "--porcelain", "-b"]);
        if (fresh.Code == 0 && Parse(fresh.Output) is { } freshParsed)
        {
            branch = freshParsed.Branch;
            dirty = freshParsed.Dirty;
            if (hasUpstream)
            {
                ahead = freshParsed.Ahead;
                behind = freshParsed.Behind;
            }
            else
            {
                (ahead, behind) = await CountsAgainstRemoteBranch(workspace, branch, cancellationToken);
            }
        }

        if (behind == 0 && ahead == 0) return new GitSyncReport { Result = new GitSyncReport.Outcome.UpToDate(), Branch = branch };
        // Stopped: the reads may have been cut short, so don't act on them.
        if (cancellationToken.IsCancellationRequested)
            return new GitSyncReport { Result = new GitSyncReport.Outcome.Cancelled(), Branch = branch };

        if (behind > 0 && ahead > 0)
        {
            // Diverged. Rebase only a clean tree; abort on any conflict.
            if (dirty)
                return new GitSyncReport
                {
                    Result = new GitSyncReport.Outcome.NeedsAttention(
                        $"your branch has diverged from origin ({ahead} local, {behind} remote new) and you have uncommitted " +
                        "changes — commit or stash, then pull --rebase."),
                    Branch = branch,
                };
            var rebase = await Network(workspace, ["pull", "--rebase", "--quiet"]);
            if (rebase.Code == 0)
            {
                // A push failing after a rebase is unusual; the rebase itself synced history.
                await Network(workspace, ["push", "--quiet"]);
                return new GitSyncReport { Result = new GitSyncReport.Outcome.DivergedRebased(), Branch = branch };
            }
            await Local(workspace, ["rebase", "--abort"]);
            return new GitSyncReport
            {
                Result = new GitSyncReport.Outcome.NeedsAttention(
                    "your branch diverged from origin and the rebase hit a conflict (aborted) — reconcile by hand."),
                Branch = branch,
            };
        }

        if (behind > 0)
        {
            // Fast-forward when clean; never merge on a dirty tree.
            if (dirty)
                return new GitSyncReport
                {
                    Result = new GitSyncReport.Outcome.NeedsAttention(
                        $"origin has {behind} new commit{(behind == 1 ? "" : "s")} and you have uncommitted changes — " +
                        "commit or stash, then pull."),
                    Branch = branch,
                };
            // With an upstream, `merge --ff-only` follows @{u}; a branch that tracks nothing merges the remote-tracking ref.
            var pull = hasUpstream
                ? await Network(workspace, ["merge", "--ff-only", "--quiet"])
                : await Network(workspace, ["merge", "--ff-only", $"origin/{branch}", "--quiet"]);
            if (pull.Code == 0) return new GitSyncReport { Result = new GitSyncReport.Outcome.Pulled(behind), Branch = branch };
            return new GitSyncReport
            {
                Result = new GitSyncReport.Outcome.NeedsAttention(
                    $"origin has new commits that can't be fast-forwarded onto “{branch}” — pull --rebase by hand."),
                Branch = branch,
            };
        }

        // ahead > 0: push. Pushing doesn't touch the worktree, so a dirty tree is fine — only the commits matter.
        var push = hasUpstream
            ? await Network(workspace, ["push", "--quiet"])
            : await Network(workspace, ["push", "-u", "origin", branch, "--quiet"]);
        if (push.Code == 0) return new GitSyncReport { Result = new GitSyncReport.Outcome.Pushed(ahead), Branch = branch };
        return new GitSyncReport
        {
            Result = new GitSyncReport.Outcome.NeedsAttention(
                $"{ahead} unpushed commit{(ahead == 1 ? "" : "s")} — push refused ({FirstLine(push.Output)})."),
            Branch = branch,
        };
    }

    // MARK: Parsing helpers

    /// <summary>Ahead/behind for a branch that tracks no upstream, computed against the remote-tracking ref `git fetch` just
    /// created: left counts are origin-only (behind), right are local-only (ahead).</summary>
    private async Task<(int Ahead, int Behind)> CountsAgainstRemoteBranch(string cwd, string branch, CancellationToken cancellationToken)
    {
        var count = await Local(cwd, ["rev-list", "--left-right", "--count", $"origin/{branch}...HEAD"], cancellationToken);
        if (count.Code != 0) return (0, 0);
        var parts = count.Output.Trim().Split([' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !int.TryParse(parts[0], out var behind) || !int.TryParse(parts[1], out var ahead)) return (0, 0);
        return (ahead, behind);
    }

    /// <summary>Parse `git status --porcelain -b`'s first line into the branch, ahead/behind counts, and dirtiness. Null when
    /// the shape is unrecognized.</summary>
    internal static (string Branch, int Ahead, int Behind, bool Dirty)? Parse(string status)
    {
        var lines = status.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (lines.Count == 0 || !lines[0].StartsWith("## ", StringComparison.Ordinal)) return null;
        lines.RemoveAt(0);
        var text = StatusHead(status);
        var ahead = 0;
        var behind = 0;
        var aheadMatch = System.Text.RegularExpressions.Regex.Match(text, @"ahead (\d+)");
        if (aheadMatch.Success) ahead = int.Parse(aheadMatch.Groups[1].Value);
        var behindMatch = System.Text.RegularExpressions.Regex.Match(text, @"behind (\d+)");
        if (behindMatch.Success) behind = int.Parse(behindMatch.Groups[1].Value);
        // Strip the tracking suffix: "main...origin/main [ahead 1]" → "main".
        var dots = text.IndexOf("...", StringComparison.Ordinal);
        if (dots >= 0) text = text[..dots];
        text = text.Trim();
        var branch = text;
        if (branch.Length == 0 || branch.Contains('(')) return null;
        var dirty = lines.Count > 0;
        return (branch, ahead, behind, dirty);
    }

    private static string StatusHead(string status)
    {
        var first = status.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        return first.StartsWith("## ", StringComparison.Ordinal) ? first[3..] : "";
    }

    private static string FirstLine(string s) =>
        s.Trim().Split('\n').FirstOrDefault() ?? "no output";

    private async Task<bool> IsRepo(string cwd, CancellationToken cancellationToken)
    {
        var result = await Local(cwd, ["rev-parse", "--is-inside-work-tree"], cancellationToken);
        return result.Code == 0 && result.Output.Trim() == "true";
    }

    private Task<(int Code, string Output)> Local(string cwd, IReadOnlyList<string> args, CancellationToken cancellationToken) =>
        Run(cwd, args, LocalTimeout, cancellationToken);
    private Task<(int Code, string Output)> Network(string cwd, IReadOnlyList<string> args, CancellationToken cancellationToken) =>
        Run(cwd, args, NetworkTimeout, cancellationToken);

    // MARK: The real runner

    /// <summary>The most output a git call keeps (a huge diff or status is cut here; git still runs to the end, the rest is
    /// read and dropped).</summary>
    internal const int MaxOutput = 8 << 20;

    /// <summary>Runs `git` as a child process (see <see cref="ChildProcess"/>). Output is read while git runs, so a diff or
    /// status bigger than the pipe buffer never stalls git into a false timeout; the timeout ends git and everything it
    /// started (hooks, ssh, a credential helper), and cancelling does the same at once — except for a command that changes
    /// the repository as it goes, which runs to its end or its timeout (see <see cref="ChangesTheRepository"/>).</summary>
    public static Runner ProcessRunner() => async (cwd, args, timeout, cancellationToken) =>
    {
        // No prompts, no pager, no sign-in window: a credential prompt, `less` or Git Credential Manager's dialog would
        // hold the turn until the timeout.
        var environment = new Dictionary<string, string?>
        {
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["GIT_PAGER"] = "cat",
            ["PAGER"] = "cat",
            ["GCM_INTERACTIVE"] = "never",
            // Stopping a read ends git at once, and on Windows that is TerminateProcess: git gets no chance to remove a
            // lock it took (the Mac's SIGTERM lets it). `status` takes the index lock just to refresh stat data; with
            // optional locks off it never does, so Stop during the sync can't leave a stale index.lock that breaks every
            // git command after it.
            ["GIT_OPTIONAL_LOCKS"] = "0",
        };
        // A rebase, merge or commit killed part-way leaves the checkout broken, and the clean-up after it (rebase --abort)
        // must still run in a stopped turn: those are not cancelled. Reads, fetch and push (whose ref updates land whole
        // or not at all) stop at once.
        var token = ChangesTheRepository(args) ? CancellationToken.None : cancellationToken;
        var result = await ChildProcess.RunAsync("git", args, TimeSpan.FromSeconds(timeout), cwd, environment,
            mergeError: true, outputCap: MaxOutput, cancellationToken: token).ConfigureAwait(false);
        if (result.LaunchError is { } launchError) return (127, launchError);
        if (result.Cancelled) return (130, $"git {Subcommand(args)} was cancelled");
        if (result.TimedOut) return (124, $"git {Subcommand(args)} timed out after {(int)timeout}s");
        return (result.Status, Encoding.UTF8.GetString(result.Output));
    };

    /// <summary>Subcommands that change the repository as they go. Reads (status, diff, log, rev-parse) and fetch/push
    /// (whose ref updates land whole or not at all) are safe to stop at any point; these are not.</summary>
    internal static readonly FrozenSet<string> RepositoryChangingCommands = new[]
    {
        "add", "am", "apply", "branch", "checkout", "cherry-pick", "clean", "commit", "merge", "mv", "pull",
        "rebase", "reset", "restore", "revert", "rm", "stash", "switch", "tag", "worktree",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Whether <paramref name="args"/> (as given to git, global options first) runs one of
    /// <see cref="RepositoryChangingCommands"/>.</summary>
    internal static bool ChangesTheRepository(IReadOnlyList<string> args) =>
        Subcommand(args) is { } subcommand && RepositoryChangingCommands.Contains(subcommand);

    /// <summary>The subcommand in <paramref name="args"/>, past git's global options (<c>-c name=value</c>, <c>-C path</c>,
    /// <c>--git-dir</c>, <c>--work-tree</c> and other flags).</summary>
    internal static string? Subcommand(IReadOnlyList<string> args)
    {
        var index = 0;
        while (index < args.Count)
        {
            var arg = args[index];
            if (arg is "-c" or "-C" or "--git-dir" or "--work-tree")
            {
                index += 2; // the option and its value
                continue;
            }
            if (arg.StartsWith('-'))
            {
                index++;
                continue;
            }
            return arg;
        }
        return null;
    }
}
