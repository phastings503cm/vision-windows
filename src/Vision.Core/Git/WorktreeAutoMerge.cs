namespace Vision.Core;

// MARK: - Auto-merge for worktree chats
//
// With Auto-merge on for a repository, a chat working in its own worktree has the app merge its branch back into the branch
// it was cut from after every turn that finishes with changes and with nothing failed, so the work lands without a trip to
// "Merge This Chat's Worktree…". The same conservative path as that merge — what the turn left uncommitted is committed first,
// the merge goes only into the base branch, only while the main checkout is on it and clean, and a conflict is aborted and
// reported — with one difference that suits doing it unattended: git fast-forwards when it can (no merge commit per turn), and
// makes a merge commit when the base branch has moved on. The worktree stays (the chat carries on in it). It never forces and
// never pushes. A chat that isn't in a worktree keeps the prompt behaviour (see AutoMerge).

/// <summary>What one automatic merge did.</summary>
public abstract record WorktreeAutoMergeResult
{
    /// <summary>The branch has nothing the base lacks: nothing happened.</summary>
    public sealed record NothingToMerge : WorktreeAutoMergeResult;
    /// <summary>The base branch was moved up to the work branch.</summary>
    public sealed record FastForwarded(int Commits) : WorktreeAutoMergeResult;
    /// <summary>The base branch had moved on, so a merge commit joined the two.</summary>
    public sealed record MergeCommit(int Commits) : WorktreeAutoMergeResult;
    /// <summary>Not attempted (or the commit before it failed); the reason is user-facing. Nothing was merged.</summary>
    public sealed record Refused(string Why) : WorktreeAutoMergeResult;
    /// <summary>Conflicted and was aborted. The base branch is unchanged.</summary>
    public sealed record Conflict(IReadOnlyList<string> Files) : WorktreeAutoMergeResult;

    /// <summary>True when the base branch now has the work.</summary>
    public bool Merged => this is FastForwarded or MergeCommit;

    /// <summary>True when the user should look (it didn't merge for a reason they can fix).</summary>
    public bool IsProblem => this is Refused or Conflict;

    /// <summary>The note posted into the chat; null when there's nothing worth saying.</summary>
    public string? Notice(WorktreeRef reference)
    {
        var branch = $"“{reference.Branch}”";
        var baseBranch = $"“{reference.BaseBranch}”";
        static string Commits(int n) => $"{n} commit{(n == 1 ? "" : "s")}";
        return this switch
        {
            NothingToMerge => null,
            FastForwarded f => $"🔀 Auto-merge: fast-forwarded {baseBranch} to {branch} ({Commits(f.Commits)}). Nothing was pushed.",
            MergeCommit m => $"🔀 Auto-merge: merged {branch} into {baseBranch} with a merge commit ({Commits(m.Commits)}). Nothing was pushed.",
            Refused r => "🔀 Auto-merge didn't run: " + r.Why,
            Conflict c => $"🔀 Auto-merge stopped: merging {branch} into {baseBranch} conflicts" +
                          (c.Files.Count == 0 ? "" : " (" + string.Join(", ", c.Files.Take(6)) + (c.Files.Count > 6 ? ", …" : "") + ")") +
                          $". The merge was aborted, so {baseBranch} is unchanged. Ask the agent to merge {baseBranch} into this branch " +
                          "and resolve the conflicts; the next finished turn merges again.",
            _ => null,
        };
    }
}

/// <summary>When the app merges a worktree chat's branch by itself.</summary>
public static class WorktreeAutoMerge
{
    /// <summary>True when a finished turn should be followed by an automatic merge: Auto-merge is on for the repository, the
    /// chat works in its own worktree, the turn completed with nothing failed (not stopped, not failed, not waiting on the
    /// person, no validation issue), its run got to the end of the work (<paramref name="finished"/>, see
    /// <see cref="Finished"/>), and the chat may change things (Plan mode changes nothing, so merges nothing). Whether the
    /// turn left anything to merge is the worktree's to say (<see cref="GitWorktrees.AutoMerge"/>).</summary>
    public static bool AfterTurn(bool autoMergeOn, bool inWorktree, PromptOutcome outcome, PermissionPreset preset, bool finished = true) =>
        autoMergeOn && inWorktree && outcome == PromptOutcome.Completed && finished && preset != PermissionPreset.Plan;

    /// <summary>Whether a turn's run got to the end of the work, as far as merging goes (Vision for macOS: <c>finished =
    /// !hitIterationLimit</c>). Cut off by the step limit, or stopped for repeating itself, it is mid-work whatever it said.
    /// A turn nothing validated (<paramref name="validated"/> false: the harness's own turn after background agents) is
    /// held to its closing words: one that reports a failure there isn't finished either.</summary>
    public static bool Finished(RunResult result, bool validated) =>
        !result.HitIterationLimit && !result.Stalled && (validated || TurnValidation.ReportedError(result.LastReplyText) is null);

    /// <summary>What the chat says when a turn that would merge ends while background agents it launched still work: their
    /// files are half-written, so nothing is committed until the turn that picks up their reports finishes.</summary>
    public const string WaitsForBackgroundAgents =
        "🔀 Auto-merge waits: this chat's background agents are still working. The turn that picks up their results merges it all.";
}

public sealed partial class GitWorktrees
{
    /// <summary>Merge a worktree's work into its base branch after a turn, fast-forwarding when possible: what is uncommitted
    /// is committed first (as Merge This Chat's Worktree does), then the same refusals as the manual merge. The worktree and
    /// its branch stay. <paramref name="title"/> names the commit and the merge.</summary>
    public async Task<WorktreeAutoMergeResult> AutoMerge(WorktreeRef reference, string title)
    {
        var current = await Status(reference);
        if (!current.Exists) return new WorktreeAutoMergeResult.Refused("The worktree folder is gone: " + reference.WorktreePath);
        if (!current.HasWork) return new WorktreeAutoMergeResult.NothingToMerge();
        if (current.IsDirty)
        {
            try
            {
                await CommitAll(reference, $"Vision: {TextUtil.Prefix(title.Split('\n')[0], 60)}");
            }
            catch (WorktreeException error)
            {
                return new WorktreeAutoMergeResult.Refused(error.Message);
            }
        }
        switch (await Merge(reference, title, fastForward: true))
        {
            case WorktreeMergeOutcome.NothingToMerge:
                return new WorktreeAutoMergeResult.NothingToMerge();
            case WorktreeMergeOutcome.Refused refused:
                return new WorktreeAutoMergeResult.Refused(refused.Why);
            case WorktreeMergeOutcome.Conflict conflict:
                return new WorktreeAutoMergeResult.Conflict(conflict.Files);
            case WorktreeMergeOutcome.Merged merged:
                // A fast-forward leaves the base exactly at the branch's tip; a merge commit doesn't.
                var baseTip = await Git(reference.RepoPath, ["rev-parse", reference.BaseBranch]);
                var branchTip = await Git(reference.RepoPath, ["rev-parse", reference.Branch]);
                var same = baseTip.Code == 0 && branchTip.Code == 0 && Trimmed(baseTip.Output) == Trimmed(branchTip.Output);
                return same
                    ? new WorktreeAutoMergeResult.FastForwarded(merged.Commits)
                    : new WorktreeAutoMergeResult.MergeCommit(merged.Commits);
            default:
                return new WorktreeAutoMergeResult.NothingToMerge();
        }
    }
}
