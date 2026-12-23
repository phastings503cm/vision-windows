using Vision.Core;

namespace Vision.App.Model;

// MARK: - New chats nobody used (Vision for macOS 0.26: AppTransport+NewChats.swift)
//
// New Chat makes a chat before anything is said in it. One the user leaves without doing anything in it goes again, however they
// leave it — another chat, Agent mode, another project, New Chat itself — and so do the ones an earlier run left behind, at the
// next launch (all but the one on screen). What was typed in it isn't lost: it waits in the prompt box of the next new chat of the
// same mode and project (AgentHost.PromptBoxes.cs). They go through the normal delete path (DeleteSession): what the chat started
// stops, its naming is forgotten, its files go the way a deleted chat's do — there is nothing in them to lose.
//
// Only the chat being left is ever looked at, and at launch the ones that are there by then. A chat made in the background (a
// task, an automation, the tray launcher, another app) is never on its way out before its first turn begins. The app turns this
// on when it starts (AppModel.NewChats.cs); until then, and in tests that don't ask for it, a chat stays until it is deleted.

/// <summary>What makes a chat one to keep. A chat with none of these is a new chat nobody used. Unsent text is not on the list:
/// it is kept without the chat.</summary>
public enum ChatUse
{
    /// <summary>Something in its timeline, on screen or on disk — or a file that can't be read, so nobody can tell.</summary>
    Timeline,
    /// <summary>A turn running or stopping, a question waiting for the user, or an answer on its way.</summary>
    Working,
    /// <summary>A goal, running, unfinished or paused on a question.</summary>
    Goal,
    /// <summary>A message sent into its turn and not read yet, or on its way back to the box.</summary>
    Message,
    /// <summary>Tasks on its list, or one running in it.</summary>
    Task,
    Automation,
    /// <summary>Subagents and background agents.</summary>
    Agents,
    /// <summary>A worktree, one being made, or the choice to do without.</summary>
    Worktree,
    /// <summary>A name it was given (by the user, an automation, a task).</summary>
    Name,
    /// <summary>Folders added to it.</summary>
    Folders,
    /// <summary>Something set for this chat alone: its skills, git sync.</summary>
    Settings,
    /// <summary>Files in a chat without a project's own folder.</summary>
    Files,
}

public sealed partial class AgentHost
{
    /// <summary>What a new Agent mode thread says first (AgentHost.AgentMode.cs). It is the harness's own: a thread with nothing
    /// else in it is one nobody used.</summary>
    public const string AgentThreadIntro =
        "👤 Agent mode: this thread carries on indefinitely, remembers what it learns (save_memory) and keeps the " +
        "procedures worth repeating as skills. Its working folder is its own scratch space — the user can add " +
        "project folders to it (Session › Add a Folder This Chat Also Works In…).";

    /// <summary>What a chat says whose first message never went out: the app quit while its worktree was being made (and the
    /// message is back in the box).</summary>
    public const string WaitingSendNotice = "Not sent: the app quit while the worktree for your message was being made. It is back in the box.";

    /// <summary>A new chat nobody used goes when the user leaves it, and at the next launch. The app turns this on when it starts;
    /// without it a chat stays until it is archived or deleted, and each chat keeps its own prompt box.</summary>
    public bool LetsUnusedChatsGo { get; set; }

    /// <summary>How many answers are on their way to a chat that aren't runs of its own (see <see cref="AwaitAnswer"/>).</summary>
    private readonly Dictionary<string, int> _awaitedAnswers = new(StringComparer.Ordinal);

    /// <summary>Where each side was last left (AppModel.NewChats.cs): on a new chat nobody had used, which went — so the way back
    /// is to a new one again, with what was typed there.</summary>
    private bool _chatsLeftOnNewChat, _chatsLeftOnPlainNewChat, _agentLeftOnNewThread;

    /// <summary>A new chat nobody has used: nothing in it, nothing done in it, nothing set for it.</summary>
    public bool IsUnused(SessionVM vm) => UseOf(vm) is null;

    /// <summary>The first thing that makes <paramref name="vm"/> one to keep, or null for a new chat nobody used. The disk is asked
    /// last, and only about a chat that looks new otherwise: one from an earlier launch shows no timeline until it has been read.</summary>
    public ChatUse? UseOf(SessionVM vm)
    {
        if (UseInMemory(vm) is { } use) return use;
        if (Log.StoredRows(vm.Id, IsHarnessRow) != StoredRows.Empty) return ChatUse.Timeline;
        if (vm.IsPlain && NewChats.HoldsFiles(vm.WorkingFolder)) return ChatUse.Files;
        return null;
    }

    /// <summary>The part of <see cref="UseOf"/> that needs no disk.</summary>
    private ChatUse? UseInMemory(SessionVM vm)
    {
        var id = vm.Id;
        if (vm.StreamingId is not null || vm.Entries.Any(e => !IsHarnessEntry(e))) return ChatUse.Timeline;
        if (vm.Running || vm.Stopping || _runs.ContainsKey(id) || vm.PendingGates.Count > 0 || _awaitedAnswers.ContainsKey(id)) return ChatUse.Working;
        if (vm.Goal is not null || vm.LastGoal is not null || vm.BlockedGoal is not null || vm.ResumableGoal is not null) return ChatUse.Goal;
        if (_returnedDrafts.ContainsKey(id)) return ChatUse.Message;
        lock (_steering)
        {
            if (_steering.TryGetValue(id, out var inbox) && inbox.WaitingMessages.Count > 0) return ChatUse.Message;
        }
        if (_queueSessions.ContainsKey(id) || Queue.TasksFor(id).Count > 0) return ChatUse.Task;
        if (IsAutomationChat(id)) return ChatUse.Automation;
        if (vm.Agents.Count > 0 || vm.BackgroundJobs.Count > 0 || _backgroundPools.ContainsKey(id)) return ChatUse.Agents;
        if (vm.Worktree is not null || vm.WorktreeSetup is not null || vm.WorktreeOptOut || WorktreeFor(id) is not null) return ChatUse.Worktree;
        if (!NewChats.IsPlaceholderTitle(vm.Title, vm.TitleSource, vm.IsAgent)) return ChatUse.Name;
        if (vm.ExtraFolders.Count > 0) return ChatUse.Folders;
        if (Config.SessionSkills.TryGetValue(id, out var skills) && (skills.Pinned.Count > 0 || !skills.Auto)) return ChatUse.Settings;
        if (GitSyncOffFor(id)) return ChatUse.Settings;
        // (Its model and thinking level aren't on the list: choosing them is remembered for the project's next chats anyway.)
        return null;
    }

    /// <summary>A row the harness wrote by itself, not something done in the chat: a new Agent thread's first words.</summary>
    private static bool IsHarnessRow(string kind, string? text) => kind == "notice" && text == AgentThreadIntro;

    private static bool IsHarnessEntry(ChatEntryVM entry) => entry is MessageEntryVM { Role: MessageRole.Notice } message && message.Text == AgentThreadIntro;

    /// <summary>The box <paramref name="vm"/> shares with the new chats of its mode (a code chat or a conversation, or an Agent
    /// thread) and project while nobody has used it.</summary>
    public static string NewChatBoxKey(SessionVM vm) => NewChatBox.Key(vm.IsAgent, vm.IsCodeChat, vm.WorkspacePath);

    // MARK: Answers on their way

    /// <summary>Something was asked in <paramref name="vm"/> that will answer there without being a run of the chat's own (`/swap`
    /// asking the servers, which takes seconds when one is off). Until <paramref name="answer"/> is through the chat isn't an unused
    /// one that may go; when it is, and nothing was said in it after all, it goes if the user has left it meanwhile.</summary>
    public void AwaitAnswer(SessionVM vm, Task answer)
    {
        _awaitedAnswers[vm.Id] = _awaitedAnswers.GetValueOrDefault(vm.Id) + 1;
        _ = WaitAsync();

        async Task WaitAsync()
        {
            // (Whatever the answer threw is its own business: it said so in the chat, or nothing.)
            await Task.WhenAny(answer);
            if (!_awaitedAnswers.TryGetValue(vm.Id, out var count)) return; // Deleted meanwhile.
            if (count > 1) _awaitedAnswers[vm.Id] = count - 1;
            else _awaitedAnswers.Remove(vm.Id);
            if (vm.Id != SelectedId) LetGoIfUnused(vm.Id);
        }
    }

    // MARK: Starting one

    /// <summary>The chat on screen when it is a new one nobody used, in <paramref name="cwd"/> and of this kind (a code chat or a
    /// conversation): New Chat makes no other then — pressing it twice makes one chat. Null otherwise (and while new chats stay).</summary>
    public SessionVM? NewChatOnScreen(string? cwd, bool code)
    {
        if (!LetsUnusedChatsGo || Selected is not { IsAgent: false } open || open.IsCodeChat != code) return null;
        if (!string.Equals(NewChatBox.Folder(open.WorkspacePath), NewChatBox.Folder(cwd), StringComparison.OrdinalIgnoreCase)) return null;
        return IsUnused(open) ? open : null;
    }

    /// <summary>The Agent thread on screen when it is a new one nobody used.</summary>
    private SessionVM? NewThreadOnScreen() =>
        LetsUnusedChatsGo && Selected is { IsAgent: true } open && IsUnused(open) ? open : null;

    /// <summary>Give a new chat a box of its own from the start, so it opens empty: what is said to voice input isn't sent along
    /// with something left unsent before (that waits for the next new chat; so does this one's, if it isn't used).</summary>
    public void StartWithEmptyBox(SessionVM vm) => PromptBoxes.StartEmpty(vm.Id);

    // MARK: Where each side was left

    /// <summary>The chats were last left on a new chat nobody had used (it went): the way back to them opens a new one, and
    /// <paramref name="plain"/> says it was one without a project.</summary>
    public bool ChatsLeftOnNewChat(out bool plain)
    {
        plain = LetsUnusedChatsGo && _chatsLeftOnPlainNewChat;
        return LetsUnusedChatsGo && _chatsLeftOnNewChat;
    }

    /// <summary>Agent mode was last left on a new thread nobody had used (it went): entering it again opens a new one.</summary>
    private bool AgentLeftOnNewThread => LetsUnusedChatsGo && _agentLeftOnNewThread;

    // MARK: Letting them go

    /// <summary>Every way of leaving a chat comes through here: when it was a new chat nobody used, it goes.</summary>
    partial void OnSelectedIdChanged(string? oldValue, string? newValue)
    {
        if (!LetsUnusedChatsGo || oldValue is null || oldValue == newValue || Session(oldValue) is not { } left) return;
        var unused = IsUnused(left);
        if (left.IsAgent)
        {
            _agentLeftOnNewThread = unused;
        }
        else
        {
            _chatsLeftOnNewChat = unused;
            _chatsLeftOnPlainNewChat = unused && left.IsPlain;
        }
        if (unused) RemoveUnused([left]);
    }

    /// <summary>The user moved on from this chat: when it was a new one nobody used, it goes. Returns whether it went.</summary>
    public bool LetGoIfUnused(string id)
    {
        if (!LetsUnusedChatsGo || Session(id) is not { } vm || !IsUnused(vm)) return false;
        RemoveUnused([vm]);
        return true;
    }

    /// <summary>At launch: the new chats earlier runs left behind and nobody used go, all but the one on screen. Their files are
    /// looked at off the UI thread. The task ends when they have gone; null when there is nothing to look at.</summary>
    public Task? RemoveLeftoverNewChats()
    {
        if (!LetsUnusedChatsGo) return null;
        var candidates = Sessions.Where(s => s.Id != SelectedId && UseInMemory(s) is null).ToList();
        if (candidates.Count == 0) return null;
        var looks = candidates.Select(vm => (vm.Id, File: Log.StoredPath(vm.Id), Folder: vm.IsPlain ? vm.WorkingFolder : null)).ToList();
        return RemoveLeftoversAsync(looks);
    }

    private async Task RemoveLeftoversAsync(List<(string Id, string File, string? Folder)> looks)
    {
        var empty = await Task.Run(() => looks
            .Where(l => ConversationLog.StoredRowsAt(l.File, IsHarnessRow) == StoredRows.Empty && (l.Folder is null || !NewChats.HoldsFiles(l.Folder)))
            .Select(l => l.Id)
            .ToHashSet(StringComparer.Ordinal));
        if (empty.Count == 0 || !LetsUnusedChatsGo) return;
        // Used, opened or written to while their files were looked at: those stay.
        var gone = Sessions.Where(vm => empty.Contains(vm.Id) && vm.Id != SelectedId && UseInMemory(vm) is null
                                        && (Log.ItemsInMemory(vm.Id) ?? []).All(r => IsHarnessRow(r.Kind, r.Text))).ToList();
        if (gone.Count == 0) return;
        // The chat on screen opens its box first, if its composer hasn't come up yet: then what these held is set beside it, rather
        // than turning up in the middle of what the user was writing.
        if (SelectedId is { } open) PromptBoxes.KeyFor(open);
        RemoveUnused(gone);
    }

    /// <summary>Take these new chats out, through the normal delete path. What was typed in them waits for the next new chat of the
    /// same mode and project.</summary>
    private void RemoveUnused(IReadOnlyList<SessionVM> chats)
    {
        if (chats.Count == 0) return;
        PromptBoxes.TakeIn(chats.Select(vm => (vm.Id, NewChatBoxKey(vm))).ToList(), SelectedId);
        foreach (var vm in chats) DeleteSession(vm.Id);
    }

    /// <summary>The chat goes to the archive: words handed back to it (a turn stopped before reading them, a first message that
    /// never went out) that no composer took go into its own prompt box, in front of what waits there. The box stays with the
    /// chat's id, so a chat brought back from the archive has them again.</summary>
    private void KeepHandedBackForArchive(SessionVM vm)
    {
        if (!_returnedDrafts.TryGetValue(vm.Id, out var back)) return;
        // (A chat with words handed back is a used one: its box is its own.)
        var box = PromptBoxes.Contents(PromptBoxes.KeyFor(vm.Id));
        PromptBoxes.Keep(box with
        {
            Text = box.Text.Length == 0 ? back.Text : back.Text.Length == 0 ? box.Text : back.Text + "\n\n" + box.Text,
            Attachments = [.. back.Attachments, .. box.Attachments],
        }, vm.Id);
        PromptBoxes.Save(vm.Id);
    }

    /// <summary>Tests: hand words back to a chat's box, as a stopped turn does.</summary>
    internal void ReturnToBoxForTesting(SessionVM vm, string text) => ReturnToBox(vm, text);

    /// <summary>A chat was deleted (DeleteSession, through ForgetComposerDraft): what this side holds for it goes.</summary>
    private void ForgetNewChatState(string chatId)
    {
        PromptBoxes.ChatDeleted(chatId);
        _awaitedAnswers.Remove(chatId);
    }
}
