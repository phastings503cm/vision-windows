using System.Windows;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.App.Views.Tray;

namespace Vision.App.Views;

// MARK: - The window, as the tray icon, its launcher and vision:// links see it
//
// The window comes forward for the links that need it (vision://open, vision://agents, vision://status) and for the tray's Open
// Vision. File › Exit and the icon's Quit quit (asking first when agents are working).

public partial class MainWindow : ITrayWindow
{
    /// <summary>"What is Vision working on" (the tray icon, a vision://status link): the window forward with the activity menu
    /// open.</summary>
    public void ShowActivity()
    {
        BringToFront();
        // Once the window has the focus: a popup opened while it is still coming forward closes again.
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            ActivityPopup.IsOpen = true;
            _activityMenu.Refresh();
        });
    }

    /// <summary>vision://agents: the window forward with the sidebar showing (and its Active Agents list, unfolded by the tray).</summary>
    public void ShowActiveAgents()
    {
        if (Sidebar.Visibility != Visibility.Visible) ToggleSidebar();
        BringToFront();
        Sidebar.ActiveAgents?.Refresh();
    }

    /// <summary>Quit Vision: it still asks first when agents are working or files are unsaved (the window comes forward for that
    /// question).</summary>
    public void QuitVision()
    {
        BringToFront();
        Close();
    }
}
