using System.IO;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - The chat archive, from the app's side
//
// Archive moves a chat out of the sidebar and into the archive on disk (ChatArchive) instead of deleting it: its timeline, its
// Prompts timeline, its attachments and its pinned skills stay, so Restore brings it back as it was (a worktree chat whose
// worktree has gone reopens in its project). Archiving lets go of everything the app holds for the chat — its processes stop and
// it leaves Active Agents — and when it was the open chat, the next chat of the same kind opens the way a click does. Refused
// while the chat is working. The same steps as Vision for macOS (AppTransport.archiveSession / restoreArchived).

public sealed partial class AgentHost
{
    /// <summary>The archive (the data folder's <c>archive</c>, beside the conversations).</summary>
    public ChatArchive Archive { get; private set; } = null!;

    /// <summary>Raised on the UI thread when the archive's list changes.</summary>
    public event Action? ArchiveChanged;

    /// <summary>Raised when a chat went to the archive: its id, and the chat opened in its place (null when it wasn't the open
    /// one, or nothing was left to open).</summary>
    public event Action<string, string?>? ChatArchived;

    public const string ArchivedFromSidebar = "Archived from the sidebar";

    private void InitArchive()
    {
        Archive = new ChatArchive(Path.Combine(DataFolder, "archive"));
        Archive.Changed += () => _dispatcher.BeginInvoke(() => ArchiveChanged?.Invoke());
        // The index is read off the UI thread.
        _ = Archive.LoadAsync();
    }

    /// <summary>Move a chat out of the sidebar and into the archive, recording <paramref name="reason"/>. False when it is working,
    /// gone, or its file couldn't be moved (it then stays, and the banner says so).</summary>
    public bool ArchiveSession(string id, string reason)
    {
        if (Session(id) is not { } vm || vm.Running) return false;
        // What was to go as its next turn after a merge goes to its box instead, which stays with the chat (AgentHost.SteeringKept.cs).
        if (_leftoverAfterMerge.Contains(id)) SettleLeftoverSteering(vm, sendNow: false);
        var wasAgent = vm.IsAgent;
        var wasSelected = SelectedId == id;
        if (Archive.Archive(id, Log, reason) is null)
        {
            Banner = $"Couldn't archive “{vm.Title}”: its file couldn't be moved. It stays in the sidebar.";
            return false;
        }
        // A message handed back that no composer took waits in its prompt box, which stays with its id (AgentHost.NewChats.cs).
        KeepHandedBackForArchive(vm);
        // A worktree still being made for its first message is let go (and cleaned up once git is done).
        ResolveAllGates(id, false);
        if (_runs.Remove(id, out var cts)) cts.Cancel();
        vm.WorktreeSetup = null;
        LetGoOfArchivedChat(id);
        Sessions.Remove(vm);
        string? next = null;
        if (wasSelected)
        {
            next = Sessions.FirstOrDefault(s => s.IsAgent == wasAgent)?.Id;
            SelectedId = next;
            if (Selected is { } opened)
            {
                // Opened the way a click opens it: a long chat is read off the UI thread (AgentHost.ChatLog.cs).
                HydrateAsync(opened);
                NoteOpened(opened);
                RememberOpened(opened);
            }
        }
        ChatArchived?.Invoke(id, next);
        return true;
    }

    /// <summary>Let go of what the app holds for a chat that went to the archive — as deleting it does, but its stored data (its
    /// Prompts timeline, attachments, pinned skills and scratch folder) stays for a restore.</summary>
    private void LetGoOfArchivedChat(string id)
    {
        LetGoOfDeletedChat(id);
        _engines.Remove(id);
        _engineKeys.Remove(id);
        _transcripts.Remove(id);
        ForgetNaming(id);
        _systemPrompts.Remove(id);
        _grants.Remove(id);
        _machineChats.Remove(id);
        _browserChats.Remove(id);
        ChatProcesses.Forget(id);
        // The servers and watchers it started stop with it.
        StopChatProcesses(id);
        _vaultGrants.Remove(id);
        _autoContinuations.Remove(id);
        _agentQueuedCount.Remove(id);
        ForgetChatState(id);
        if (_backgroundPools.Remove(id, out var pool)) pool.StopAll();
        // Its task list stops; tasks still waiting go back to the queue (the next launch gives them a chat of their own).
        if (_chatQueues.TryGetValue(id, out var queueRun)) queueRun.Running = false;
        _queueSessions.Remove(id);
        Queue.DetachSession(id);
        Config.SetQueueResume(id, false);
        _chatTasksPaused.Remove(id);
        _pendingPromptSource.Remove(id);
        _pendingShield.Remove(id);
        // It is no longer one of the chats opened lately that keep their timelines (AgentHost.ChatLog.cs).
        ForgetOpened(id);
        ForgetPowerState(id);
        // The rest of what the host keeps per chat, as deleting it does (AgentHost.ForgetChat.cs).
        ForgetLeftoverChatState(id);
        // Its worktree's record went with its file.
        lock (_chatWorktrees) _chatWorktrees.Remove(id);
        ForgetWaitingSend(id);
        WorktreesChanged?.Invoke();
    }

    /// <summary>Bring an archived chat back to the sidebar and open it. Null when its file couldn't be read or written back.</summary>
    public SessionVM? RestoreArchived(string id)
    {
        if (Archive.Restore(id, Log) is null)
        {
            Banner = "Couldn't restore that chat: its file in the archive couldn't be read or written back.";
            return null;
        }
        Reload();
        if (Session(id) is not { } vm) return null;
        SelectedId = id;
        HydrateAsync(vm);
        NoteOpened(vm);
        RememberOpened(vm);
        return vm;
    }

    /// <summary>Delete an archived chat for good: its files in the archive, and what was kept for it beside them (its Prompts
    /// timeline, attachments, pinned skills; a chat without a project's scratch folder goes to the Recycle Bin).</summary>
    public void DeleteArchivedForever(string id)
    {
        if (Session(id) is not null) return;
        Archive.DeleteForever(id);
        PromptStore.Delete(id);
        AttachmentStoreFor(id).RemoveAll();
        Config.SetSkillsFor(id, null);
        ForgetScratch(id);
    }
}
