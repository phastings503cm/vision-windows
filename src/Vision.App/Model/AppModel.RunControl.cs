using System.Windows;

namespace Vision.App.Model;

// MARK: - Run control at the app's level: opening a chat where it lives, and the watches a launch starts

public sealed partial class AppModel
{
    /// <summary>Open a chat in the mode that lists it: an Agent mode thread in Agent mode; any other chat in Chat mode when Agent
    /// mode or Automations is showing (Code mode lists the same chats as Chat mode, so it stays). Used by the Active Agents
    /// rows (a subagent opens the chat that started it), the activity menu, the memory timeline and the task list.</summary>
    public void Reveal(string id)
    {
        if (Host.Session(id) is not { } session) return;
        var target = RevealMode(Mode, session.IsAgent);
        if (session.IsAgent) Host.NoteAgentThread(session);
        // Leaving Agent mode: the thread that was showing is the one it comes back to.
        else if (Mode == WorkspaceMode.Agent && Host.Selected is { IsAgent: true } thread) Host.NoteAgentThread(thread);
        if (Mode != target) Mode = target;
        // Code mode with its chat panel hidden: the chat it opens shows.
        if (target == WorkspaceMode.Code && !Code.ShowChat) Code.ShowChat = true;
        Select(id);
    }

    /// <summary>The mode a chat opens in from <paramref name="current"/>: Agent mode for an Agent mode thread; Chat mode for any
    /// other chat when Agent mode or Automations is showing; otherwise the mode that is showing (Chat and Code list the same
    /// chats).</summary>
    public static WorkspaceMode RevealMode(WorkspaceMode current, bool agentThread) =>
        agentThread ? WorkspaceMode.Agent
        : current is WorkspaceMode.Agent or WorkspaceMode.Automations ? WorkspaceMode.Chat
        : current;

    /// <summary>At launch: an error in the chat that is open with the window in front needs no badge, and the PC stays awake while
    /// anything works.</summary>
    private void StartRunControl()
    {
        Host.UserIsLooking = id => id == Host.SelectedId && Application.Current?.MainWindow?.IsActive == true;
        Host.WatchKeepAwake();
        // Keep computer awake, when it was left on (AgentHost.KeepAwake.cs).
        Host.ReconcileKeepComputerAwake();
    }
}
