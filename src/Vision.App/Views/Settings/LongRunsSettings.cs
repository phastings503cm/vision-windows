using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Vision.App.Infrastructure;
using Vision.App.Model;

namespace Vision.App.Views.Settings;

// MARK: - Settings › General › Power and › Usage limits (Vision for macOS 0.24, 9536fa6)
//
// Keep computer awake (also the top bar's sun button and /awake) and its display option; and whether a used-up usage window
// (Kimi Code's five-hour limit, a coding plan's) is waited out with a countdown and the turn carried on by itself.

internal static class LongRunsSettings
{
    public static void AddTo(Panel page, AppModel model)
    {
        var config = model.Config;

        page.Children.Add(Ui.Section("Power"));
        var display = Ui.Toggle(config.KeepDisplayAwake,
            on => model.Host.SetKeepComputerAwake(config.KeepComputerAwake, display: on));
        display.IsEnabled = config.KeepComputerAwake;
        var awake = Ui.Toggle(config.KeepComputerAwake, on =>
        {
            model.Host.SetKeepComputerAwake(on);
            display.IsEnabled = on;
        });
        page.Children.Add(Ui.Row("Keep computer awake",
            "The PC doesn't idle-sleep while it's on, whether or not an agent is working.",
            awake, Icons.Awake).WithHelp(
            "While it's on, the PC doesn't idle-sleep, whether or not an agent is working (Vision always stays up while agents " +
            "work). Closing a laptop's lid or pressing the power button still does what Windows' power settings say. Also the " +
            "top bar's sun button and /awake."));
        page.Children.Add(Ui.Row("Keep the display on too", "The screen doesn't turn off either while Keep computer awake is on.",
            display, Icons.Laptop));

        page.Children.Add(Ui.Section("Usage limits"));
        var waitOut = Ui.Toggle(config.WaitOutUsageLimits, on => model.Host.SetWaitOutUsageLimits(on));
        page.Children.Add(Ui.Row("Wait out usage limits and carry on",
            "When a plan's usage window is spent, the chat waits for it to reset and picks up by itself.",
            waitOut, Icons.Stopwatch).WithHelp(
            "When a provider says its usage window is spent (HTTP 429 — Kimi Code's five-hour limit, for one), the chat waits " +
            "until the window resets, with a countdown, and then picks up where it stopped by itself. Off: such a refusal ends " +
            "the turn at once."));

        // The top bar and /awake change the same settings while this page is open.
        void Sync(object? sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(AppConfig.KeepComputerAwake):
                    Show(awake, config.KeepComputerAwake);
                    display.IsEnabled = config.KeepComputerAwake;
                    break;
                case nameof(AppConfig.KeepDisplayAwake):
                    Show(display, config.KeepDisplayAwake);
                    break;
                case nameof(AppConfig.WaitOutUsageLimits):
                    Show(waitOut, config.WaitOutUsageLimits);
                    break;
            }
        }
        awake.Loaded += (_, _) =>
        {
            config.PropertyChanged -= Sync;
            config.PropertyChanged += Sync;
        };
        awake.Unloaded += (_, _) => config.PropertyChanged -= Sync;
    }

    private static void Show(CheckBox toggle, bool on)
    {
        if (toggle.IsChecked == on) return;
        toggle.IsChecked = on;
        toggle.Content = on ? "On" : "Off";
    }
}
