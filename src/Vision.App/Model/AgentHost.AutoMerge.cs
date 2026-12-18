using System.Windows.Threading;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - Auto-merge for worktree chats
//
// The "Auto-merge" checkbox on a worktree chat's bar. When it is on, every turn or goal that finishes merges the chat's committed
// work into the branch it was cut from (GitWorktrees.AutoMerge: fast-forward when possible, a merge commit otherwise, abort on
// conflicts, never force or push) and says what happened in the chat. Stopped, failed, blocked and step-limited turns never
// merge, nor does one whose validation failed. Merges run one at a time across every chat (worktree chats of one repository share
// its main checkout), each checking again just before it runs. Git runs off the UI thread. The same behaviour and the same words
// as Vision for macOS (AppTransport+AutoMerge.swift).
//
// A worktree chat's own switch replaces the project's Auto-merge switch (code mode's status bar, which only tells the agent to
// merge): its prompt says the app merges, so the agent commits and leaves merging and pushing alone. A new worktree chat's switch
// starts as its repository's project switch has it.

public sealed partial class AgentHost
{
    /// <summary>A turn or goal finished: merge its work when the chat asks for that. Starts once the run has let go of the chat.</summary>
    private void AutoMergeAfterTurn(SessionVM vm)
    {
        if (WorktreeFor(vm.Id) is not { AutoMerge: true } reference) return;
        var title = vm.Title;
        var git = _worktrees;
        _dispatcher.BeginInvoke(DispatcherPriority.Background, async () =>
        {
            var result = await ExclusiveGit(async () =>
            {
                // It may have waited behind another chat's merge: merge only if the chat still asks for it — not deleted or
                // archived, the same worktree with Auto-merge still on, and not already working on its next turn.
                if (!Sessions.Contains(vm) || WorktreeFor(vm.Id) != reference || vm.Running) return null;
                return await Task.Run(() => git.AutoMerge(reference, title));
            });
            if (result is null) return;
            if (result.Notice(reference) is { } text && Sessions.Contains(vm)) RecordWorktreeNote(vm, text, error: result.IsProblem);
            await RefreshWorktreeStatusAsync(vm);
        });
    }

    /// <summary>Whether a turn that ended this way merges: a goal that completed, or a turn that finished by itself (not at the step
    /// limit, not stalled) whose validation didn't fail.</summary>
    private static bool FinishedForAutoMerge(bool finished, string? goal, PromptOutcome outcome) =>
        finished && (goal is not null ? outcome != PromptOutcome.NeedsYou : outcome == PromptOutcome.Completed);

    /// <summary>The chat's system prompt with its Auto-merge section: a worktree chat with its switch on hears that Vision merges
    /// for it; any other chat hears about its project's switch (<see cref="AutoMerge"/>). Plan mode changes nothing, so it merges
    /// nothing.</summary>
    private string WithAutoMerge(string prompt, SessionVM vm)
    {
        if (WorktreeFor(vm.Id) is { AutoMerge: true } reference)
            return vm.Preset == PermissionPreset.Plan ? prompt : prompt + "\n\n" + WorktreeAutoMerge.PromptSection(reference);
        return AutoMerge.AddTo(prompt, AutoMergeOn(vm), vm.Preset);
    }
}
