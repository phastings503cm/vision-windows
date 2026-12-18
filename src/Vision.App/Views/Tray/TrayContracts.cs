using System.Windows.Threading;

namespace Vision.App.Views.Tray;

/// <summary>What the tray icon, links and the Jump List need from the main window (MainWindow.Tray.cs). The tray is driven through
/// this, so the app tests can hand it a window of their own.</summary>
public interface ITrayWindow
{
    Dispatcher Dispatcher { get; }

    /// <summary>The window in front: shown again from the notification area, restored when minimised.</summary>
    void BringToFront();

    /// <summary>The window in front with the activity menu open ("What is Vision working on", vision://status).</summary>
    void ShowActivity();

    /// <summary>The window in front with the sidebar showing (vision://agents unfolds its Active Agents first).</summary>
    void ShowActiveAgents();

    /// <summary>Quit Vision, as File › Exit does: it asks first when agents are working, and closing never just hides the window.</summary>
    void QuitVision();
}

/// <summary>What the launcher asks of the tray: the window, Settings, Stop All (asked first) and Quit.</summary>
public interface ILauncherHost
{
    void OpenMain();

    void OpenSettings();

    void StopAllAsking();

    void Quit();
}
