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

/// <summary>Where a worktree chat lives. Stored with the chat (its log's <c>worktree</c>: repoPath, worktreePath, branch,
/// baseBranch, createdAt, autoMerge — the Mac's keys).</summary>
public sealed record WorktreeRef(string RepoPath, string WorktreePath, string Branch, string BaseBranch)
{
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;
    /// <summary>Merge the branch into its base by itself after every turn or goal that finishes (see
    /// <see cref="GitWorktrees.AutoMerge"/>). Null (off) in older chats; written as true or not at all.</summary>
    public bool? AutoMerge { get; init; }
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
public sealed class GitWorktrees
{
    public GitWorktrees(GitSync.Runner? runner = null) => Run = runner ?? GitSync.ProcessRunner();

    public GitSync.Runner Run { get; }
    public double Timeout { get; init; } = 60;

    private Task<(int Code, string Output)> Git(string cwd, IReadOnlyList<string> args) => Run(cwd, args, Timeout, CancellationToken.None);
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

    /// <summary>The other way round, from the path alone (the worktree may be gone): <c>/code/app</c> for
    /// <c>/code/app-worktrees/fix-login</c>, null for a folder that isn't in such a container.</summary>
    public static string? RepositoryOfWorktree(string folder)
    {
        const string suffix = "-worktrees";
        var trimmed = folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Path.GetDirectoryName(trimmed) is not { Length: > 0 } container) return null;
        var name = Path.GetFileName(container);
        if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) || name.Length <= suffix.Length) return null;
        if (Path.GetDirectoryName(container) is not { Length: > 0 } parent) return null;
        return Path.Combine(parent, name[..^suffix.Length]);
    }

    /// <summary>The branch prefix the manual flow's branches carry (File › New Chat in a Worktree…: the Mac's <c>dsh/</c>, kept so
    /// the two agree). A first message's worktree (Use worktree) uses <see cref="AutoWorktree.BranchPrefix"/> instead.</summary>
    public const string ManualBranchPrefix = "dsh";

    /// <summary>How many times a worktree is tried under the next free name when another chat took the name (or held a lock)
    /// at the same moment.</summary>
    public const int MaxCreateAttempts = 5;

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

    /// <summary>Cut a new branch and worktree from the branch the main checkout is on (the manual flow: <c>dsh/&lt;title&gt;</c>).</summary>
    public Task<WorktreeRef> Create(string folder, string title) => CreateNamed(folder, Slug(title), ManualBranchPrefix);

    /// <summary>A worktree for a chat's first message: the branch is named after the prompt, under <c>vision/</c> (see
    /// <see cref="AutoWorktree"/>).</summary>
    public Task<WorktreeRef> CreateForPrompt(string folder, string prompt) =>
        CreateNamed(folder, AutoWorktree.Slug(prompt), AutoWorktree.BranchPrefix);

    /// <summary>Cut <c>&lt;prefix&gt;/&lt;name&gt;</c> (or <c>&lt;name&gt;-2</c>… when that's taken, as a branch or as a folder) into
    /// <c>&lt;repo&gt;-worktrees\&lt;name&gt;</c>. Uncommitted changes in the checkout don't stop it: the worktree is cut from the last
    /// commit. (Its git runs to the end once started — <c>worktree add</c> changes the repository, and the shared runner never
    /// stops such a command part-way.)</summary>
    public async Task<WorktreeRef> CreateNamed(string folder, string slug, string branchPrefix)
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

        // Another chat may be making a worktree with the same name at this moment (two chats sent the same first message): git
        // refuses the second (the name is taken, or a lock is held), and it tries the next name.
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var attempts = 1; ; attempts++)
        {
            // Every branch under the prefix at once, rather than one git call per candidate.
            var listed = await Git(repo, ["for-each-ref", "--format=%(refname)", $"refs/heads/{branchPrefix}/"]);
            var branches = listed.Code != 0
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : listed.Output.Replace("\r\n", "\n").Split('\n').Select(Trimmed).Where(line => line.Length > 0)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var name = AutoWorktree.UniqueName(slug, candidate =>
                claimed.Contains(candidate)
                || AutoWorktree.IsReservedName(candidate)
                || branches.Contains($"refs/heads/{branchPrefix}/{candidate}")
                || Directory.Exists(Path.Combine(container, candidate)));
            var branch = $"{branchPrefix}/{name}";
            var path = Path.Combine(container, name);
            var added = await Git(repo, ["worktree", "add", "-b", branch, path, baseBranch]);
            if (added.Code == 0) return new WorktreeRef(repo, path, branch, baseBranch);
            var output = Trimmed(added.Output);
            if (attempts >= MaxCreateAttempts || !(output.Contains("already exists", StringComparison.Ordinal) || output.Contains(".lock", StringComparison.Ordinal)))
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

    /// <summary>Files in the worktree that <c>.gitignore</c> hides, other than build output and dependencies (<c>node_modules</c>,
    /// <c>bin</c>, <c>obj</c>, …). <see cref="Status"/> doesn't see them and <see cref="CleanUp"/>'s <c>git worktree remove</c> deletes
    /// them without asking, so a <c>.env.local</c> or a local fixtures folder would go with a worktree that looked clean. Empty when
    /// the folder is gone or git can't say.</summary>
    public async Task<IReadOnlyList<string>> IgnoredFiles(WorktreeRef reference)
    {
        if (!Directory.Exists(reference.WorktreePath)) return [];
        var listed = await Git(reference.WorktreePath, ["status", "--porcelain", "--ignored"]);
        return listed.Code != 0 ? [] : IgnoredWorthKeeping(listed.Output);
    }

    /// <summary>Folders that hold what a build or a package manager makes again: nothing in them is worth asking about. The
    /// Mac's list, plus what .NET and Visual Studio make on Windows (without them every .NET worktree would refuse to go).</summary>
    public static readonly IReadOnlySet<string> RebuiltFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".build", "build", "DerivedData", "dist", "target", ".next", ".nuxt", "out", "coverage",
        ".venv", "venv", "__pycache__", ".pytest_cache", ".mypy_cache", ".gradle", "Pods", ".swiftpm", ".cache",
        ".turbo", ".parcel-cache",
        "bin", "obj", ".vs", "packages", "TestResults",
    };

    /// <summary>Explorer's and Finder's own files: never worth keeping.</summary>
    private static readonly IReadOnlySet<string> ShellJunk = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".DS_Store", "Thumbs.db", "desktop.ini",
    };

    /// <summary>The ignored paths (<c>!! path</c> lines of <c>git status --porcelain --ignored</c>) outside
    /// <see cref="RebuiltFolders"/>, and not Finder's or Explorer's own files.</summary>
    public static IReadOnlyList<string> IgnoredWorthKeeping(string porcelain)
    {
        var kept = new List<string>();
        foreach (var line in porcelain.Replace("\r\n", "\n").Split('\n'))
        {
            if (!line.StartsWith("!! ", StringComparison.Ordinal)) continue;
            var path = line[3..];
            if (path.Length >= 2 && path.StartsWith('"') && path.EndsWith('"')) path = path[1..^1];
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || ShellJunk.Contains(parts[^1])) continue;
            if (parts.Any(RebuiltFolders.Contains)) continue;
            if (parts[^1].EndsWith(".pyc", StringComparison.Ordinal) || parts[^1].EndsWith(".o", StringComparison.Ordinal)) continue;
            kept.Add(path);
        }
        return kept;
    }

    /// <summary>Commit everything in the worktree, so it can merge.</summary>
    public async Task CommitAll(WorktreeRef reference, string message)
    {
        var add = await Git(reference.WorktreePath, ["add", "-A"]);
        if (add.Code != 0) throw new WorktreeException("git add failed: " + Trimmed(add.Output));
        var commit = await Git(reference.WorktreePath, ["commit", "-q", "-m", message]);
        if (commit.Code != 0) throw new WorktreeException("git commit failed: " + Trimmed(commit.Output));
    }

    // MARK: Merge

    /// <summary>Merge the worktree's branch into its base branch, in the main checkout. Always a merge commit, unless
    /// <paramref name="fastForward"/> lets git fast-forward when it can. <paramref name="ignoreUntracked"/> lets untracked files
    /// (build output) stay in the worktree; uncommitted changes to tracked files still refuse.</summary>
    public async Task<WorktreeMergeOutcome> Merge(WorktreeRef reference, string title, bool fastForward = false, bool ignoreUntracked = false)
    {
        var current = await Status(reference);
        if (!current.Exists) return new WorktreeMergeOutcome.Refused("The worktree folder is gone: " + reference.WorktreePath);
        var uncommitted = ignoreUntracked ? current.Changes.Where(line => !line.StartsWith("??", StringComparison.Ordinal)).ToList() : current.Changes;
        if (uncommitted.Count > 0) return new WorktreeMergeOutcome.Refused("The worktree has uncommitted changes. Commit them before merging.");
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
            ["merge", "-q", fastForward ? "--ff" : "--no-ff", "--no-edit", "-m", $"Merge {reference.Branch}: {oneLine}", reference.Branch]);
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

    /// <summary>Merge a worktree's committed work into its base branch, fast-forwarding when possible (Auto-merge, after a turn
    /// or goal that finished). The same conservative rules as <see cref="Merge"/>, with two differences that suit doing it
    /// unattended: git fast-forwards when it can, and untracked files in the worktree (build output) don't hold it up —
    /// uncommitted edits to tracked files skip the merge until they're committed. It never forces and never pushes.
    /// <paramref name="title"/> names the merge commit.</summary>
    public async Task<WorktreeAutoMergeResult> AutoMerge(WorktreeRef reference, string title)
    {
        var current = await Status(reference);
        if (!current.Exists) return new WorktreeAutoMergeResult.Refused("The worktree folder is gone: " + reference.WorktreePath);
        var tracked = current.Changes.Count(line => !line.StartsWith("??", StringComparison.Ordinal));
        if (tracked > 0) return new WorktreeAutoMergeResult.SkippedUncommitted(tracked);
        if (current.Ahead == 0) return new WorktreeAutoMergeResult.NothingToMerge();

        switch (await Merge(reference, title, fastForward: true, ignoreUntracked: true))
        {
            case WorktreeMergeOutcome.Refused refused:
                return new WorktreeAutoMergeResult.Refused(refused.Why);
            case WorktreeMergeOutcome.Conflict conflict:
                return new WorktreeAutoMergeResult.Conflict(conflict.Files);
            case WorktreeMergeOutcome.Merged merged:
                // A fast-forward leaves the base exactly at the branch's tip; a merge commit doesn't.
                var baseTip = await Git(reference.RepoPath, ["rev-parse", reference.BaseBranch]);
                var branchTip = await Git(reference.RepoPath, ["rev-parse", reference.Branch]);
                var same = baseTip.Code == 0 && branchTip.Code == 0 && Trimmed(baseTip.Output) == Trimmed(branchTip.Output);
                return same ? new WorktreeAutoMergeResult.FastForwarded(merged.Commits) : new WorktreeAutoMergeResult.MergeCommit(merged.Commits);
            default:
                return new WorktreeAutoMergeResult.NothingToMerge();
        }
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
