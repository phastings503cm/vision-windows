using System.Text;

namespace Vision.Core;

// MARK: - A chat in its own git worktree
//
// A chat can work on an isolated copy of the repository: its own folder, its own branch, cut from whatever the main checkout
// is on. When the work is done the app offers to merge the branch back, remove the worktree and archive the chat.
//
// Deliberately conservative, like GitSync:
//   • a merge happens only into the branch the chat was cut from, only while the main checkout is on that branch and has no
//     uncommitted tracked changes
//   • a conflicting merge is aborted and reported; nothing is left half-merged
//   • cleanup uses `worktree remove` and `branch -d`, both of which refuse to lose work. Only `discard`, which the user
//     confirms, forces.
//
// The same rules, the same names and the same words as Vision for macOS (GitWorktrees.swift).

/// <summary>Where a worktree chat lives. Stored with the chat.</summary>
public sealed record WorktreeRef(string RepoPath, string WorktreePath, string Branch, string BaseBranch)
{
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;
}

/// <summary>What a worktree holds that isn't on its base branch yet.</summary>
public sealed record WorktreeStatus(int Ahead = 0, int Behind = 0, IReadOnlyList<string>? ChangedFiles = null, bool Exists = true)
{
    public IReadOnlyList<string> Changes => ChangedFiles ?? [];
    public bool IsDirty => Changes.Count > 0;
    public bool HasWork => Ahead > 0 || IsDirty;
}

public abstract record WorktreeMergeOutcome
{
    /// <summary>The merge went in; <paramref name="Commits"/> came with it.</summary>
    public sealed record Merged(int Commits) : WorktreeMergeOutcome;
    /// <summary>The branch has nothing the base doesn't. Safe to clean up.</summary>
    public sealed record NothingToMerge : WorktreeMergeOutcome;
    /// <summary>The merge was not attempted. Nothing changed. The reason is user-facing.</summary>
    public sealed record Refused(string Why) : WorktreeMergeOutcome;
    /// <summary>The merge hit conflicts and was aborted. Nothing changed.</summary>
    public sealed record Conflict(IReadOnlyList<string> Files) : WorktreeMergeOutcome;
}

public sealed class WorktreeException(string message) : Exception(message);

/// <summary>The worktree layer: cut, inspect, commit, merge, clean up. The runner is injectable so tests can script a
/// fake `git`.</summary>
public sealed partial class GitWorktrees
{
    public GitWorktrees(GitSync.Runner? runner = null) => Run = runner ?? GitSync.ProcessRunner();

    public GitSync.Runner Run { get; }
    public double Timeout { get; init; } = 60;

    private Task<(int Code, string Output)> Git(string cwd, IReadOnlyList<string> args) => Run(cwd, args, Timeout);
    private static string Trimmed(string text) => text.Trim();

    // MARK: Paths and names

    /// <summary>`feature/My Task!` → `my-task`: safe in a branch name and a folder name.</summary>
    public static string Slug(string title)
    {
        var output = new StringBuilder();
        var pendingDash = false;
        foreach (var character in title.ToLowerInvariant())
        {
            if (character is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                if (pendingDash && output.Length > 0) output.Append('-');
                pendingDash = false;
                output.Append(character);
            }
            else
            {
                pendingDash = true;
            }
        }
        var capped = output.Length > 40 ? output.ToString()[..40] : output.ToString();
        var clean = capped.EndsWith('-') ? capped[..^1] : capped;
        return clean.Length == 0 ? "chat" : clean;
    }

    /// <summary>Worktrees of `/code/app` live together in `/code/app-worktrees/`.</summary>
    public static string Container(string repo)
    {
        var trimmed = repo.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Path.GetDirectoryName(trimmed) ?? trimmed;
        return Path.Combine(parent, Path.GetFileName(trimmed) + "-worktrees");
    }

    /// <summary>The branch prefix a worktree's branches carry (the Mac's `dsh/`, kept so the two agree).</summary>
    public const string BranchPrefix = "dsh/";

    // MARK: Create

    /// <summary>The main checkout that <paramref name="folder"/> belongs to, which is the folder's own repository root unless
    /// the folder is itself a linked worktree.</summary>
    public async Task<string?> MainCheckout(string folder)
    {
        var common = await Git(folder, ["rev-parse", "--path-format=absolute", "--git-common-dir"]);
        if (common.Code != 0) return null;
        var path = Trimmed(common.Output);
        if (path.Length == 0) return null;
        if (Path.GetFileName(path).Equals(".git", StringComparison.OrdinalIgnoreCase)) return Path.GetDirectoryName(path);
        // A bare repository, or a `--separate-git-dir`: fall back to the toplevel.
        var top = await Git(folder, ["rev-parse", "--show-toplevel"]);
        return top.Code == 0 ? Trimmed(top.Output) : null;
    }

    /// <summary>Cut a new branch and worktree from the branch the main checkout is on.</summary>
    public Task<WorktreeRef> Create(string folder, string title) => Create(folder, Slug(title), BranchPrefix);

    /// <summary>A worktree for a chat's first message: the branch is named after the prompt, under <c>vision/</c> (see
    /// <see cref="AutoWorktree"/>).</summary>
    public Task<WorktreeRef> CreateForPrompt(string folder, string prompt) =>
        Create(folder, AutoWorktree.Slug(prompt), AutoWorktree.BranchPrefix);

    /// <summary>Cut <c>&lt;prefix&gt;&lt;name&gt;</c> (or <c>&lt;name&gt;-2</c>… when that's taken, as a branch or as a folder)
    /// into <c>&lt;repo&gt;-worktrees\&lt;name&gt;</c>.</summary>
    public async Task<WorktreeRef> Create(string folder, string slug, string branchPrefix)
    {
        var repo = await MainCheckout(folder) ?? throw new WorktreeException(
            $"{folder} isn't a git repository, so it can't have a worktree.");
        var hasCommit = await Git(repo, ["rev-parse", "--verify", "--quiet", "HEAD"]);
        if (hasCommit.Code != 0) throw new WorktreeException("This repository has no commits yet, so there is nothing to branch from.");
        var head = await Git(repo, ["symbolic-ref", "--quiet", "--short", "HEAD"]);
        if (head.Code != 0) throw new WorktreeException(
            "The project is on a detached HEAD. Check out a branch first; the worktree needs a branch to merge back into.");
        var baseBranch = Trimmed(head.Output);

        var container = Container(repo);
        Directory.CreateDirectory(container);

        // Another chat may be making a worktree with the same name at this moment (two chats sent the same first message):
        // git refuses the second (the name is taken, or a lock is held), and it tries the next name.
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var attempts = 1; ; attempts++)
        {
            // Every branch under the prefix at once, rather than one git call per candidate.
            var listed = await Git(repo, ["for-each-ref", "--format=%(refname)", "refs/heads/" + branchPrefix]);
            var branches = new HashSet<string>(
                listed.Output.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(Trimmed),
                StringComparer.OrdinalIgnoreCase);
            var name = AutoWorktree.UniqueName(slug, candidate =>
                claimed.Contains(candidate)
                || branches.Contains($"refs/heads/{branchPrefix}{candidate}")
                || Directory.Exists(Path.Combine(container, candidate)));
            var branch = branchPrefix + name;
            var path = Path.Combine(container, name);
            var added = await Git(repo, ["worktree", "add", "-b", branch, path, baseBranch]);
            if (added.Code == 0) return new WorktreeRef(repo, path, branch, baseBranch);
            var output = Trimmed(added.Output);
            if (attempts >= 5 || !(output.Contains("already exists", StringComparison.Ordinal) || output.Contains(".lock", StringComparison.Ordinal)))
                throw new WorktreeException("Couldn't create the worktree: " + output);
            claimed.Add(name);
        }
    }

    // MARK: Status

    public async Task<WorktreeStatus> Status(WorktreeRef reference)
    {
        if (!Directory.Exists(reference.WorktreePath)) return new WorktreeStatus(Exists: false);
        var ahead = 0;
        var behind = 0;
        var counts = await Git(reference.WorktreePath, ["rev-list", "--left-right", "--count", $"{reference.BaseBranch}...{reference.Branch}"]);
        if (counts.Code == 0)
        {
            var parts = Trimmed(counts.Output).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2)
            {
                int.TryParse(parts[0], out behind);
                int.TryParse(parts[1], out ahead);
            }
        }
        var changes = new List<string>();
        var status = await Git(reference.WorktreePath, ["status", "--porcelain"]);
        if (status.Code == 0)
            changes = status.Output.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        return new WorktreeStatus(ahead, behind, changes);
    }

    /// <summary>Commit everything in the worktree, so it can merge.</summary>
    public async Task CommitAll(WorktreeRef reference, string message)
    {
        var add = await Git(reference.WorktreePath, ["add", "-A"]);
        if (add.Code != 0) throw new WorktreeException("git add failed: " + Trimmed(add.Output));
        var commit = await Git(reference.WorktreePath, ["commit", "-m", message]);
        if (commit.Code != 0) throw new WorktreeException("git commit failed: " + Trimmed(commit.Output));
    }

    // MARK: Merge

    /// <summary>Merge the worktree's branch into its base branch, in the main checkout. <paramref name="fastForward"/> lets
    /// git move the base up to the branch when it can (an automatic merge after a turn shouldn't add a merge commit each
    /// time); otherwise there is always a merge commit.</summary>
    public async Task<WorktreeMergeOutcome> Merge(WorktreeRef reference, string title, bool fastForward = false)
    {
        var current = await Status(reference);
        if (!current.Exists) return new WorktreeMergeOutcome.Refused("The worktree folder is gone: " + reference.WorktreePath);
        if (current.IsDirty) return new WorktreeMergeOutcome.Refused("The worktree has uncommitted changes. Commit them before merging.");
        if (current.Ahead == 0) return new WorktreeMergeOutcome.NothingToMerge();

        var head = await Git(reference.RepoPath, ["symbolic-ref", "--quiet", "--short", "HEAD"]);
        var onBranch = Trimmed(head.Output);
        if (head.Code != 0 || onBranch != reference.BaseBranch)
        {
            var where = head.Code == 0 ? $"“{onBranch}”" : "a detached HEAD";
            return new WorktreeMergeOutcome.Refused(
                $"The main checkout is on {where}, not “{reference.BaseBranch}”. Switch it to “{reference.BaseBranch}” and try again.");
        }
        var dirty = await Git(reference.RepoPath, ["status", "--porcelain", "--untracked-files=no"]);
        if (dirty.Code != 0) return new WorktreeMergeOutcome.Refused("Couldn't read the main checkout: " + Trimmed(dirty.Output));
        if (Trimmed(dirty.Output).Length > 0)
            return new WorktreeMergeOutcome.Refused("The main checkout has uncommitted changes. Commit or stash them, then try again.");

        var oneLine = title.Split('\n').FirstOrDefault() ?? title;
        var merged = await Git(reference.RepoPath,
            ["merge", fastForward ? "--ff" : "--no-ff", "--no-edit", "-m", $"Merge {reference.Branch}: {oneLine}", reference.Branch]);
        if (merged.Code == 0) return new WorktreeMergeOutcome.Merged(current.Ahead);

        var unmerged = await Git(reference.RepoPath, ["diff", "--name-only", "--diff-filter=U"]);
        var files = unmerged.Output.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        var inProgress = await Git(reference.RepoPath, ["rev-parse", "--verify", "--quiet", "MERGE_HEAD"]);
        if (inProgress.Code == 0)
        {
            await Git(reference.RepoPath, ["merge", "--abort"]);
            return new WorktreeMergeOutcome.Conflict(files);
        }
        return new WorktreeMergeOutcome.Refused("git merge failed: " + Trimmed(merged.Output));
    }

    // MARK: Clean up

    /// <summary>Remove a merged worktree and its branch. Refuses to lose work: git won't remove a dirty worktree or delete an
    /// unmerged branch.</summary>
    public async Task CleanUp(WorktreeRef reference)
    {
        if (Directory.Exists(reference.WorktreePath))
        {
            var removed = await Git(reference.RepoPath, ["worktree", "remove", reference.WorktreePath]);
            if (removed.Code != 0) throw new WorktreeException("Couldn't remove the worktree: " + Trimmed(removed.Output));
        }
        await Git(reference.RepoPath, ["worktree", "prune"]);
        var deleted = await Git(reference.RepoPath, ["branch", "-d", reference.Branch]);
        if (deleted.Code != 0)
            throw new WorktreeException($"Removed the worktree, but kept branch “{reference.Branch}”: {Trimmed(deleted.Output)}");
    }

    /// <summary>Throw the work away: force-remove the worktree and force-delete its branch. Only for an explicit, confirmed
    /// "discard".</summary>
    public async Task Discard(WorktreeRef reference)
    {
        if (Directory.Exists(reference.WorktreePath))
        {
            var removed = await Git(reference.RepoPath, ["worktree", "remove", "--force", reference.WorktreePath]);
            if (removed.Code != 0) throw new WorktreeException("Couldn't remove the worktree: " + Trimmed(removed.Output));
        }
        await Git(reference.RepoPath, ["worktree", "prune"]);
        await Git(reference.RepoPath, ["branch", "-D", reference.Branch]);
    }
}
