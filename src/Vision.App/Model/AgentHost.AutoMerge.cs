using System.Windows.Threading;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - Auto-merge for worktree chats
//
// The "Auto-merge" checkbox on a worktree chat's bar. When it is on, every turn or goal that finishes merges the chat's committed
// work into the branch it was cut from (GitWorktrees.AutoMerge: fast-forward when possible, a merge commit otherwise, abort on
// conflicts, never force or push) and says what happened in the chat. Stopped, failed, blocked and step-limited turns never
// merge, nor does one whose checks failed (a goal's too, and the chat carrying on by itself when its reply reports an error).
// Merges run one at a time across every chat (worktree chats of one repository share its main checkout), each checking again just
// before it runs. Git runs off the UI thread. The same behaviour and the same words as Vision for macOS
// (AppTransport+AutoMerge.swift).
//
// A finished turn's merge is due until it has been done. It waits for the chat's background agents, which are still changing the
// worktree, and what the chat has queued waits for it — the next task would otherwise start first, and the work of a task that
// finished could stay unmerged behind one that fails. Whatever ends such a wait looks again (a run ending, a background agent
// ending), so a merge that is due comes as soon as the chat is idle. Only a new turn takes it over (its own ending decides), and
// only Stop, switching Auto-merge off or the worktree going drops it. What the user sent too late for the finished turn to read is
// such a new turn, so it goes once the merge is done (AgentHost.SteeringKept.cs).
//
// A worktree chat's own switch replaces the project's Auto-merge switch (code mode's status bar, which only tells the agent to
// merge): its prompt says the app merges, so the agent commits and leaves merging and pushing alone. A new worktree chat's switch
// starts as its project's has it.
//
// The project's switch is kept for its repository (by its main checkout, as the Use worktree choice is), so a project opened at a
// folder inside a repository, or at one of its worktrees, shares it. One an earlier version kept under such a folder still counts.

public sealed partial class AgentHost
{
    /// <summary>Chats whose last turn finished and whose work is still to be merged.</summary>
    private readonly HashSet<string> _mergesDue = new(StringComparer.Ordinal);
    /// <summary>Chats whose merge is being done, or waits behind another chat's.</summary>
    private readonly HashSet<string> _merging = new(StringComparer.Ordinal);

    /// <summary>A turn or goal finished: its work is to be merged when the chat asks for that. The merge comes once the run has let go
    /// of the chat (<see cref="MergeWhenReady"/>) and its background agents are done.</summary>
    private void AutoMergeAfterTurn(SessionVM vm)
    {
        if (WorktreeFor(vm.Id) is not { AutoMerge: true }) return;
        _mergesDue.Add(vm.Id);
        if (BackgroundAgentsWorking(vm)) RecordWorktreeNote(vm, WorktreeAutoMerge.WaitsForBackgroundAgents);
    }

    /// <summary>The chat's background agents are still at work in its folder.</summary>
    private bool BackgroundAgentsWorking(SessionVM vm) =>
        vm.RunningBackgroundJobs.Count > 0 || (_backgroundPools.TryGetValue(vm.Id, out var pool) && pool.Running.Count > 0);

    /// <summary>The chat's finished work isn't merged yet, so its task list waits.</summary>
    private bool MergePending(SessionVM vm) =>
        _merging.Contains(vm.Id) || (_mergesDue.Contains(vm.Id) && WorktreeFor(vm.Id) is { AutoMerge: true });

    /// <summary>The chat's merge is due and nothing works in its worktree: not deleted or archived, Auto-merge still on, not already
    /// working on its next turn, and no background agent left.</summary>
    private bool ReadyToAutoMerge(SessionVM vm) =>
        _mergesDue.Contains(vm.Id) && !_shuttingDown && Sessions.Contains(vm) && WorktreeFor(vm.Id) is { AutoMerge: true }
        && !IsBusy(vm) && !BackgroundAgentsWorking(vm);

    /// <summary>Something a due merge may have waited for is over (a run, a background agent): do it if the chat is idle now. Called
    /// freely; a merge that still has to wait stays due.</summary>
    private void MergeWhenReady(string chatId)
    {
        if (_mergesDue.Contains(chatId)) _dispatcher.BeginInvoke(DispatcherPriority.Background, () => _ = MergeDueWorkAsync(chatId));
    }

    private async Task MergeDueWorkAsync(string chatId)
    {
        // (Again when it couldn't run after all and whatever stopped it is over by now, or when another turn finished meanwhile.)
        while (Session(chatId) is { } vm && ReadyToAutoMerge(vm) && _merging.Add(chatId))
        {
            var reference = WorktreeFor(chatId)!; // (it has one: it is ready)
            var began = false;
            WorktreeAutoMergeResult? result;
            try
            {
                result = await ExclusiveGit(async () =>
                {
                    // It may have waited behind another chat's merge: merge only if the chat is still ready for it.
                    if (!ReadyToAutoMerge(vm) || WorktreeFor(chatId) is not { } current) return null;
                    _mergesDue.Remove(chatId);
                    began = true;
                    reference = current;
                    var git = _worktrees;
                    var title = vm.Title;
                    return await Task.Run(() => git.AutoMerge(current, title));
                });
            }
            catch (Exception error)
            {
                // Said in the chat, and over: a merge that can't run must not hold the chat's task list for good. (Once it was under
                // way, what is due is a later turn's.)
                if (!began) _mergesDue.Remove(chatId);
                result = new WorktreeAutoMergeResult.Refused(error.Message);
            }
            finally
            {
                _merging.Remove(chatId);
            }
            if (result is null) continue;
            if (result.Notice(reference) is { } text && Sessions.Contains(vm)) RecordWorktreeNote(vm, text, error: result.IsProblem);
            await RefreshWorktreeStatusAsync(vm);
        }
    }

    /// <summary>Stop, while a merge was waiting: the chat's background agents end part-way, so what they left isn't merged now.</summary>
    private void DropDueMerge(string chatId)
    {
        if (_mergesDue.Remove(chatId) && !_shuttingDown && Session(chatId) is { } vm) RecordWorktreeNote(vm, WorktreeAutoMerge.StoppedWhileWaiting);
    }

    // MARK: The project's switch

    /// <summary>Auto-merge is on for <paramref name="folder"/>'s project: for its repository, or (as an earlier version kept it) for
    /// the folder itself.</summary>
    public bool AutoMergesFolder(string? folder) =>
        Config.AutoMerges(folder) || (RepoStateOf(folder) is (RepoState.Repository, { } main) && Config.AutoMerges(main));

    /// <summary>Turn Auto-merge on or off for <paramref name="folder"/>'s project: kept for its repository once that is known, for the
    /// folder until then (or when it isn't in one). Off also takes back what was kept for the folder itself.</summary>
    public void SetAutoMergeFor(string? folder, bool on)
    {
        var repository = RepoStateOf(folder) is (RepoState.Repository, { } main) ? main : null;
        Config.SetAutoMerge(repository ?? folder, on);
        if (!on && repository is not null) Config.SetAutoMerge(folder, false);
    }

    /// <summary>A new worktree chat's Auto-merge starts as its project's switch has it (<paramref name="project"/>: the folder it was
    /// started in, which may be one inside the repository).</summary>
    private WorktreeRef WithProjectAutoMerge(WorktreeRef reference, string? project) =>
        Config.AutoMerges(reference.RepoPath) || Config.AutoMerges(project) ? reference with { AutoMerge = true } : reference;

    /// <summary>Before a turn: find out which repository the chat's folder is in, when a switch may be kept there (a chat whose
    /// project hasn't been opened since Vision started).</summary>
    private async Task KnowAutoMergeProjectAsync(SessionVM vm)
    {
        if (Config.AutoMergeProjects.Count > 0 && WorktreeFor(vm.Id) is null && vm.WorkspacePath is { } folder
            && RepoStateOf(folder).State == RepoState.Unknown) await ResolveRepoAsync(folder);
    }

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
