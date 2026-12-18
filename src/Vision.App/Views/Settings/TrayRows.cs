using System.Windows;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.App.Views.Dialogs;
using Vision.App.Views.Tray;

namespace Vision.App.Views.Settings;

/// <summary>Settings › General › Windows: the rows for Vision's icon in the notification area.</summary>
internal static class TrayRows
{
    public static IEnumerable<UIElement> Make(AppConfig config)
    {
        // Vision for macOS's "Keep running when the window is closed" (on by default there; off here, where closing an app's window
        // quits it unless it says otherwise).
        yield return Ui.Row("Keep running in the notification area when the window is closed",
            "Task lists, automations, background agents and the API server keep working. Vision's icon in the notification area " +
            "brings the window back; its menu has Quit, and so does File › Exit.",
            Ui.Toggle(config.KeepRunningInTray, on => config.KeepRunningInTray = on), Icons.Tray);

        // Whether the key works, not only whether it's on: another app may have taken it since it was turned on.
        var hotkeyNote = Ui.Status(TrayController.Current?.HotkeyProblem ?? "", "SystemFillColorCautionBrush");
        hotkeyNote.Visibility = hotkeyNote.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        yield return Ui.Row("Ctrl+Alt+Space opens the launcher",
            "From any app, open the tray icon's New agent launcher: type a task, Enter starts it in the background. Off unless you " +
            "turn it on, because some keyboard tools use this key too.",
            Ui.Toggle(config.LauncherHotkey, on =>
            {
                config.LauncherHotkey = on;
                var problem = TrayController.Current?.ApplyHotkey();
                hotkeyNote.Text = problem ?? "";
                hotkeyNote.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
                if (problem is not null) Dialog.Info("Ctrl+Alt+Space doesn't work here", problem);
            }), Icons.Keyboard, below: hotkeyNote);
    }
}
