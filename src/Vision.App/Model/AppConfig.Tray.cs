using CommunityToolkit.Mvvm.ComponentModel;

namespace Vision.App.Model;

// MARK: - The notification-area icon and its launcher (Settings › General › Windows)

public sealed partial class AppConfig
{
    /// <summary>Ctrl+Alt+Space opens the tray launcher from any app. Off unless turned on: keyboard tools use that key too.</summary>
    [ObservableProperty] private bool _launcherHotkey;

    /// <summary>"Keep running in the notification area when the window is closed": the window's X hides it, and Vision's icon
    /// brings it back (Vision for macOS's daemon mode, "daemon.mode.v1"). Off by default on Windows, where closing an app's window
    /// quits it unless it says otherwise; File › Exit and the icon's Quit always quit. Stored as "keepRunningInTray".</summary>
    [ObservableProperty] private bool _keepRunningInTray;

    /// <summary>The "Vision is still running" notification has been shown (it is shown the first time only).</summary>
    [ObservableProperty] private bool _trayNoticeShown;
}
