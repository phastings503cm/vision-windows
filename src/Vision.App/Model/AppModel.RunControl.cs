using System.Windows;

namespace Vision.App.Model;

// MARK: - Run control at the app's level: opening a chat where it lives, and the watches a launch starts

public sealed partial class AppModel
{
    /// <summary>Open a chat in the mode that lists it, in one step (AppModel.OpenAcrossModes.cs): an Agent mode thread in Agent
    /// mode; any other chat, when Agent mode or Automations is showing, in Code mode if it is a code chat and Chat mode otherwise
    /// (Code mode lists the same chats as Chat mode, so either one stays). Used by the Active Agents rows (a subagent opens the
    /// chat that started it), the activity menu, the memory timeline, the task list's Open chat, search and the archive.</summary>
    public void Reveal(string id)
    {
        if (Host.Session(id) is not { } session) return;
        // (Leaving Agent mode, the thread that was showing is the one it comes back to: MoveMode notes it.)
        Open(id, RevealMode(Mode, session.IsAgent, session.IsCodeChat));
    }

    /// <summary>The mode a chat opens in from <paramref name="current"/>: Agent mode for an Agent mode thread; for any other chat,
    /// when Agent mode or Automations is showing, Code mode for a code chat (<paramref name="inCode"/>) and Chat mode otherwise;
    /// otherwise the mode that is showing (Chat and Code list the same chats).</summary>
    public static WorkspaceMode RevealMode(WorkspaceMode current, bool agentThread, bool inCode = false) =>
        current.ModeShowing(agentThread, inCode) ?? current;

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
