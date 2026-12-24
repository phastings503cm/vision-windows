using System.IO;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - A chat in its own worktree
//
// "New chat in a worktree": the chat works on an isolated copy of the repository — its own folder, its own branch, cut from
// whatever the main checkout is on — so two chats can work on the same project without stepping on each other. When the
// work is done the app offers to merge the branch back, remove the worktree, and archive the chat.
//
// The git layer is the core's (GitWorktrees); this is the app side: which chat has which worktree, the merge/clean-up flow,
// and what each of them says in the chat. The same behaviour and the same words as Vision for macOS.

public sealed partial class AgentHost
{
    private GitWorktrees _worktrees = new();
    private readonly Dictionary<string, WorktreeRef> _chatWorktrees = new(StringComparer.Ordinal);

    /// <summary>The worktree layer (tests give one over a scripted git).</summary>
    internal GitWorktrees Worktrees
    {
        get => _worktrees;
        set => _worktrees = value;
    }

    /// <summary>The worktree a chat works in (null for an ordinary chat).</summary>
    public WorktreeRef? WorktreeFor(string sessionId)
    {
        lock (_chatWorktrees) return _chatWorktrees.GetValueOrDefault(sessionId);
    }

    /// <summary>Every chat's worktree, for the window's "worktrees" list.</summary>
    public IReadOnlyDictionary<string, WorktreeRef> AllWorktrees
    {
        get { lock (_chatWorktrees) return new Dictionary<string, WorktreeRef>(_chatWorktrees); }
    }

    /// <summary>The chat works in <paramref name="reference"/> now (null: in no worktree any more): the record, the chat's own
    /// copy and its stored one, so it reopens the same way. The engine is made afresh next turn (its prompt's Auto-merge section
    /// follows the chat's switch).</summary>
    private void SetChatWorktree(SessionVM vm, WorktreeRef? reference)
    {
        lock (_chatWorktrees)
        {
            if (reference is null) _chatWorktrees.Remove(vm.Id);
            else _chatWorktrees[vm.Id] = reference;
        }
        vm.Worktree = reference;
        if (reference is null) vm.WorktreeStatus = null;
        // Switched off, or no worktree any more: nothing is to be merged by itself now.
        if (reference is not { AutoMerge: true }) _mergesDue.Remove(vm.Id);
        Log.SetWorktree(vm.Id, reference);
        _engineKeys.Remove(vm.Id);
        WorktreesChanged?.Invoke();
    }

    /// <summary>The same worktree (its Auto-merge switch aside).</summary>
    private static bool SameWorktree(WorktreeRef? a, WorktreeRef? b) =>
        a is not null && b is not null && a.Branch == b.Branch
        && string.Equals(a.WorktreePath, b.WorktreePath, StringComparison.OrdinalIgnoreCase);

    /// <summary>Turn the chat's Auto-merge on or off (the worktree bar's checkbox). Stored with the chat's worktree.</summary>
    public void SetWorktreeAutoMerge(SessionVM vm, bool on)
    {
        if (WorktreeFor(vm.Id) is not { } reference) return;
        var changed = reference with { AutoMerge = on ? true : null };
        if (changed == reference) return;
        SetChatWorktree(vm, changed);
    }

    /// <summary>
    /// Open a new chat in a worktree cut from the project at <paramref name="project"/> (or the open project). The chat's
    /// reporting comes back as what it says in the chat, since a worktree can't be made.
    /// </summary>
    public async Task<SessionVM?> NewWorktreeChatAsync(string? project = null, string? title = null)
    {
        var repo = project ?? Selected?.WorkspacePath;
        if (string.IsNullOrWhiteSpace(repo)) return null;
        WorktreeRef reference;
        try
        {
            var git = _worktrees;
            reference = await Task.Run(() => git.Create(repo, title ?? "chat"));
        }
        catch (Exception error) when (error is WorktreeException or IOException or UnauthorizedAccessException)
        {
            Broadcast(error.Message, error: true);
            return null;
        }
        // Its Auto-merge starts as its project's switch has it.
        reference = WithProjectAutoMerge(reference, repo);
        // A code chat like any other: it starts with Code mode's preset (full access, when that is on, never asks here either).
        // (Selected once it is a worktree chat: its prompt box is its own, not the one the repository's new chats share.)
        var vm = NewSession(reference.WorktreePath, Config.PresetFor(PresetSection.Code), select: false);
        RenameSession(vm.Id, title ?? $"Worktree · {Path.GetFileName(reference.WorktreePath)}", title is null ? TitleSource.Auto : TitleSource.User);
        SetChatWorktree(vm, reference);
        SelectedId = vm.Id;
        vm.WorktreeStatus = new WorktreeStatus();
        var text = $"🌿 This chat works in its own worktree: {reference.WorktreePath}, on branch “{reference.Branch}” cut from " +
                   $"“{reference.BaseBranch}”. Nothing here touches the main checkout until you merge it back. When the work is done, " +
                   "Merge back (in the chat's menu) puts the branch in and removes the worktree.";
        vm.Note(text);
        Log.RecordItem(vm.Id, "notice", text);
        return vm;
    }

    /// <summary>Raised when a chat's worktree changes (made, merged, discarded).</summary>
    public event Action? WorktreesChanged;

    /// <summary>Raised when a worktree chat that couldn't be archived (it holds work, or files .gitignore hides) should open Merge
    /// This Chat's Worktree… instead.</summary>
    public event Action<SessionVM>? FinishWorktreeRequested;

    /// <summary>What the worktree holds that its base doesn't, for the chat's menu and the merge confirmation.</summary>
    public Task<WorktreeStatus> WorktreeStatusFor(string sessionId)
    {
        if (WorktreeFor(sessionId) is not { } reference) return Task.FromResult(new WorktreeStatus(Exists: false));
        var git = _worktrees;
        return Task.Run(() => git.Status(reference));
    }

    /// <summary>Read the worktree's status again (in the background), for the worktree bar: after a turn, a merge, or when the chat
    /// is opened. Call it on the UI thread.</summary>
    public async Task RefreshWorktreeStatusAsync(SessionVM vm)
    {
        if (WorktreeFor(vm.Id) is not { } reference) return;
        var git = _worktrees;
        WorktreeStatus status;
        try
        {
            status = await Task.Run(() => git.Status(reference));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return;
        }
        if (SameWorktree(WorktreeFor(vm.Id), reference)) vm.WorktreeStatus = status;
    }

    // MARK: One git job at a time in a main checkout

    /// <summary>Merges, discards and archive clean-ups run one after another, across every chat: worktree chats of one repository
    /// share its main checkout, two merges into it would race on its index, and one's <c>merge --abort</c> could undo the other's.</summary>
    private readonly SemaphoreSlim _mainCheckoutGit = new(1, 1);

    /// <summary>Run <paramref name="work"/> once every git job asked for before it has finished.</summary>
    private async Task<T> ExclusiveGit<T>(Func<Task<T>> work)
    {
        await _mainCheckoutGit.WaitAsync();
        try
        {
            return await work();
        }
        finally
        {
            _mainCheckoutGit.Release();
        }
    }

    /// <summary>The chat is still the one whose worktree was asked about: not deleted or archived, the same worktree, and not
    /// working on a turn, or about to with what its last one never read (a merge waiting behind another one checks again before it
    /// runs).</summary>
    private bool StillReadyToMerge(SessionVM vm, WorktreeRef reference) =>
        Sessions.Contains(vm) && SameWorktree(WorktreeFor(vm.Id), reference) && !vm.Running && !_leftoverAfterMerge.Contains(vm.Id);

    public const string ChangedWhileWaitingNotice = "Didn't merge: the chat changed while it waited for another merge to finish.";

    /// <summary>
    /// Merge the chat's branch back into the branch it was cut from, then remove the worktree and its branch. Refuses — with
    /// the reason — when the main checkout isn't on the right branch, is dirty, or the merge conflicts (which is aborted, so
    /// nothing is left half-merged). One at a time with the other merges into a main checkout.
    /// </summary>
    public async Task MergeWorktreeAsync(SessionVM vm)
    {
        if (WorktreeFor(vm.Id) is not { } reference) return;
        var git = _worktrees;
        await ExclusiveGit(async () =>
        {
            if (!StillReadyToMerge(vm, reference))
            {
                Report(vm, ChangedWhileWaitingNotice, error: true);
                return false;
            }
            var title = vm.Title;
            var status = await Task.Run(() => git.Status(reference));
            if (!status.Exists)
            {
                // The folder went (removed by hand): there is nothing in it to merge. What is left is let go of as Vision for macOS's
                // Finish does — git forgets the worktree, and its branch goes only when the base already has it (`branch -d`
                // refuses otherwise, and then the chat keeps its worktree record so Discard Work… can still take the branch).
                try
                {
                    await Task.Run(() => git.CleanUp(reference));
                }
                catch (WorktreeException error)
                {
                    Report(vm, "Didn't merge: the worktree folder is gone. " + error.Message, error: true);
                    return false;
                }
                SetChatWorktree(vm, null);
                Report(vm, $"🌿 The worktree folder was already gone, so “{reference.Branch}” was removed.");
                return true;
            }
            if (status.IsDirty)
            {
                // Commit what the chat changed first, so the merge has something to carry.
                try
                {
                    await Task.Run(() => git.CommitAll(reference, $"Vision: {TextUtil.Prefix(title, 60)}"));
                }
                catch (WorktreeException error)
                {
                    Report(vm, error.Message, error: true);
                    return false;
                }
            }
            var outcome = await Task.Run(() => git.Merge(reference, title));
            switch (outcome)
            {
                case WorktreeMergeOutcome.Merged merged:
                    try
                    {
                        await Task.Run(() => git.CleanUp(reference));
                        SetChatWorktree(vm, null);
                    }
                    catch (WorktreeException error)
                    {
                        Report(vm, $"Merged {merged.Commits} commit(s) into “{reference.BaseBranch}”, but the worktree stayed: {error.Message}");
                        return true;
                    }
                    Report(vm, $"🌿 Merged {merged.Commits} commit{(merged.Commits == 1 ? "" : "s")} from “{reference.Branch}” into " +
                               $"“{reference.BaseBranch}” and removed the worktree. This chat's folder is gone; its transcript stays.");
                    return true;
                case WorktreeMergeOutcome.NothingToMerge:
                    try
                    {
                        await Task.Run(() => git.CleanUp(reference));
                    }
                    catch (WorktreeException error)
                    {
                        Report(vm, "Couldn't remove the worktree: " + error.Message, error: true);
                        return false;
                    }
                    SetChatWorktree(vm, null);
                    Report(vm, $"🌿 “{reference.Branch}” had nothing “{reference.BaseBranch}” doesn't already have, so the worktree was removed.");
                    return true;
                case WorktreeMergeOutcome.Refused refused:
                    Report(vm, "Didn't merge: " + refused.Why, error: true);
                    return false;
                case WorktreeMergeOutcome.Conflict conflict:
                    Report(vm, "Didn't merge: the branch conflicts with “" + reference.BaseBranch + "” in " +
                               string.Join(", ", conflict.Files) + ". The merge was aborted, so nothing changed. Reconcile by hand and try again.",
                           error: true);
                    return false;
                default:
                    return false;
            }
        });
        await RefreshWorktreeStatusAsync(vm);
    }

    /// <summary>Throw the worktree away (the work in its branch too), on an explicit, confirmed discard. One at a time with the
    /// merges into a main checkout: removing a branch takes its ref locks too.</summary>
    public async Task DiscardWorktreeAsync(SessionVM vm)
    {
        if (WorktreeFor(vm.Id) is not { } reference) return;
        var git = _worktrees;
        await ExclusiveGit(async () =>
        {
            if (!StillReadyToMerge(vm, reference))
            {
                Report(vm, "Didn't discard the worktree: the chat changed while it waited for a merge to finish.", error: true);
                return false;
            }
            try
            {
                await Task.Run(() => git.Discard(reference));
                SetChatWorktree(vm, null);
                Report(vm, $"🌿 Discarded the worktree and branch “{reference.Branch}”. The main checkout was never touched.");
                return true;
            }
            catch (WorktreeException error)
            {
                Report(vm, "Couldn't discard the worktree: " + error.Message, error: true);
                return false;
            }
        });
    }

    /// <summary>Forget a worktree chat's record (its chat was deleted): the folder stays, so nothing in it is lost. A first message
    /// still waiting on its worktree goes too.</summary>
    public void ForgetWorktree(string sessionId)
    {
        lock (_chatWorktrees) _chatWorktrees.Remove(sessionId);
        ForgetWaitingSend(sessionId);
        WorktreesChanged?.Invoke();
    }

    // MARK: Archiving a worktree chat

    /// <summary>
    /// Archive a worktree chat, taking its worktree and branch with it when they hold nothing the base branch lacks (Settings ›
    /// General › Clean up a worktree when its chat is archived). With anything to lose — commits or changes not on the base, or
    /// files .gitignore hides — nothing is removed or archived: the banner says why and Merge This Chat's Worktree… opens instead.
    /// Returns why it was archived, or null when it wasn't.
    /// </summary>
    public async Task<string?> ArchiveWorktreeChatAsync(SessionVM vm)
    {
        if (WorktreeFor(vm.Id) is not { } reference || vm.Running || _runs.ContainsKey(vm.Id)) return null;
        var git = _worktrees;
        var status = await Task.Run(() => git.Status(reference));
        if (status.Exists && status.HasWork)
        {
            Banner = $"“{reference.Branch}” has work that isn't on {reference.BaseBranch} yet, so it wasn't archived. " +
                     "Merge or discard it with Merge This Chat's Worktree…";
            FinishWorktreeRequested?.Invoke(vm);
            return null;
        }
        // Files .gitignore hides (a .env.local, local fixtures) don't count as work, but removing the worktree would delete them:
        // ask rather than archive.
        var ignored = await Task.Run(() => git.IgnoredFiles(reference));
        if (ignored.Count > 0)
        {
            var named = string.Join(", ", ignored.Take(4).Select(file => $"“{file}”")) + (ignored.Count > 4 ? $" and {ignored.Count - 4} more" : "");
            Banner = $"“{reference.Branch}” wasn't archived: its worktree holds files .gitignore hides ({named}), which removing it " +
                     "would delete. Copy what you need, then use Merge This Chat's Worktree…";
            FinishWorktreeRequested?.Invoke(vm);
            return null;
        }
        // A message sent while git looked: the chat is working in that folder now, so it stays.
        if (vm.Running || _runs.ContainsKey(vm.Id) || !Sessions.Contains(vm)) return null;
        var reason = status.Exists
            ? $"Archived; its worktree held nothing to merge, so {reference.Branch} was removed"
            : "Archived; its worktree folder was already gone";
        if (status.Exists)
        {
            // One git job at a time in the main checkout: `branch -d` racing another chat's merge would fail on its locks. Having
            // waited behind one, it checks again: a message sent meanwhile is working in that folder, so the chat and its worktree
            // stay (removing the worktree under a running turn would pull its folder away).
            var (skipped, failure) = await ExclusiveGit(async () =>
            {
                if (!StillReadyToMerge(vm, reference) || _runs.ContainsKey(vm.Id)) return (true, (string?)null);
                try
                {
                    await Task.Run(() => git.CleanUp(reference));
                    return (false, (string?)null);
                }
                catch (WorktreeException error)
                {
                    // CleanUp refuses rather than lose anything; what it kept stays on disk.
                    return (false, error.Message);
                }
            });
            if (skipped) return null;
            if (failure is not null) reason = "Archived; " + failure;
        }
        return ArchiveSession(vm.Id, reason) ? reason : null;
    }

    // MARK: Extra folders

    /// <summary>Add a folder this chat also works in (the Mac's "extra folders"): its instructions and skills load, and
    /// writes inside it count as writes inside the project.</summary>
    public void AddExtraFolder(SessionVM vm, string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return;
        var clean = Path.GetFullPath(folder);
        var folders = vm.ExtraFolders.ToList();
        if (folders.Any(f => string.Equals(Path.GetFullPath(f), clean,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))) return;
        folders.Add(clean);
        SetExtraFolders(vm, folders);
    }

    public void RemoveExtraFolder(SessionVM vm, string folder)
    {
        var folders = vm.ExtraFolders
            .Where(f => !string.Equals(Path.GetFullPath(f), Path.GetFullPath(folder),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            .ToList();
        SetExtraFolders(vm, folders);
    }

    private void SetExtraFolders(SessionVM vm, IReadOnlyList<string> folders)
    {
        vm.ExtraFolders = folders;
        Log.SetExtraFolders(vm.Id, folders);
        // The engine is built with them next turn (its permission policy and its instructions).
        _engines.Remove(vm.Id);
        _engineKeys.Remove(vm.Id);
        var text = folders.Count == 0
            ? "This chat works in its project folder alone again."
            : "This chat also works in:\n" + string.Join("\n", folders.Select(f => "  • " + f));
        vm.Note(text);
        Log.RecordItem(vm.Id, "notice", text);
        ExtraFoldersChanged?.Invoke();
    }

    /// <summary>Raised when a chat's extra folders change (the composer's chips follow it).</summary>
    public event Action? ExtraFoldersChanged;

    private void Report(SessionVM vm, string text, bool error = false)
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (Session(vm.Id) is not { } live) return;
            live.Note(text, error ? MessageRole.Error : MessageRole.Notice);
            Log.RecordItem(vm.Id, error ? "error" : "notice", text, isError: error);
        });
    }
}
