using System.Windows;
using Vision.App.Model;
using Vision.App.Views;

namespace Vision.App;

// MARK: - Active Agents, as the sidebar shows them

public sealed partial class SelfTest
{
    /// <summary>The sidebar's Active Agents list unfolded, with a chat working (its main agent, a subagent, a background reviewer):
    /// the "CHATS" or "CODE AGENTS" heading, the row and its Stop button; then folded again, and empty once the chat is idle.</summary>
    private async Task CaptureActiveAgents(MainWindow window, AppModel model, SessionVM chat)
    {
        var config = model.Config;
        var wasCollapsed = config.SidebarActiveAgentsCollapsed;
        try
        {
            if (window.Sidebar.ActiveAgents is not { } panel) throw new InvalidOperationException("the sidebar has no Active Agents list");
            config.SidebarActiveAgentsCollapsed = false;
            panel.Refresh();
            await Settle(600);
            var texts = panel.DrawnTexts();
            var heading = chat.WorkspacePath is null ? "CHATS" : "CODE AGENTS";
            if (!texts.Contains(heading)) throw new InvalidOperationException($"no “{heading}” heading: {string.Join(" | ", texts)}");
            if (!texts.Contains(chat.Title)) throw new InvalidOperationException($"no row for “{chat.Title}”: {string.Join(" | ", texts)}");
            if (panel.StopButtonCount == 0) throw new InvalidOperationException("the working chat's row has no Stop button");
            Capture(window, "active-agents");

            chat.Running = false;
            panel.Refresh();
            await Settle(300);
            if (panel.DrawnTexts().Contains(chat.Title)) throw new InvalidOperationException("an idle chat is still listed");
            chat.Running = true;
        }
        catch (Exception error)
        {
            Fail("active-agents", error);
        }
        finally
        {
            config.SidebarActiveAgentsCollapsed = wasCollapsed;
        }
    }
}
