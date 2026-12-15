namespace Vision.Core;

/// <summary>The "Auto-merge" switch on a project (code mode's project status bar): when it is on, the agent finishes code
/// work by merging it — turning on auto-merge for a pull request it opens, or merging its local branch into the branch it
/// came from once the tests pass. The agent only learns about it from the system prompt, and only while the switch is on;
/// merging and pushing still go through the permission gates like any other outward action.</summary>
public static class AutoMerge
{
    /// <summary>What the switch is called, in the status bar and in the prompt.</summary>
    public const string Name = "Auto-merge";

    /// <summary>The status bar's tooltip for the switch.</summary>
    public const string Help =
        "Auto-merge: when the agent finishes code work in this project, it merges it. A pull request it opens gets " +
        "auto-merge turned on (it merges once the checks pass); work on a local branch is merged into the branch it came from " +
        "once the tests pass. Pushing and merging still ask for your permission, as any outward action does. Off by default.";

    /// <summary>The system prompt section for the switch.</summary>
    public const string PromptSection =
        "--- Auto-merge ---\n" +
        "Auto-merge is on for this project: when you finish work on code here, merge it rather than leaving it for the person.\n" +
        "- When you open a pull request, turn on auto-merge for it with `gh pr merge --auto` and a merge method the repository " +
        "allows (`--squash`, `--merge` or `--rebase`; `gh repo view --json squashMergeAllowed,mergeCommitAllowed,rebaseMergeAllowed` " +
        "says which). GitHub merges it once the required checks pass.\n" +
        "- When you work on a local branch with no pull request, merge it into the branch it came from once the work is done and " +
        "the tests pass, then say which branch it went into.\n" +
        "- Only merge work that builds and passes its tests. Never force-push, never skip required reviews or branch protection " +
        "(no `--admin`), and leave it unmerged if anything failed — say why.\n" +
        "- Pushing and merging are outward actions: they go through this chat's permission checks like any other command. If one " +
        "is declined, stop there and say what is left to merge.";

    /// <summary>The section to add to a chat's system prompt, or null: the switch is off, or the chat is in Plan mode (which
    /// changes nothing, so it merges nothing).</summary>
    public static string? SectionFor(bool on, PermissionPreset preset) =>
        on && preset != PermissionPreset.Plan ? PromptSection : null;

    /// <summary>The system prompt with the section added when it applies; otherwise <paramref name="prompt"/> unchanged.</summary>
    public static string AddTo(string prompt, bool on, PermissionPreset preset) =>
        SectionFor(on, preset) is { } section ? prompt + "\n\n" + section : prompt;
}
