using System.IO;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - Agent mode: one persistent thread, not tied to a project
//
// The same mode as Vision for macOS's ⌘3: a conversation that carries on indefinitely, whose folder is the app's own
// scratch area (%APPDATA%\Vision\agent), that saves what it learns to the harness memory (<see cref="AgentModePrompt"/>)
// and — while Settings › Agent mode › "Save skills without asking" is on — writes skills that go live at once
// (`create_skill`), otherwise only proposes drafts. It puts work on the calendar with `schedule_task`.
//
// An agent thread is an ordinary chat with <c>kind = "agent"</c> stored with it, so everything else (task lists, /goal,
// compaction, subagents, the Prompts timeline) works unchanged.

public sealed partial class AgentHost
{
    /// <summary>Whether a folder is Agent mode's own scratch area (not a project the user opened).</summary>
    public static bool IsAgentWorkspace(string workspace)
    {
        var root = Path.GetFullPath(PlainChat.AgentRoot).TrimEnd('\\', '/');
        var path = Path.GetFullPath(workspace).TrimEnd('\\', '/');
        return path.Equals(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
               || path.StartsWith(root + Path.DirectorySeparatorChar,
                   OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    /// <summary>The calendar's add, as `schedule_task` sees it: an automation in the chat's project (or none), saved and shown
    /// on the calendar at once.</summary>
    private Func<Automation, string> ScheduleFromChat(SessionVM vm) => automation =>
    {
        PutAutomation(automation);
        var text = $"Scheduled “{automation.Name}” ({automation.Schedule.Label}), id {automation.Id[..8]}. " +
                   "It is on the calendar in Automations, where it can be changed or turned off.";
        _ = _dispatcher.BeginInvoke(() =>
        {
            if (Session(vm.Id) is { } live) live.Note(text);
            Log.RecordItem(vm.Id, "notice", text);
        });
        return text;
    };

    /// <summary>Remove one from the calendar; false when nothing has that id.</summary>
    public bool CancelAutomation(string id)
    {
        if (Automations.Automation(id) is null) return false;
        RemoveAutomation(id);
        return true;
    }

    /// <summary>This chat is an Agent mode thread.</summary>
    public bool IsAgentChat(SessionVM? vm) => vm is { IsAgent: true };

    /// <summary>The agent's own folder (made on first use): its working space, which is not a project.</summary>
    public string AgentFolder
    {
        get
        {
            try { return PlainChat.EnsureAgent(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return PlainChat.AgentRoot; }
        }
    }

    /// <summary>The Agent mode threads, newest first.</summary>
    public IReadOnlyList<SessionVM> AgentThreads => Sessions.Where(s => s.IsAgent).ToList();

    /// <summary>Leaving Agent mode: go back to the conversation that was open before, else the newest ordinary chat.</summary>
    public void LeaveAgentMode()
    {
        if (Selected is { IsAgent: true } current) _lastAgentThread = current.Id;
        // The chats were left on a new chat nobody used, which went: a new one opens in its place (AppModel.NewChats.cs).
        if (ChatsLeftOnNewChat(out _)) return;
        var chats = Sessions.Where(s => !s.IsAgent).ToList();
        var back = chats.FirstOrDefault(s => s.Id == _lastChatBeforeAgent) ?? chats.FirstOrDefault();
        if (back is not null) SelectedId = back.Id;
    }

    private string? _lastChatBeforeAgent;

    /// <summary>Come back to the thread that was last open, or start one.</summary>
    public SessionVM EnterAgentMode()
    {
        if (Selected is { IsAgent: false } plain) _lastChatBeforeAgent = plain.Id;
        // Left on a new thread nobody used, which went: a new one again (AgentHost.NewChats.cs). (Not over a thread already on
        // screen: Agent again, or a thread opened from the sidebar, stays on it.)
        if (AgentLeftOnNewThread && Selected is not { IsAgent: true }) return NewAgentThread();
        var threads = AgentThreads;
        var existing = threads.FirstOrDefault(s => s.Id == _lastAgentThread) ?? threads.FirstOrDefault();
        if (existing is not null)
        {
            // An Agent thread outlives the visit: it is the same thread the user comes back to, so it carries the Agent
            // mode preset rather than whatever it was created with. Without this a thread made before full access was
            // granted would keep asking for approval that nobody is present to give.
            var wanted = Config.PresetFor(PresetSection.Agent);
            if (existing.Preset != wanted) SetSessionPreset(existing, wanted);
            SelectedId = existing.Id;
            return existing;
        }
        return NewAgentThread();
    }

    private string? _lastAgentThread;

    /// <summary>Remember which agent thread was showing, so the mode comes back to it.</summary>
    public void NoteAgentThread(SessionVM vm)
    {
        if (vm.IsAgent) _lastAgentThread = vm.Id;
    }

    /// <summary>Start a new Agent mode thread in the agent's own folder (shown, unless <paramref name="select"/> is false: one
    /// the tray launcher starts works in the background).</summary>
    public SessionVM NewAgentThread(bool select = true)
    {
        // A new thread nobody used is on screen already: that is it (AgentHost.NewChats.cs).
        if (select && NewThreadOnScreen() is { } open) return open;
        // (Selected once it is an Agent thread: the prompt box it opens is the one Agent threads share.)
        var vm = NewSession(AgentFolder, Config.PresetFor(PresetSection.Agent), select: false);
        vm.IsAgent = true;
        Log.SetKind(vm.Id, "agent");
        RenameSession(vm.Id, "Agent", TitleSource.Auto);
        if (select) SelectedId = vm.Id;
        if (select) _lastAgentThread = vm.Id;
        var text = AgentThreadIntro;
        vm.Note(text);
        Log.RecordItem(vm.Id, "notice", text);
        return vm;
    }

    /// <summary>`create_skill` is offered only where it may save a skill with no approval step: an Agent mode thread with
    /// the setting on. Everywhere else the agent proposes a draft.</summary>
    private bool AgentSavesSkills(SessionVM vm) => vm.IsAgent && Config.AgentSavesSkills;

    /// <summary>The agent saved a skill: the chat's engine is rebuilt next turn so its prompt carries the new one.</summary>
    private void NoteSkillSaved(SessionVM vm)
    {
        _ = _dispatcher.BeginInvoke(() =>
        {
            _engines.Remove(vm.Id);
            _engineKeys.Remove(vm.Id);
            SkillsRevision++;
            vm.Note("The new skill is in your skills now — it is available from the next turn here and in every chat.");
        });
    }
}
