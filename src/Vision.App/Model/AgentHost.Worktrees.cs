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
    private readonly GitWorktrees _worktrees = new();
    private readonly Dictionary<string, WorktreeRef> _chatWorktrees = new(StringComparer.Ordinal);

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
            reference = await _worktrees.Create(repo, title ?? "chat");
        }
        catch (WorktreeException error)
        {
            Broadcast(error.Message, error: true);
            return null;
        }
        var vm = NewSession(reference.WorktreePath, PermissionPreset.WorkspaceWrite);
        RenameSession(vm.Id, title ?? $"Worktree · {Path.GetFileName(reference.WorktreePath)}");
        lock (_chatWorktrees) _chatWorktrees[vm.Id] = reference;
        Log.SetWorktree(vm.Id, reference);
        var text = $"🌿 This chat works in its own worktree: {reference.WorktreePath}, on branch “{reference.Branch}” cut from " +
                   $"“{reference.BaseBranch}”. Nothing here touches the main checkout until you merge it back. When the work is done, " +
                   "Merge back (in the chat's menu) puts the branch in and removes the worktree.";
        vm.Note(text);
        Log.RecordItem(vm.Id, "notice", text);
        WorktreesChanged?.Invoke();
        return vm;
    }

    /// <summary>Raised when a chat's worktree changes (made, merged, discarded).</summary>
    public event Action? WorktreesChanged;

    /// <summary>What the worktree holds that its base doesn't, for the chat's menu and the merge confirmation.</summary>
    public Task<WorktreeStatus> WorktreeStatusFor(string sessionId) =>
        WorktreeFor(sessionId) is { } reference ? _worktrees.Status(reference) : Task.FromResult(new WorktreeStatus(Exists: false));

    /// <summary>
    /// Merge the chat's branch back into the branch it was cut from, then remove the worktree and its branch. Refuses — with
    /// the reason — when the main checkout isn't on the right branch, is dirty, or the merge conflicts (which is aborted, so
    /// nothing is left half-merged).
    /// </summary>
    public async Task MergeWorktreeAsync(SessionVM vm)
    {
        // One merge at a time: the worktree chats of a repository (and their automatic merges) share its main checkout.
        await _mergeGate.WaitAsync();
        try
        {
            await MergeWorktreeNowAsync(vm);
        }
        finally
        {
            _mergeGate.Release();
        }
    }

    private async Task MergeWorktreeNowAsync(SessionVM vm)
    {
        if (WorktreeFor(vm.Id) is not { } reference) return;
        if (WorkingInWorktree(vm)) return;
        var status = await _worktrees.Status(reference);
        // A message sent while git looked (or the chat deleted): the chat is working in that folder now, so it stays.
        if (Session(vm.Id) is null || WorktreeFor(vm.Id) != reference || WorkingInWorktree(vm)) return;
        if (status.Exists && status.IsDirty)
        {
            // Commit what the chat changed first, so the merge has something to carry.
            try
            {
                await _worktrees.CommitAll(reference, $"Vision: {TextUtil.Prefix(vm.Title, 60)}");
                status = await _worktrees.Status(reference);
            }
            catch (WorktreeException error)
            {
                Report(vm, error.Message, error: true);
                return;
            }
        }
        var outcome = await _worktrees.Merge(reference, vm.Title);
        switch (outcome)
        {
            case WorktreeMergeOutcome.Merged merged:
                try
                {
                    await _worktrees.CleanUp(reference);
                    Unrecord(vm.Id);
                }
                catch (WorktreeException error)
                {
                    Report(vm, $"Merged {merged.Commits} commit(s) into “{reference.BaseBranch}”, but the worktree stayed: {error.Message}");
                    return;
                }
                Report(vm, $"🌿 Merged {merged.Commits} commit{(merged.Commits == 1 ? "" : "s")} from “{reference.Branch}” into " +
                           $"“{reference.BaseBranch}” and removed the worktree. This chat's folder is gone; its transcript stays.");
                WorktreesChanged?.Invoke();
                return;
            case WorktreeMergeOutcome.NothingToMerge:
                try
                {
                    await _worktrees.CleanUp(reference);
                }
                catch (WorktreeException error)
                {
                    Report(vm, "Nothing to merge, but the worktree stayed: " + error.Message, error: true);
                    return;
                }
                Unrecord(vm.Id);
                Report(vm, $"🌿 “{reference.Branch}” had nothing “{reference.BaseBranch}” doesn't already have, so the worktree was removed.");
                WorktreesChanged?.Invoke();
                return;
            case WorktreeMergeOutcome.Refused refused:
                Report(vm, "Didn't merge: " + refused.Why, error: true);
                return;
            case WorktreeMergeOutcome.Conflict conflict:
                Report(vm, "Didn't merge: the branch conflicts with “" + reference.BaseBranch + "” in " +
                           string.Join(", ", conflict.Files) + ". The merge was aborted, so nothing changed. Reconcile by hand and try again.",
                       error: true);
                return;
        }
    }

    /// <summary>Throw the worktree away (the work in its branch too), on an explicit, confirmed discard.</summary>
    public async Task DiscardWorktreeAsync(SessionVM vm)
    {
        if (WorktreeFor(vm.Id) is not { } reference || WorkingInWorktree(vm)) return;
        await _mergeGate.WaitAsync();
        try
        {
            // Asked again once it's this one's turn: a message may have been sent meanwhile.
            if (Session(vm.Id) is null || WorktreeFor(vm.Id) != reference || WorkingInWorktree(vm)) return;
            await _worktrees.Discard(reference);
            Unrecord(vm.Id);
            Report(vm, $"🌿 Discarded the worktree and branch “{reference.Branch}”. The main checkout was never touched.");
            WorktreesChanged?.Invoke();
        }
        catch (WorktreeException error)
        {
            Report(vm, "Couldn't discard the worktree: " + error.Message, error: true);
        }
        finally
        {
            _mergeGate.Release();
        }
    }

    /// <summary>The chat is working in its worktree right now: its folder isn't merged away or removed under it (said in the
    /// chat).</summary>
    private bool WorkingInWorktree(SessionVM vm)
    {
        if (!vm.Running && !_runs.ContainsKey(vm.Id)) return false;
        Report(vm, "This chat is working in its worktree right now. Merge or discard it once the turn is done.", error: true);
        return true;
    }

    /// <summary>The chat no longer has a worktree (merged away or discarded): in memory and in its stored record.</summary>
    private void Unrecord(string sessionId)
    {
        lock (_chatWorktrees) _chatWorktrees.Remove(sessionId);
        Log.SetWorktree(sessionId, null);
    }

    /// <summary>Forget a worktree chat's record (its chat was deleted): the folder stays, so nothing in it is lost.</summary>
    public void ForgetWorktree(string sessionId)
    {
        lock (_chatWorktrees) _chatWorktrees.Remove(sessionId);
        WorktreesChanged?.Invoke();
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
