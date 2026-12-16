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

    /// <summary>Show a launched agent's chat, in the mode it belongs to.</summary>
    public void OpenLaunched(SessionVM session)
    {
        if (Host.Session(session.Id) is null) return;
        Mode = session.IsAgent ? WorkspaceMode.Agent
            : session.WorkspacePath is not null && Mode == WorkspaceMode.Code ? WorkspaceMode.Code
            : WorkspaceMode.Chat;
        Select(session.Id);
    }

    /// <summary>What is working now, as the activity menu lists it.</summary>
    public IReadOnlyList<ActivityItem> ActivityNow() => Host.ActivityItems();
}
