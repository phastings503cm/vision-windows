using System.IO;
using Vision.App.Model;

namespace Vision.App.Tests;

/// <summary>Closing the window with "Keep running in the notification area when the window is closed" (Vision for macOS's daemon
/// mode): when the X hides the window rather than quitting, that the setting is remembered, and that "Vision is still running" is
/// said once.</summary>
public sealed class TrayClosingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-tray-{Guid.NewGuid():N}");

    public TrayClosingTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Cleaned eventually.
        }
    }

    [Fact]
    public void ClosingHidesTheWindowOnlyWhenAskedAndTheIconIsThere()
    {
        Assert.True(TrayClosing.Hides(keepRunning: true, iconShown: true, quitRequested: false));
        // File › Exit or the icon's Quit quits.
        Assert.False(TrayClosing.Hides(keepRunning: true, iconShown: true, quitRequested: true));
        // No icon in the notification area: no way back, so it quits.
        Assert.False(TrayClosing.Hides(keepRunning: true, iconShown: false, quitRequested: false));
        // The default: the window's X quits, as Windows apps do.
        Assert.False(TrayClosing.Hides(keepRunning: false, iconShown: true, quitRequested: false));
    }

    [Fact]
    public void KeepRunningIsRememberedAndStillRunningIsSaidOnce()
    {
        var path = Path.Combine(_dir, "settings.json");
        var config = new AppConfig(path);
        Assert.False(config.KeepRunningInTray); // off unless turned on
        config.KeepRunningInTray = true;
        Assert.True(TrayClosing.SaysStillRunning(config));
        Assert.False(TrayClosing.SaysStillRunning(config));
        config.SaveNow();
        var again = new AppConfig(path);
        Assert.True(again.KeepRunningInTray);
        Assert.True(again.TrayNoticeShown);
        Assert.False(TrayClosing.SaysStillRunning(again));
        // Settings written before the setting existed load with it off.
        File.WriteAllText(path, "{\"wizardCompleted\":true}");
        Assert.False(new AppConfig(path).KeepRunningInTray);
    }
}
