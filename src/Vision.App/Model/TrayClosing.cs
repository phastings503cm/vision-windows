namespace Vision.App.Model;

/// <summary>What closing the window does with "Keep running in the notification area when the window is closed" (Vision for
/// macOS's daemon mode).</summary>
public static class TrayClosing
{
    /// <summary>Whether the window's X hides the window rather than quitting: only with the setting on, the icon in the notification
    /// area to bring it back (no icon, no way back: it quits), and no quit asked for (File › Exit, the icon's Quit).</summary>
    public static bool Hides(bool keepRunning, bool iconShown, bool quitRequested) => keepRunning && iconShown && !quitRequested;

    /// <summary>Whether to say "Vision is still running" now: the first time only, remembered in the settings.</summary>
    public static bool SaysStillRunning(AppConfig config)
    {
        if (config.TrayNoticeShown) return false;
        config.TrayNoticeShown = true;
        return true;
    }
}
