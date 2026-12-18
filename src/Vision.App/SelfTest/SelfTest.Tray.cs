using Vision.App.Model;
using Vision.App.Views;
using Vision.App.Views.Tray;

namespace Vision.App;

// MARK: - The notification-area icon, its launcher, and vision://agents

public sealed partial class SelfTest
{
    /// <summary>Installs the tray as a launch does — the icon in the notification area, or none where there is no notification area
    /// (a CI runner may have none), which must not fail — then opens the launcher and checks its Active Agents rows against the
    /// host's, captures it, and closes it (it stops following the chats). Last, vision://agents unfolds the sidebar's list. A
    /// failure is reported under "tray".</summary>
    private async Task CaptureTray(MainWindow window, AppModel model)
    {
        var config = model.Config;
        var wasCollapsed = config.SidebarActiveAgentsCollapsed;
        try
        {
            var tray = TrayController.Install(model, window);
            Note($"tray: {(tray.IconShown ? "the icon is in the notification area" : "no notification area here (links and the Jump List still work)")}");

            tray.ShowLauncher();
            if (tray.Launcher is not { } launcher) throw new InvalidOperationException("the launcher didn't open");
            if (!launcher.IsFollowing) throw new InvalidOperationException("the open launcher doesn't follow the chats");
            await Settle(600);
            launcher.Refresh();
            var agents = model.Host.ActiveAgentList();
            var header = agents.Count == 0 ? "ACTIVE AGENTS" : $"ACTIVE AGENTS · {agents.Count}";
            if (launcher.AgentsHeader != header) throw new InvalidOperationException($"the launcher says “{launcher.AgentsHeader}”, not “{header}”");
            if (!launcher.AgentTitles.SequenceEqual(agents.Select(a => a.Title)))
                throw new InvalidOperationException($"the launcher lists {string.Join(" | ", launcher.AgentTitles)}");
            if (!launcher.QueueLine.StartsWith("Task lists: ", StringComparison.Ordinal))
                throw new InvalidOperationException($"the task lists' line says “{launcher.QueueLine}”");
            Note($"launcher: {launcher.AgentsHeader}; {launcher.QueueLine}");
            Capture(launcher, "tray-launcher");
            launcher.Dismiss();
            if (launcher.IsFollowing) throw new InvalidOperationException("the closed launcher still follows the chats");

            config.SidebarActiveAgentsCollapsed = true;
            tray.HandleLink("vision://agents");
            await Settle(400);
            if (config.SidebarActiveAgentsCollapsed) throw new InvalidOperationException("vision://agents left Active Agents folded");
            if (window.Sidebar.Visibility != System.Windows.Visibility.Visible) throw new InvalidOperationException("vision://agents left the sidebar hidden");
        }
        catch (Exception error)
        {
            Fail("tray", error);
        }
        finally
        {
            config.SidebarActiveAgentsCollapsed = wasCollapsed;
        }
    }
}
