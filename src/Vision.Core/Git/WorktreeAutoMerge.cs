namespace Vision.Core;

// MARK: - Auto-merge for a worktree chat
//
// A worktree chat with "Auto-merge" checked merges its branch back into the branch it was cut from after every turn or goal
// that finishes, so committed work lands without a trip to Merge This Chat's Worktree…. The same conservative rules as the
// manual merge apply — only into the base branch, only while the main checkout is on it and clean, a conflict is aborted and
// reported — with two differences that suit doing it unattended:
//   • git fast-forwards when it can (no merge commit per turn), and makes a merge commit when the base branch has moved on
//   • untracked files in the worktree (build output) don't hold it up; uncommitted edits to tracked files skip the merge until
//     they're committed
// It never forces and never pushes. The same results and the same words as Vision for macOS (AutoMerge.swift). (Not to be
// confused with <see cref="Vision.Core.AutoMerge"/>, the project switch that tells the agent itself to merge.)

/// <summary>What one automatic merge did (<see cref="GitWorktrees.AutoMerge"/>).</summary>
public abstract record WorktreeAutoMergeResult
{
    /// <summary>The branch has no commits the base lacks: nothing happened.</summary>
    public sealed record NothingToMerge : WorktreeAutoMergeResult;
    /// <summary>The base branch was moved up to the work branch.</summary>
    public sealed record FastForwarded(int Commits) : WorktreeAutoMergeResult;
    /// <summary>The base branch had moved on, so a merge commit joined the two.</summary>
    public sealed record MergeCommit(int Commits) : WorktreeAutoMergeResult;
    /// <summary>Tracked files have uncommitted edits: merging part of the work could mislead.</summary>
    public sealed record SkippedUncommitted(int Files) : WorktreeAutoMergeResult;
    /// <summary>Not attempted; the reason is user-facing. Nothing changed.</summary>
    public sealed record Refused(string Why) : WorktreeAutoMergeResult;
    /// <summary>Conflicted and was aborted. Nothing changed.</summary>
    public sealed record Conflict(IReadOnlyList<string> Files) : WorktreeAutoMergeResult
    {
        // Two results with the same files are the same result (a list compares by reference otherwise).
        public bool Equals(Conflict? other) => other is not null && Files.SequenceEqual(other.Files);
        public override int GetHashCode() => Files.Aggregate(17, (hash, file) => hash * 31 + file.GetHashCode());
    }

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
            SkippedUncommitted s => $"🔀 Auto-merge waited: {s.Files} file{(s.Files == 1 ? " has" : "s have")} uncommitted changes in the worktree. " +
                                    $"Commit them (or ask the agent to) and the next finished turn merges into {baseBranch}.",
            Refused r => $"🔀 Auto-merge didn't run: {r.Why}",
            Conflict c => $"🔀 Auto-merge stopped: merging {branch} into {baseBranch} conflicts" +
                          (c.Files.Count == 0 ? "" : " (" + string.Join(", ", c.Files.Take(6)) + (c.Files.Count > 6 ? ", …" : "") + ")") +
                          $". The merge was aborted, so {baseBranch} is unchanged. Ask the agent to merge {baseBranch} into this branch " +
                          "and resolve the conflicts; the next finished turn merges again.",
            _ => null,
        };
    }
}

/// <summary>The words of a worktree chat's Auto-merge checkbox.</summary>
public static class WorktreeAutoMerge
{
    /// <summary>The checkbox's tooltip ({0}: the base branch).</summary>
    public const string Help =
        "After every turn or goal that finishes, merge this branch's commits into {0} — fast-forward when possible, otherwise a " +
        "merge commit. Conflicts are aborted and reported; nothing is forced or pushed.";

    /// <summary>What the chat says when a turn finished while its background agents still work.</summary>
    public const string WaitsForBackgroundAgents = "🔀 Auto-merge waits until this chat's background agents are done.";

    /// <summary>What the chat says when Stop came while its merge was waiting.</summary>
    public const string StoppedWhileWaiting =
        "🔀 Auto-merge didn't run: the chat was stopped while it waited. The next finished turn merges what is committed.";

    /// <summary>What the chat says when it carried on by itself and its reply reports an error.</summary>
    public const string ReplyReportsAnError =
        "🔀 Auto-merge didn't run: the reply reports an error. The next finished turn merges what is committed.";

    /// <summary>Whether a turn or goal that ended this way is merged: it finished by itself (not stopped, blocked, paused at the turn
    /// cap, going in circles or stopped short) and no check of it failed. A goal accepted with a check still failing isn't.</summary>
    /// <param name="uncheckedReply">The closing words of a turn nothing checked (the chat carrying on after its background agents),
    /// checked here as a prompt's are; null for any other turn.</param>
    public static bool MergesAfter(bool finished, PromptOutcome outcome, string? uncheckedReply = null) =>
        finished && outcome == PromptOutcome.Completed && !ReportsAnError(uncheckedReply);

    /// <summary>The closing words of a turn nothing checked report an error.</summary>
    public static bool ReportsAnError(string? uncheckedReply) => uncheckedReply is not null && TurnValidation.ReportedError(uncheckedReply) is not null;

    public static string HelpFor(WorktreeRef reference) => string.Format(System.Globalization.CultureInfo.InvariantCulture, Help, reference.BaseBranch);

    /// <summary>What a worktree chat with Auto-merge on is told in its system prompt (in place of the project's Auto-merge
    /// section): the app merges, so the agent commits and leaves merging and pushing alone. Windows only; the Mac says nothing.</summary>
    public static string PromptSection(WorktreeRef reference) =>
        "--- Auto-merge ---\n" +
        $"Vision merges this chat's worktree branch “{reference.Branch}” into “{reference.BaseBranch}” by itself after each turn or goal " +
        $"that finishes. Commit finished work on this branch; don't merge it into “{reference.BaseBranch}” or push it yourself.";
}
