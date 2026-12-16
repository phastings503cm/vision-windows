using System.IO;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - "Use worktree": a fresh worktree for every new code chat
//
// The choice is kept per repository (by its main checkout, so a project opened at one of its own worktrees shares it). With it
// on, a new code chat's first message first makes a worktree and a branch named after that message (vision/fix-login-bug), and
// the chat moves into it before the message runs; until then the chat is an ordinary empty chat and the box above the composer
// can still turn it off. The message is kept (beside the chat, on disk) until it runs or goes back to the composer, so a quit
// while git works, or after it failed, doesn't lose it. When git can't make one, the message waits with the reason: send it in
// the checkout, try again, or take it back to edit — it never runs anywhere unasked.
//
// With Auto-merge on for the repository, a worktree chat's turn that finishes with changes and with nothing failed is merged
// back by the app itself (GitWorktrees.AutoMerge), one merge at a time; while it merges nothing new starts in the chat (a
// message, a queued task, the turn after background agents), and while background agents still work it waits for the turn
// that picks up their results. A chat that isn't in a worktree keeps the prompt behaviour. The rules are the core's
// (AutoWorktree, WorktreeAutoMerge); this is the app side. The same behaviour and words as Vision for macOS
// (AutoWorktreeSupport.swift, AppTransport.sendInNewWorktree).

public sealed partial class AgentHost
{
    /// <summary>What git said each folder's main checkout is (null: not in a repository). Keyed by <see cref="AppConfig.ProjectKey"/>.</summary>
    private readonly Dictionary<string, string?> _mainCheckouts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _resolvingCheckouts = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Chats whose worktree git is making now; Stop (or deleting the chat) cancels what follows it.</summary>
    private readonly Dictionary<string, CancellationTokenSource> _worktreeSetups = new(StringComparer.Ordinal);
    /// <summary>Merges, clean-ups and discards go one at a time: the worktree chats of a repository share its main checkout.</summary>
    private readonly SemaphoreSlim _mergeGate = new(1, 1);

    /// <summary>A chat moved into the worktree made for its first message (the app follows it there when it is on screen).</summary>
    public event Action<SessionVM>? WorktreeAttached;

    /// <summary>Git answered whether a folder is in a repository (the "Use worktree" box appears once it is known).</summary>
    public event Action? RepositoriesResolved;

    // MARK: Which repository

    /// <summary>The worktree chat whose worktree is <paramref name="folder"/>, if any.</summary>
    private WorktreeRef? ChatWorktreeAt(string folder) =>
        AllWorktrees.Values.FirstOrDefault(w => SamePath(w.WorktreePath, folder));

    /// <summary><paramref name="folder"/> is a chat's own worktree (following that chat there doesn't make it a recent project).</summary>
    public bool IsChatWorktree(string folder) => ChatWorktreeAt(folder) is not null;

    /// <summary>True / false once git has said whether <paramref name="folder"/> is in a repository; null until then (see
    /// <see cref="ResolveRepositoryAsync"/>).</summary>
    public bool? IsRepository(string folder)
    {
        if (ChatWorktreeAt(folder) is not null) return true;
        lock (_mainCheckouts) return _mainCheckouts.TryGetValue(AppConfig.ProjectKey(folder), out var main) ? main is not null : null;
    }

    /// <summary>Ask git (off the UI thread) which repository <paramref name="folder"/> is in, and remember it. Asked again each
    /// time, so a folder that has just become a repository is noticed.</summary>
    public async Task<string?> ResolveRepositoryAsync(string folder)
    {
        var key = AppConfig.ProjectKey(folder);
        lock (_mainCheckouts)
        {
            if (!_resolvingCheckouts.Add(key)) return _mainCheckouts.GetValueOrDefault(key);
        }
        try
        {
            var main = await Task.Run(() => _worktrees.MainCheckout(folder));
            var clean = main is null ? null : AppConfig.ProjectKey(main);
            bool changed;
            lock (_mainCheckouts)
            {
                changed = !_mainCheckouts.TryGetValue(key, out var known) || !string.Equals(known, clean, StringComparison.OrdinalIgnoreCase);
                _mainCheckouts[key] = clean;
            }
            if (changed) RepositoriesResolved?.Invoke();
            return clean;
        }
        finally
        {
            lock (_mainCheckouts) _resolvingCheckouts.Remove(key);
        }
    }

    /// <summary>The key the "Use worktree" choice for <paramref name="folder"/> is kept under: its main checkout once known (a
    /// chat's worktree counts as its repository), the folder until then; null for a folder that isn't in a repository.</summary>
    private string? WorktreeChoiceKey(string folder)
    {
        if (ChatWorktreeAt(folder) is { } worktree) return worktree.RepoPath;
        lock (_mainCheckouts)
        {
            if (_mainCheckouts.TryGetValue(AppConfig.ProjectKey(folder), out var main)) return main;
        }
        return folder;
    }

    /// <summary>New code chats in <paramref name="folder"/>'s repository start in a worktree of their own.</summary>
    public bool UsesWorktrees(string folder) => WorktreeChoiceKey(folder) is { } key && Config.UsesWorktrees(key);

    /// <summary>Tick or untick "Use worktree" for <paramref name="folder"/>'s repository (remembered for it).</summary>
    public void SetUsesWorktrees(string folder, bool on)
    {
        if (WorktreeChoiceKey(folder) is { } key) Config.SetUsesWorktrees(key, on);
    }

    /// <summary>The repository a project folder stands for, as git names it: a chat's worktree stands for the repository it
    /// was cut from, any other folder for its main checkout once git has said (<see cref="ResolveRepositoryAsync"/>), and for
    /// itself until then. The Auto-merge switch is kept under it, as "Use worktree" is, so a project opened at a subfolder of
    /// a repository (or by another spelling of its path) and the repository's worktree chats share one switch.</summary>
    public string RepositoryFor(string folder)
    {
        if (ChatWorktreeAt(folder) is { } worktree) return worktree.RepoPath;
        lock (_mainCheckouts)
        {
            return _mainCheckouts.TryGetValue(AppConfig.ProjectKey(folder), out var main) && main is not null ? main : folder;
        }
    }

    /// <summary>Auto-merge is on for <paramref name="folder"/>'s repository (<see cref="RepositoryFor"/>). A switch kept under
    /// the folder itself (turned on before git answered, or by an earlier build, which kept it per folder) counts too.</summary>
    public bool AutoMergesFolder(string folder) => Config.AutoMerges(RepositoryFor(folder)) || Config.AutoMerges(folder);

    /// <summary>Turn Auto-merge on or off for <paramref name="folder"/>'s repository. Off is off under the folder's own key too.</summary>
    public void SetAutoMergeFor(string folder, bool on)
    {
        Config.SetAutoMerge(RepositoryFor(folder), on);
        if (!on) Config.SetAutoMerge(folder, false);
    }

    /// <summary>Where a new code chat starts: the open project — except that with "Use worktree" on, one started while another
    /// chat's worktree is open starts in the repository itself (and gets a worktree of its own).</summary>
    public string? NewCodeChatFolder(string? project)
    {
        if (project is null) return null;
        return ChatWorktreeAt(project) is { } owner && Config.UsesWorktrees(owner.RepoPath) ? owner.RepoPath : project;
    }

    // MARK: The first message

    /// <summary>Anything said in this chat yet (the harness's own notices don't count). A chat whose timeline was never loaded
    /// counts by what is stored.</summary>
    public bool HasConversation(SessionVM vm) =>
        vm.Entries.OfType<MessageEntryVM>().Any(m => m.IsUser || m.IsAssistant)
        || (_transcripts.TryGetValue(vm.Id, out var transcript) && transcript.Count > 0)
        || Log.LoadItems(vm.Id).Any(r => r.Kind is "user" or "assistant");

    /// <summary>The chat's checkbox: offered on an empty code chat in a project that isn't already in a worktree.</summary>
    public bool OffersWorktreeChoice(SessionVM vm, bool codeChat) =>
        codeChat && vm.WorkspacePath is { } cwd && !vm.IsAgent && !IsAgentWorkspace(cwd) && WorktreeFor(vm.Id) is null
        && vm.WorktreeSetup is null && !vm.WorktreeOptOut && !HasConversation(vm);

    /// <summary>This message is a code chat's first, and its repository uses worktrees (see <see cref="AutoWorktree.ShouldCreate"/>).</summary>
    public bool NeedsNewWorktree(SessionVM vm, bool codeChat)
    {
        if (vm.WorkspacePath is not { } cwd) return false;
        var facts = new AutoWorktree.ChatFacts(
            IsCodeChat: codeChat, HasProject: !IsAgentWorkspace(cwd), IsAgent: vm.IsAgent,
            InWorktree: WorktreeFor(vm.Id) is not null, HasMessages: HasConversation(vm), OptedOut: vm.WorktreeOptOut);
        return AutoWorktree.ShouldCreate(UsesWorktrees(cwd), facts);
    }

    /// <summary>What the chat says when something is sent while its first message waits on its worktree (null: nothing waits).
    /// What was typed stays in the box.</summary>
    public static string? WorktreeHold(SessionVM vm) => vm.WorktreeSetup switch
    {
        WorktreeSetup.Creating => "This chat's worktree is still being made; your message is still in the box — send it once the first one is running.",
        WorktreeSetup.Failed => "Your first message is still waiting above the box: send it in your checkout, try the worktree again, or edit it.",
        _ when vm.AutoMerging => "Vision is merging this chat's work back (Auto-merge) — send again in a moment.",
        _ => null,
    };

    /// <summary>"Add to tasks" (Ctrl+Enter) on an empty "Use worktree" code chat that is free: the task would run at once as the
    /// chat's first message, in the checkout (a queued task is dispatched as it is), so the composer sends it instead — the
    /// worktree first, then the message there. False: queue it as usual (what is queued while the first message waits on its
    /// worktree runs after it, there).</summary>
    public bool FirstTaskMakesWorktree(SessionVM vm, string text, bool hasAttachments, bool codeChat) =>
        vm.WorktreeSetup is null && !vm.AutoMerging && !vm.Running && !_runs.ContainsKey(vm.Id) && !IsQueueRunning(vm.Id)
        && !_chatTasksPaused.ContainsKey(vm.Id) && Queue.NextTaskFor(vm.Id) is null
        && AutoWorktree.MessageMakesWorktree(text, hasAttachments) && NeedsNewWorktree(vm, codeChat);

    /// <summary>Make the chat's worktree in the background ("Creating worktree…" above the composer), move the chat into it,
    /// then run the message there. When git can't make one the message waits, with the reason, for the user to send it in the
    /// main checkout, try again, or take it back to edit.</summary>
    public void SendInNewWorktree(SessionVM vm, HeldMessage pending)
    {
        if (vm.WorkspacePath is not { } project) return;
        vm.WorktreeSetup = new WorktreeSetup.Creating(pending);
        KeepPending(vm, pending);
        var cts = new CancellationTokenSource();
        _worktreeSetups[vm.Id] = cts;
        _ = MakeWorktreeThenSendAsync(vm, project, pending, cts);
    }

    private async Task MakeWorktreeThenSendAsync(SessionVM vm, string project, HeldMessage pending, CancellationTokenSource cts)
    {
        var sessionId = vm.Id;
        WorktreeRef? made = null;
        string? failure = null;
        try
        {
            var prompt = AutoWorktree.NamingText(pending.Text);
            made = await Task.Run(() => _worktrees.CreateForPrompt(project, prompt));
        }
        catch (Exception error) when (error is WorktreeException or IOException or UnauthorizedAccessException or InvalidOperationException
                                          or System.ComponentModel.Win32Exception)
        {
            failure = error is WorktreeException ? error.Message : Describe(error);
        }
        finally
        {
            if (_worktreeSetups.TryGetValue(sessionId, out var current) && ReferenceEquals(current, cts)) _worktreeSetups.Remove(sessionId);
        }
        var stopped = cts.IsCancellationRequested;
        cts.Dispose();

        if (Session(sessionId) is null)
        {
            // Deleted while git worked: the fresh worktree holds nothing, so it goes too.
            if (made is not null) await CleanUpUnusedAsync(made);
            return;
        }
        if (made is null)
        {
            var reason = failure ?? "Git didn't say why.";
            vm.WorktreeSetup = new WorktreeSetup.Failed(reason, pending);
            // A chat that isn't on screen (one that runs while you look at another) says so where it will be seen.
            if (SelectedId != sessionId) Banner = $"“{vm.Title}” couldn't get a worktree: {reason} Its message is waiting in the chat.";
            return;
        }
        vm.WorktreeSetup = null;
        AttachWorktree(vm, made);
        if (stopped)
        {
            // Stopped while git worked: the chat keeps its worktree, and the message goes back to the box, whole.
            GiveBack(vm, pending);
            return;
        }
        _refusedWhileSwitching.Remove(sessionId);
        _ = Dispatch(vm, pending.Text, pending.Attachments);
        // The chat's model server started switching models while git worked: the message isn't run, so it goes back to the box
        // (the chat says why) rather than being lost.
        if (_refusedWhileSwitching.Remove(sessionId)) GiveBack(vm, pending);
        else KeepPending(vm, null);
    }

    /// <summary>Remove a worktree made for a chat that is gone (it holds nothing; `CleanUp` refuses rather than lose anything).</summary>
    private async Task CleanUpUnusedAsync(WorktreeRef reference)
    {
        await _mergeGate.WaitAsync();
        try
        {
            await Task.Run(() => _worktrees.CleanUp(reference));
        }
        catch (Exception error) when (error is WorktreeException or IOException or InvalidOperationException
                                          or System.ComponentModel.Win32Exception)
        {
            // What git kept stays on disk.
        }
        finally
        {
            _mergeGate.Release();
        }
    }

    /// <summary>The chat now works in <paramref name="reference"/>: its folder, the stored record, and an engine made afresh
    /// for the new folder.</summary>
    private void AttachWorktree(SessionVM vm, WorktreeRef reference)
    {
        vm.Cwd = reference.WorktreePath;
        lock (_chatWorktrees) _chatWorktrees[vm.Id] = reference;
        Log.Upsert(vm.Id, reference.WorktreePath, vm.Title, vm.Preset.RawValue());
        Log.SetWorktree(vm.Id, reference);
        _engines.Remove(vm.Id);
        _engineKeys.Remove(vm.Id);
        _systemPrompts.Remove(vm.Id);
        var text = $"🌿 This chat works in its own worktree: {reference.WorktreePath}, on branch “{reference.Branch}” cut from " +
                   $"“{reference.BaseBranch}”. Your checkout isn't touched. " +
                   (AutoMergeOn(vm)
                       ? $"Auto-merge is on: each turn that finishes with changes, and with nothing failed, is merged into “{reference.BaseBranch}”."
                       : "When the work is done, Merge This Chat's Worktree (in the Session menu) puts the branch back.");
        vm.Note(text);
        Log.RecordItem(vm.Id, "notice", text);
        WorktreesChanged?.Invoke();
        WorktreeAttached?.Invoke(vm);
    }

    /// <summary>After a worktree couldn't be made: run the waiting message in the project folder itself. Let go of only once
    /// it runs: when the chat's model server is switching models it is refused, and it keeps waiting above the box.</summary>
    public void SendInMainCheckout(SessionVM vm)
    {
        if (vm.WorktreeSetup is not WorktreeSetup.Failed failed) return;
        vm.WorktreeSetup = null;
        vm.WorktreeOptOut = true;
        _refusedWhileSwitching.Remove(vm.Id);
        _ = Dispatch(vm, failed.Pending.Text, failed.Pending.Attachments);
        if (_refusedWhileSwitching.Remove(vm.Id))
        {
            vm.WorktreeOptOut = false;
            vm.WorktreeSetup = failed;
            return;
        }
        KeepPending(vm, null);
    }

    /// <summary>After a worktree couldn't be made: ask git again.</summary>
    public void RetryWorktreeSend(SessionVM vm)
    {
        if (vm.WorktreeSetup is WorktreeSetup.Failed failed) SendInNewWorktree(vm, failed.Pending);
    }

    /// <summary>"Edit Message": the waiting message goes back to the composer, whole (its files and pictures with it).</summary>
    public void ReturnWorktreeSend(SessionVM vm)
    {
        if (vm.WorktreeSetup is not WorktreeSetup.Failed failed) return;
        vm.WorktreeSetup = null;
        GiveBack(vm, failed.Pending);
    }

    /// <summary>Hand a message back to the chat's composer. It stays kept on disk until the composer takes it.</summary>
    private static void GiveBack(SessionVM vm, HeldMessage message) => vm.ReturnedMessage = message;

    /// <summary>The composer takes what was handed back to it (null: nothing). Kept across a quit until now, a message's files
    /// and pictures are read back from where they were kept.</summary>
    public HeldMessage? TakeReturnedMessage(SessionVM vm)
    {
        if (vm.ReturnedMessage is not { } held) return null;
        vm.ReturnedMessage = null;
        if (held.Attachments.Count == 0 && Log.Row(vm.Id)?.PendingSend is { Attachments: { Count: > 0 } kept })
            held = held with { Attachments = LoadKept(vm.Id, kept) };
        if (vm.WorktreeSetup is null) KeepPending(vm, null);
        return held;
    }

    /// <summary>Keep the first message waiting on the chat's worktree beside the chat (null lets it go), its attachments' bytes
    /// in the chat's attachment folder.</summary>
    private void KeepPending(SessionVM vm, HeldMessage? pending)
    {
        var store = AttachmentStoreFor(vm.Id);
        var previous = Log.Row(vm.Id)?.PendingSend;
        try
        {
            if (previous?.Attachments is { Count: > 0 } old) store.RemoveQueued(old);
            var kept = pending is { Attachments.Count: > 0 } ? store.SaveQueued(pending.Attachments).ToList() : null;
            Log.SetPendingSend(vm.Id, pending is null ? null : new PendingFirstMessage(pending.Text, kept));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The text is still worth keeping when the files can't be.
            Log.SetPendingSend(vm.Id, pending is null ? null : new PendingFirstMessage(pending.Text));
        }
    }

    /// <summary>The kept attachments that are still on disk.</summary>
    private List<MessageAttachment> LoadKept(string sessionId, IReadOnlyList<QueuedAttachment> kept)
    {
        var store = AttachmentStoreFor(sessionId);
        var loaded = new List<MessageAttachment>();
        foreach (var item in kept)
        {
            if (store.LoadQueued([item], out _) is { Count: 1 } one) loaded.Add(one[0]);
        }
        return loaded;
    }

    /// <summary>At launch: a first message that was waiting on its worktree when Vision closed goes back in its chat's box.</summary>
    private void RestorePendingSend(SessionVM vm, LogSession row)
    {
        if (row.PendingSend is { } pending) vm.ReturnedMessage = new HeldMessage(pending.Text, []);
    }

    /// <summary>Git is still making this chat's worktree (for tests: what happens next waits on it).</summary>
    internal bool MakingWorktree(string sessionId) => _worktreeSetups.ContainsKey(sessionId);

    /// <summary>Stop pressed (or the chat deleted) while git makes the chat's worktree: once git is done, the message goes back
    /// to the box rather than running.</summary>
    private void StopWorktreeSetup(string sessionId)
    {
        if (!_worktreeSetups.TryGetValue(sessionId, out var cts)) return;
        cts.Cancel();
        // The bar says so until git is done.
        if (Session(sessionId) is { WorktreeSetup: WorktreeSetup.Creating { Stopping: false } creating } vm)
            vm.WorktreeSetup = creating with { Stopping = true };
    }

    // MARK: Auto-merge after a turn

    /// <summary>A turn ended: with Auto-merge on, a worktree chat's finished work is merged back (see
    /// <see cref="WorktreeAutoMerge.AfterTurn"/>). <paramref name="finished"/>: the run got to the end of the work (see
    /// <see cref="WorktreeAutoMerge.Finished"/>).</summary>
    private void AutoMergeAfterTurn(SessionVM vm, PromptOutcome outcome, bool finished)
    {
        if (WorktreeFor(vm.Id) is not { } reference) return;
        if (!WorktreeAutoMerge.AfterTurn(AutoMergeOn(vm), inWorktree: true, outcome, vm.Preset, finished)) return;
        // Background agents the turn launched are still writing: the turn that picks up their results merges it all.
        if (BackgroundAgentsWorking(vm))
        {
            Report(vm, WorktreeAutoMerge.WaitsForBackgroundAgents, error: false);
            return;
        }
        // From now until the merge is done nothing new starts in the chat (see WorktreeHold, IsBusy, PumpChatTasks and
        // ContinueAfterBackgroundAgents): `git add -A` must not take a file the next turn is half-way through writing.
        vm.AutoMerging = true;
        _ = AutoMergeAsync(vm, reference);
    }

    /// <summary>The automatic merge itself, after any other merge into the same checkouts.</summary>
    private async Task AutoMergeAsync(SessionVM vm, WorktreeRef reference)
    {
        await _mergeGate.WaitAsync();
        try
        {
            // Still wanted once it's this one's turn: the chat still here, its worktree not merged away or discarded, Auto-merge
            // still on, and nothing working in the worktree (a turn, or background agents).
            if (Session(vm.Id) is null || vm.Running || BackgroundAgentsWorking(vm) || WorktreeFor(vm.Id) != reference
                || !AutoMergeOn(vm)) return;
            var title = vm.Title;
            var result = await Task.Run(() => _worktrees.AutoMerge(reference, title));
            AutoMerged?.Invoke(vm.Id, result);
            if (result.Notice(reference) is { } text) Report(vm, text, error: result.IsProblem);
            if (result.Merged) WorktreesChanged?.Invoke();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Report(vm, "🔀 Auto-merge didn't run: " + error.Message, error: true);
        }
        finally
        {
            _mergeGate.Release();
            vm.AutoMerging = false;
            // What waited on the merge carries on: the chat's queued tasks, and the turn after its background agents.
            _ = _dispatcher.BeginInvoke(() =>
            {
                if (Session(vm.Id) is null) return;
                PumpChatTasks(vm.Id);
                ContinueAfterBackgroundAgents(vm);
            });
        }
    }

    /// <summary>Background agents this chat launched are still at work (asked of the pool itself: the chat's list of them
    /// follows a moment later, through the dispatcher).</summary>
    private bool BackgroundAgentsWorking(SessionVM vm) =>
        vm.RunningBackgroundJobs.Count > 0 || (_backgroundPools.TryGetValue(vm.Id, out var pool) && pool.Running.Count > 0);

    /// <summary>An automatic merge ran for a chat (tests, and anything that shows the branch).</summary>
    public event Action<string, WorktreeAutoMergeResult>? AutoMerged;
}
