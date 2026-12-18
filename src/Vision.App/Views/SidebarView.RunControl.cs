using System.Windows;
using System.Windows.Controls;
using Vision.App.Model;
using Vision.App.Views.Chat;

namespace Vision.App.Views;

// MARK: - Force Stop from a chat's right-click menu
//
// A chat still stopping 10 seconds after Stop (AgentHost.ForceStopDelay) can be let go of from the composer's Force Stop button;
// its right-click menu offers the same while it is stopping, so a chat that isn't open can be force-stopped too. The item shows
// while the chat is stopping and can be chosen once Force Stop is offered.

public partial class SidebarView
{
    private const string ForceStopTag = "ForceStop";

    /// <summary>The chat's menu opens (ChatMenu_Opened, SidebarView.Archive.cs): Force Stop can be chosen once the chat has been
    /// stopping long enough.</summary>
    private static void OfferForceStop(ContextMenu menu, SessionVM session)
    {
        foreach (var item in menu.Items.OfType<MenuItem>().Where(i => Equals(i.Tag, ForceStopTag)))
        {
            var offered = AgentHost.OffersForceStop(session, DateTimeOffset.Now);
            item.IsEnabled = offered;
            item.ToolTip = offered
                ? ChatView.ForceStopTooltip
                : $"Offered once the chat has been stopping for {AgentHost.ForceStopDelay.TotalSeconds:0} seconds — Stop is still winding it down.";
        }
    }

    private void ForceStopSession_Click(object sender, RoutedEventArgs e)
    {
        if (SessionOf(sender) is { } session && AgentHost.OffersForceStop(session, DateTimeOffset.Now))
            _model.Host.ForceStopSession(session.Id);
        e.Handled = true;
    }
}
