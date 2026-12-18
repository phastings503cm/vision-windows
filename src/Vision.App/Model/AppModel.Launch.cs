using Vision.Core;

namespace Vision.App.Model;

// Agents started from the tray launcher, a vision:// link or the Jump List (AgentHost.Launch.cs).
public sealed partial class AppModel
{
    /// <summary>The launcher's starting mode for the window's: Automations means code.</summary>
    public static AgentLaunchMode LaunchMode(WorkspaceMode mode) => mode switch
    {
        WorkspaceMode.Chat => AgentLaunchMode.Chat,
        WorkspaceMode.Agent => AgentLaunchMode.Agent,
        _ => AgentLaunchMode.Code,
    };

    /// <summary>Start an agent in the background, in its own chat (code mode with no project named works in the open one).</summary>
    public AgentLaunchOutcome LaunchAgent(AgentLaunchRequest request, string source) => Host.LaunchAgent(request, Project, source);

    /// <summary>Show a launched agent's chat, in the mode that lists it (Vision for macOS's reveal(sessionID:)).</summary>
    public void OpenLaunched(SessionVM session) => Reveal(session.Id);

    /// <summary>What is working right now, read once: the same rows as the sidebar's Active Agents.</summary>
    public IReadOnlyList<ActiveAgent> ActiveAgentsNow() => Host.ActiveAgentList();
}
