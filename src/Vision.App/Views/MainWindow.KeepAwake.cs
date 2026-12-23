using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Vision.App.Infrastructure;
using Vision.App.Model;

namespace Vision.App.Views;

// MARK: - Keep computer awake in the top bar (Vision for macOS 0.24's cup, 9536fa6)
//
// A sun button: a click turns Keep computer awake on or off; a right-click opens a menu with both switches (the PC, and the
// display too). Lit while it's on. The same setting is in Settings › General › Power and /awake.

public partial class MainWindow
{
    private void InitKeepAwake()
    {
        Model.Config.PropertyChanged += OnKeepAwakeConfigChanged;
        UpdateKeepAwakeButton();
    }

    private void OnKeepAwakeConfigChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppConfig.KeepComputerAwake) or nameof(AppConfig.KeepDisplayAwake)) UpdateKeepAwakeButton();
    }

    private void UpdateKeepAwakeButton()
    {
        var on = Model.Config.KeepComputerAwake;
        var display = on && Model.Config.KeepDisplayAwake;
        if (on)
        {
            KeepAwakeButton.SetResourceReference(BackgroundProperty, "SubtleFillColorSecondaryBrush");
            KeepAwakeButton.SetResourceReference(ForegroundProperty, "SystemFillColorCautionBrush");
        }
        else
        {
            KeepAwakeButton.ClearValue(BackgroundProperty);
            KeepAwakeButton.ClearValue(ForegroundProperty);
        }
        KeepAwakeButton.ToolTip = on
            ? $"Keep computer awake is on{(display ? ", display included" : "")} — click to let the PC sleep again (/awake off). Right-click for the display."
            : "Keep computer awake: click so the PC doesn't sleep until you turn it off (/awake on). Right-click for the display.";
        // A screen reader hears it too.
        AutomationProperties.SetItemStatus(KeepAwakeButton, on ? (display ? "On, display included" : "On") : "Off");
    }

    private void KeepAwake_Click(object sender, RoutedEventArgs e) =>
        Model.Host.SetKeepComputerAwake(!Model.Config.KeepComputerAwake);

    private void KeepAwake_RightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        var menu = new ContextMenu();
        var awake = new MenuItem { Header = "Keep Computer Awake", IsCheckable = true, IsChecked = Model.Config.KeepComputerAwake };
        awake.Click += (_, _) => Model.Host.SetKeepComputerAwake(awake.IsChecked);
        menu.Items.Add(awake);
        var display = new MenuItem { Header = "Keep the Display On Too", IsCheckable = true, IsChecked = Model.Config.KeepDisplayAwake };
        // Asking for the display turns the whole thing on: a screen kept on by a PC that sleeps means nothing.
        display.Click += (_, _) => Model.Host.SetKeepComputerAwake(Model.Config.KeepComputerAwake || display.IsChecked, display.IsChecked);
        menu.Items.Add(display);
        menu.Items.Add(new Separator());
        menu.Items.Add(Menus.Item("Power Settings…", () => ShowSettings(SettingsTab.General, null), Icons.Settings));
        Menus.Open(menu, KeepAwakeButton);
    }
}
