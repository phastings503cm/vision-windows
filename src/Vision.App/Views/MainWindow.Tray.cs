using System.Windows;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.App.Views.Tray;

namespace Vision.App.Views;

// MARK: - The window, as the tray icon, its launcher and vision:// links see it
//
// The window comes forward for the links that need it (vision://open, vision://agents, vision://status) and for the tray's Open
// Vision. With Settings › General › Windows › "Keep running in the notification area when the window is closed" on, the window's
// X only hides it: task lists, automations, background agents and the API server keep working, and the icon brings it back.
// File › Exit and the icon's Quit always quit (asking first when agents are working).

public partial class MainWindow : ITrayWindow
{
    /// <summary>File › Exit or the tray's Quit is closing the window: it quits rather than hiding in the notification area.</summary>
    private bool _quitRequested;

    /// <summary>Windows is signing out or shutting down, or an installer is closing Vision: the window closes for good (WPF closes
    /// it whatever Closing says), so it must not hide or say "still running" on its way out.</summary>
    private bool _sessionEnding;

    /// <summary>The session is ending (Application.SessionEnding, hooked by the tray): the X quits from now on.</summary>
    internal void NoteSessionEnding() => _sessionEnding = true;

    /// <summary>The window forward — unless it is closing: while its quit question is open WPF allows no Show (nor a second Close),
    /// and that question is what is in front. False then. The tray, its launcher and links come here, and any of them can be used
    /// while that question waits.</summary>
    private bool TryBringToFront()
    {
        try
        {
            BringToFront();
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    void ITrayWindow.BringToFront() => TryBringToFront();

    /// <summary>"What is Vision working on" (the tray icon, a vision://status link): the window forward with the activity menu
    /// open.</summary>
    public void ShowActivity()
    {
        if (!TryBringToFront()) return;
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
        if (!TryBringToFront()) return;
        Sidebar.ActiveAgents?.Refresh();
    }

    /// <summary>Quit Vision: closing then never just hides the window, and still asks first when agents are working or files are
    /// unsaved (the window comes forward for that question).</summary>
    public void QuitVision()
    {
        _quitRequested = true;
        try
        {
            // Already closing: the question it is asking decides.
            if (!TryBringToFront()) return;
            Close();
        }
        finally
        {
            // Still open: the question was answered Cancel or Keep Working, and the next X is an ordinary one again.
            _quitRequested = false;
        }
    }

    /// <summary>The window's X with "Keep running in the notification area" on and the icon there: hide the window instead of
    /// quitting, and the first time say where Vision went. True when it was hidden (the close is cancelled).</summary>
    private bool HideInsteadOfClosing()
    {
        if (!TrayClosing.Hides(Model.Config.KeepRunningInTray, TrayController.Current?.IconShown == true, _quitRequested || _sessionEnding))
            return false;
        SavePlacement();
        Hide();
        if (TrayClosing.SaysStillRunning(Model.Config))
            TrayController.Current?.SayStillRunning();
        return true;
    }
}
