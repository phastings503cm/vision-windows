using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - "Use worktree": a fresh worktree for every new code chat
//
// The choice is kept per repository (by its main checkout, so a project opened at one of its own worktrees shares it). With it
// on, a new code chat's first message first makes a worktree and branch named after that message, and the chat moves into it;
// until then the chat is an ordinary empty chat and the box above the composer can still turn it off. When git can't, the
// message waits — Send in My Checkout, Try Again or Edit Message — and never runs anywhere unasked. Nothing here blocks the UI
// thread: git runs in the background and answers come back to it. The same behaviour and the same words as Vision for macOS
// 0.22/0.23 (AutoWorktreeSupport.swift and AppTransport.sendInNewWorktree).

/// <summary>Whether a folder is in a git repository, as far as the app has found out.</summary>
public enum RepoState { Unknown, NotARepository, Repository }

public sealed partial class AgentHost
{
    /// <summary>Folder (<see cref="AppConfig.ProjectKey"/>) → what git said about it: not a repository, or in one whose main
    /// checkout is Main. UI thread only.</summary>
    private readonly Dictionary<string, (RepoState State, string? Main)> _repoStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _resolvingRepos = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Raised (with the folder's key) when git has said whether a folder is a repository.</summary>
    public event Action<string>? RepoStateChanged;

    /// <summary>A chat moved into the worktree made for its first message (the open project follows it there).</summary>
    public event Action<SessionVM>? WorktreeAttached;

    /// <summary>What is known about <paramref name="folder"/>; <see cref="ResolveRepoAsync"/> finds out.</summary>
    public (RepoState State, string? Main) RepoStateOf(string? folder)
    {
        var key = AppConfig.ProjectKey(folder);
        return key.Length > 0 && _repoStates.TryGetValue(key, out var known) ? known : (RepoState.Unknown, null);
    }

    /// <summary>Ask git (in the background) whether <paramref name="folder"/> is in a repository, and remember the answer. A folder
    /// already being asked about isn't asked twice at once.</summary>
    public async Task<RepoState> ResolveRepoAsync(string? folder)
    {
        var key = AppConfig.ProjectKey(folder);
        if (key.Length == 0 || PlainChat.IsScratch(key)) return RepoState.NotARepository;
        if (!_resolvingRepos.Add(key)) return RepoStateOf(key).State;
        try
        {
            var git = _worktrees;
            string? main;
            try
            {
                main = await Task.Run(() => git.MainCheckout(key));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                main = null;
            }
            (RepoState, string?) state = main is { Length: > 0 } ? (RepoState.Repository, AppConfig.ProjectKey(main)) : (RepoState.NotARepository, null);
            if (!_repoStates.TryGetValue(key, out var known) || known != state)
            {
                _repoStates[key] = state;
                RepoStateChanged?.Invoke(key);
            }
            return state.Item1;
        }
        finally
        {
            _resolvingRepos.Remove(key);
        }
    }

    /// <summary>The key a folder's choice is kept under: its main checkout once known, the folder until then; none for a folder
    /// that isn't a repository.</summary>
    private string? WorktreeChoiceKey(string? folder)
    {
        var key = AppConfig.ProjectKey(folder);
        if (key.Length == 0) return null;
        return RepoStateOf(key) switch
        {
            (RepoState.Repository, { } main) => main,
            (RepoState.NotARepository, _) => null,
            _ => key,
        };
    }

    /// <summary>New code chats in <paramref name="folder"/> start in their own worktree.</summary>
    public bool UsesWorktrees(string? folder) => WorktreeChoiceKey(folder) is { } key && Config.UsesWorktrees(key);

    /// <summary>Turn Use worktree on or off for <paramref name="folder"/>'s repository (the checkbox above a new code chat, or
    /// File › Use Worktrees for New Code Chats). Nothing for a folder that isn't a repository.</summary>
    public void SetUsesWorktrees(string? folder, bool on)
    {
        if (WorktreeChoiceKey(folder) is { } key) Config.SetUsesWorktrees(key, on);
    }

    // MARK: Code chats

    /// <summary>Mark a chat as a code chat (started in Code mode) or a conversation, and store it.</summary>
    public void SetBucket(SessionVM vm, bool code)
    {
        vm.IsCodeChat = code;
        Log.SetBucket(vm.Id, code ? ConversationLog.CodeBucket : ConversationLog.ChatBucket);
    }

    /// <summary>A new chat is a code chat when it has a project folder (AppModel.NewChat then says by its mode).</summary>
    private void AssignInitialBucket(SessionVM vm) => SetBucket(vm, vm.WorkspacePath is not null);

    /// <summary>At load: the chat's bucket (an older one with a project counts as code) and its worktree, so a worktree chat
    /// reopens as one.</summary>
    private void RestoreWorktreeState(SessionVM vm, LogSession row)
    {
        vm.IsCodeChat = row.Bucket is { } bucket ? bucket == ConversationLog.CodeBucket : vm.WorkspacePath is not null;
        if (row.Worktree is not { } reference) return;
        lock (_chatWorktrees) _chatWorktrees[vm.Id] = reference;
        vm.Worktree = reference;
    }

    // MARK: When a message makes a worktree

    /// <summary>Anything said in this chat yet (the harness's own notices don't count): on screen, in its log, or in what the
    /// model remembers.</summary>
    public bool HasConversation(SessionVM vm) =>
        vm.Entries.Any(e => e is MessageEntryVM { Role: MessageRole.User or MessageRole.Assistant })
        || Log.LoadItems(vm.Id).Any(r => r.Kind is "user" or "assistant")
        || (_transcripts.TryGetValue(vm.Id, out var messages) && messages.Count > 0);

    /// <summary>This message is a code chat's first, and its repository uses worktrees (see <see cref="AutoWorktree.ShouldCreate"/>).</summary>
    public bool NeedsNewWorktree(SessionVM vm)
    {
        if (vm.WorkspacePath is not { } folder) return false;
        var facts = new AutoWorktree.ChatFacts(vm.IsCodeChat, HasProject: true, vm.IsAgent, InWorktree: WorktreeFor(vm.Id) is not null,
            HasMessages: HasConversation(vm), OptedOut: vm.WorktreeOptOut);
        return AutoWorktree.ShouldCreate(UsesWorktrees(folder), facts);
    }

    /// <summary>A message sent while the chat's first one still waits on its worktree is refused (and stays in the box), with
    /// why. True when it was refused.</summary>
    public bool RefuseWhileWorktreeSetup(SessionVM vm)
    {
        switch (vm.WorktreeSetup)
        {
            case WorktreeSetup.Creating:
                vm.Note("This chat's worktree is still being made; your message is still in the box — send it once the first one is running.");
                return true;
            case WorktreeSetup.Failed:
                vm.Note("Your first message is still waiting above the box: send it in your checkout, try the worktree again, or edit it.");
                return true;
            default:
                return false;
        }
    }

    /// <summary>The chat's first message still waits on its worktree — being made, or failed and waiting for the user's choice — so
    /// nothing on the chat's task list runs in front of it or takes its place. The task that sent it may run again
    /// (<paramref name="taskId"/>): that is its next try.</summary>
    private static bool FirstMessageWaits(SessionVM vm, string? taskId = null) => vm.WorktreeSetup switch
    {
        null => false,
        WorktreeSetup.Failed { Pending.TaskId: { } sentBy } => sentBy != taskId,
        _ => true,
    };

    /// <summary>The first message went back to the box instead of running. What the chat has queued was to come after it, so its
    /// list waits until the user carries on with it.</summary>
    private void HoldTasksForFirstMessage(SessionVM vm)
    {
        if (Queue.NextTaskFor(vm.Id) is not { } next) return;
        // (A list that is working the very task this message came from ends with that task.)
        var waiting = IsQueueRunning(vm.Id) && QueueActiveTask(vm.Id) is null;
        if (waiting) StopQueue(vm.Id);
        if (next.AsPrompt)
        {
            _chatTasksPaused.TryAdd(vm.Id, ChatTaskRules.PausedForFirstMessage);
            QueueStateChanged();
        }
        else if (waiting)
        {
            ChatNote(vm, "Task list paused — your first message went back to the box. Press Start to continue.");
        }
    }

    /// <summary>Make the chat's worktree in the background ("Creating worktree…" above the composer), move the chat into it, then
    /// run the message there. When git can't make one the message waits, with the reason, for the user to send it in the main
    /// checkout, try again, or take it back to edit: it never runs anywhere unasked. Stop while git works gives the message back.</summary>
    private Task SendInNewWorktree(SessionVM vm, PendingWorktreeSend pending)
    {
        if (vm.WorkspacePath is not { } project) return Task.CompletedTask;
        var sessionId = vm.Id;
        vm.WorktreeSetup = new WorktreeSetup.Creating();
        KeepWaitingSend(vm, pending);
        var git = _worktrees;
        var branchPrompt = pending.BranchPrompt;
        return StartRun(vm, async ct =>
        {
            WorktreeRef reference;
            try
            {
                // Off the UI thread. Git runs to the end once started — `worktree add` changes the repository, and the shared runner
                // never stops such a command part-way — so a Stop is answered once it is done.
                reference = await Task.Run(() => git.CreateForPrompt(project, branchPrompt));
            }
            catch (Exception error)
            {
                // Whatever went wrong, the message waits with the reason — never stuck behind "Creating worktree…".
                WorktreeFailed(vm, pending, error.Message);
                return;
            }
            if (_shuttingDown && Session(sessionId) is not null)
            {
                // Vision is quitting: the chat reopens in its worktree, and the message — still kept on disk — goes back in its box
                // at the next launch (forgetting it now could race the quit and lose it).
                Log.SetCwd(sessionId, reference.WorktreePath);
                Log.SetWorktree(sessionId, WithProjectAutoMerge(reference, project));
                return;
            }
            vm.WorktreeSetup = null;
            if (Session(sessionId) is null)
            {
                // Deleted or archived while git worked: the fresh worktree holds nothing, so it goes too.
                ForgetWaitingSend(sessionId);
                try
                {
                    await ExclusiveGit(async () =>
                    {
                        await Task.Run(() => git.CleanUp(reference));
                        return true;
                    });
                }
                catch (WorktreeException)
                {
                    // Git kept what it wouldn't remove; nothing of the chat's is in it.
                }
                return;
            }
            AttachWorktree(vm, reference);
            ForgetWaitingSend(sessionId);
            if (ct.IsCancellationRequested)
            {
                // Stopped while git worked: the message goes back to the box, its pictures and files included.
                StoppedBeforeTheFirstMessage(vm, pending);
                return;
            }
            await RunTurnAsync(vm, pending.Text, pending.Attachments, pending.Goal, pending.ModelText, ct);
        });
    }

    /// <summary>The chat now works in <paramref name="reference"/>: its folder, the stored record, and an engine made afresh for the
    /// new folder. Its Auto-merge starts as its project's switch (Code mode's project status bar) has it.</summary>
    private void AttachWorktree(SessionVM vm, WorktreeRef reference)
    {
        reference = WithProjectAutoMerge(reference, vm.WorkspacePath);
        vm.Cwd = reference.WorktreePath;
        Log.SetCwd(vm.Id, reference.WorktreePath);
        SetChatWorktree(vm, reference);
        vm.WorktreeStatus = new WorktreeStatus();
        _engines.Remove(vm.Id);
        _engineKeys.Remove(vm.Id);
        _systemPrompts.Remove(vm.Id);
        RecordWorktreeNote(vm, $"🌿 This chat works in its own worktree: {reference.WorktreePath}, on branch “{reference.Branch}” cut from " +
                               $"“{reference.BaseBranch}”. Your checkout isn't touched until you merge it back (Session › Merge This Chat's Worktree…).");
        WorktreeAttached?.Invoke(vm);
    }

    /// <summary>Git couldn't make the worktree: the message waits above the composer with the reason. A chat that isn't on screen
    /// (started from another app, an automation) says so in the banner, or it would wait there unseen.</summary>
    private void WorktreeFailed(SessionVM vm, PendingWorktreeSend pending, string reason)
    {
        if (Session(vm.Id) is null)
        {
            ForgetWaitingSend(vm.Id);
            return;
        }
        if (_pendingPromptSource.TryGetValue(vm.Id, out var source) && source.Source == PromptSource.Task)
            pending = pending with { TaskId = source.TaskId };
        vm.WorktreeSetup = new WorktreeSetup.Failed(reason, pending);
        if (SelectedId != vm.Id)
            Banner = $"“{vm.Title}” hasn't started: couldn't create its worktree. {reason} Open the chat to send it in your checkout, try again, or edit it.";
        SettleWorktreeTask(vm, pending, PromptOutcome.Failed, "Couldn't create a worktree for this chat. " + reason);
        if (IsAutomationChat(vm.Id)) EndAutomationRun(vm, "failed", "Couldn't create a worktree for this chat. " + reason);
    }

    /// <summary>Stop came while git made the worktree: the chat is in it now, and the message goes back to the box.</summary>
    private void StoppedBeforeTheFirstMessage(SessionVM vm, PendingWorktreeSend pending)
    {
        SettleWorktreeTask(vm, pending, PromptOutcome.Stopped, "Stopped before it finished.");
        if (IsAutomationChat(vm.Id)) EndAutomationRun(vm, "stopped", "Stopped.");
        ReturnToBox(vm, pending.Draft, pending.Attachments);
        HoldTasksForFirstMessage(vm);
    }

    /// <summary>A task from the chat's list sent this first message and it never ran: its row in the Prompts timeline says how it
    /// ended, which is what the list reads (a failure pauses the list instead of counting the task done).</summary>
    private void SettleWorktreeTask(SessionVM vm, PendingWorktreeSend pending, PromptOutcome outcome, string reason)
    {
        if (!_pendingPromptSource.TryGetValue(vm.Id, out var source) || source.Source != PromptSource.Task) return;
        BeginPrompt(vm, pending.Goal ?? pending.Text, pending.Goal is not null ? PromptSource.Goal : PromptSource.Typed);
        FinishPrompt(vm, outcome, reason);
    }

    /// <summary>After a worktree couldn't be made: run the waiting message in the project folder itself (and this chat's later ones).</summary>
    public void SendInMainCheckout(SessionVM vm)
    {
        if (vm.WorktreeSetup is not WorktreeSetup.Failed failed || vm.Running || _runs.ContainsKey(vm.Id)) return;
        vm.WorktreeSetup = null;
        vm.WorktreeOptOut = true;
        ForgetWaitingSend(vm.Id);
        var pending = failed.Pending;
        StartRun(vm, ct => RunTurnAsync(vm, pending.Text, pending.Attachments, pending.Goal, pending.ModelText, ct));
    }

    /// <summary>After a worktree couldn't be made: try once more (the user fixed what git said).</summary>
    public void RetryWorktreeSend(SessionVM vm)
    {
        if (vm.WorktreeSetup is not WorktreeSetup.Failed failed || vm.Running || _runs.ContainsKey(vm.Id)) return;
        SendInNewWorktree(vm, failed.Pending);
    }

    /// <summary>Edit Message: the waiting message goes back to the composer — its words, its linked files and folders, and its
    /// pictures and files — once. What the chat has queued behind it keeps waiting.</summary>
    public void CancelWorktreeSend(SessionVM vm)
    {
        if (vm.WorktreeSetup is not WorktreeSetup.Failed failed) return;
        vm.WorktreeSetup = null;
        ForgetWaitingSend(vm.Id);
        ReturnToBox(vm, failed.Pending.Draft, failed.Pending.Attachments);
        HoldTasksForFirstMessage(vm);
    }

    /// <summary>A line in the chat's transcript and its log. A chat whose timeline isn't in memory shows it from its log when it is
    /// opened (adding it here as well would keep the rest of its history from loading).</summary>
    internal void RecordWorktreeNote(SessionVM vm, string text, bool error = false)
    {
        if (vm.Entries.Count > 0 || SelectedId == vm.Id) vm.Note(text, error ? MessageRole.Error : MessageRole.Notice);
        Log.RecordItem(vm.Id, error ? "error" : "notice", text, isError: error);
    }

    // MARK: The first message, kept across a quit

    // Nothing of a waiting first message is in the chat's log yet and the composer has let it go, so a quit (or crash) while
    // "Creating worktree…" shows, or while it waits after a failure, would lose it. It is kept beside the chat's drafts
    // (drafts\<chat id>.waiting.json: the words, and its pictures and files saved as a queued prompt's are), and the next launch puts
    // it back in the chat's box.

    private const string WaitingSendSuffix = ".waiting.json";

    private sealed record WaitingSend(string Text, List<QueuedAttachment>? Attachments);

    private static readonly JsonSerializerOptions WaitingJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private string WaitingSendFile(string chatId) => Path.Combine(DataFolder, "drafts", chatId + WaitingSendSuffix);

    /// <summary>Chat id → the pictures and files its waiting message keeps on disk (touched on the write chain only).</summary>
    private readonly Dictionary<string, IReadOnlyList<QueuedAttachment>> _waitingAttachments = new(StringComparer.Ordinal);

    // The writes go on the same chain as the steering copies (AgentHost.SteeringKept.cs), off the UI thread and one after
    // another — so a forget always lands after the write it follows — and the app waits for that chain before it quits.
    private void QueueWaitingWrite(Action write) => QueueSteerWrite(write);

    /// <summary>Wait (a bounded while) for the waiting messages on their way to disk (tests).</summary>
    internal void WaitForWaitingSendWrites(TimeSpan? timeout = null) => WaitForSteerWrites(timeout);

    private void KeepWaitingSend(SessionVM vm, PendingWorktreeSend pending)
    {
        var chatId = vm.Id;
        var path = WaitingSendFile(chatId);
        var store = AttachmentStoreFor(chatId);
        QueueWaitingWrite(() =>
        {
            // A try again keeps the message afresh: what the last try kept goes.
            if (_waitingAttachments.Remove(chatId, out var earlier) && earlier.Count > 0) store.RemoveQueued(earlier);
            var kept = store.SaveQueued(pending.Attachments);
            _waitingAttachments[chatId] = kept;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var json = JsonSerializer.Serialize(new WaitingSend(pending.Draft, kept.Count == 0 ? null : kept.ToList()), WaitingJson);
            File.WriteAllText(path + ".tmp", json, TextUtil.Utf8NoBom);
            File.Move(path + ".tmp", path, overwrite: true);
        });
    }

    /// <summary>The waiting message ran, went back to the box, or its chat went: its copy on disk goes.</summary>
    private void ForgetWaitingSend(string chatId)
    {
        var path = WaitingSendFile(chatId);
        var store = AttachmentStoreFor(chatId);
        QueueWaitingWrite(() =>
        {
            if (File.Exists(path)) File.Delete(path);
            if (_waitingAttachments.Remove(chatId, out var kept) && kept.Count > 0) store.RemoveQueued(kept);
        });
    }

    /// <summary>At launch: first messages that were still waiting on their worktree when the app quit go back into their chats'
    /// boxes, in front of anything there. A file for a chat that is gone goes.</summary>
    private void RestoreWaitingSends()
    {
        var folder = Path.Combine(DataFolder, "drafts");
        string[] files;
        try
        {
            if (!Directory.Exists(folder)) return;
            files = Directory.GetFiles(folder, "*" + WaitingSendSuffix);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return;
        }
        foreach (var file in files)
        {
            var id = Path.GetFileName(file)[..^WaitingSendSuffix.Length];
            try
            {
                if (Session(id) is { } vm && JsonSerializer.Deserialize<WaitingSend>(File.ReadAllText(file), WaitingJson) is { } waiting)
                {
                    var store = AttachmentStoreFor(id);
                    var queued = waiting.Attachments ?? [];
                    var attachments = new List<MessageAttachment>();
                    var lost = new List<string>();
                    foreach (var item in queued)
                    {
                        if (store.LoadQueued([item], out _) is { Count: 1 } one) attachments.Add(one[0]);
                        else lost.Add(item.Name);
                    }
                    // A picture or file that is gone from the disk is named, so nothing goes back silently short.
                    var text = string.Join("\n", new[] { waiting.Text }.Concat(lost.Select(name => $"[attached: {name}]")).Where(t => t.Length > 0));
                    ReturnToBox(vm, text, attachments);
                    // Said in the chat, which is then a used one: it stays, with its message, rather than going as an empty chat does.
                    // (Not shown in a timeline that hasn't been read yet: it comes from the log when the chat is opened.)
                    var notice = WaitingSendNotice;
                    // A task list that was running behind it would start again by itself now, in front of it: it waits for Start.
                    if (Config.QueueResumeChats.Contains(id))
                    {
                        Config.SetQueueResume(id, false);
                        // (Its prompts would also start when another is added: they are paused, as at any launch.)
                        if (Queue.Tasks.Any(t => t is { AsPrompt: true, Status: QueueTaskStatus.Queued } && t.SessionId == id))
                            _chatTasksPaused[id] = ChatTaskRules.PausedForFirstMessage;
                        notice += " This chat's task list waits for it: press Start to carry on once it has run.";
                    }
                    if (vm.Loaded) vm.Note(notice);
                    Log.RecordItem(vm.Id, "notice", notice);
                    if (queued.Count > 0) store.RemoveQueued(queued);
                }
                File.Delete(file);
            }
            catch (JsonException)
            {
                // Damaged: nothing in it can be put back, and it would fail the same way at every launch.
                try { File.Delete(file); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Left for the next launch.
            }
        }
    }

    // MARK: Following the chats

    /// <summary>At construction, once the chats are loaded: the waiting first messages go back to their boxes, the archive is read,
    /// and a worktree chat's status is read again after each of its runs and when it is opened.</summary>
    private void InitWorktrees()
    {
        RestoreWaitingSends();
        InitArchive();
        foreach (var vm in Sessions) vm.PropertyChanged += OnWorktreeSessionChanged;
        Sessions.CollectionChanged += OnSessionsChangedForWorktrees;
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SelectedId) && Selected is { HasWorktree: true } selected) _ = RefreshWorktreeStatusAsync(selected);
        };
        // The chat open at launch was selected before anything listened: its bar reads its worktree once the app is up.
        _dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (Selected is { HasWorktree: true } selected) _ = RefreshWorktreeStatusAsync(selected);
        });
    }

    private void OnSessionsChangedForWorktrees(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Move) return;
        foreach (SessionVM vm in e.NewItems ?? Array.Empty<SessionVM>()) vm.PropertyChanged += OnWorktreeSessionChanged;
        foreach (SessionVM vm in e.OldItems ?? Array.Empty<SessionVM>()) vm.PropertyChanged -= OnWorktreeSessionChanged;
    }

    private void OnWorktreeSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        // A run that ended may have committed or changed files: the worktree bar reads its status again.
        if (e.PropertyName == nameof(SessionVM.Running) && sender is SessionVM { Running: false, HasWorktree: true } vm)
            _dispatcher.BeginInvoke(DispatcherPriority.Background, () => _ = RefreshWorktreeStatusAsync(vm));
    }
}
