using System.Windows;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;

namespace Vision.App.Views;

// MARK: - The Color Theme quick picker (Ctrl+Alt+T, View › Color Theme…)

public partial class MainWindow
{
    private ThemePickerWindow? _themePicker;
    private static bool _themeKeyEverywhere;

    /// <summary>Ctrl+Alt+T opens the Color Theme picker from this window and from every other one (Settings, the vault…), over
    /// whichever window is in front.</summary>
    private void RegisterThemePickerShortcut()
    {
        InputBindings.Add(new KeyBinding(new RelayCommand(() => ShowThemePicker()), Key.T, ModifierKeys.Control | ModifierKeys.Alt));
        if (_themeKeyEverywhere) return;
        _themeKeyEverywhere = true;
        CommandManager.RegisterClassInputBinding(typeof(Window), new KeyBinding(new RelayCommand<object?>(_ =>
        {
            if (Application.Current?.MainWindow is MainWindow main) main.ShowThemePicker();
        }), Key.T, ModifierKeys.Control | ModifierKeys.Alt));
    }

    /// <summary>The Color Theme picker over the window in front: type to filter, Up/Down preview, Enter keeps, Esc goes back.</summary>
    public void ShowThemePicker()
    {
        // Open, or still coming up (a held Ctrl+Alt+T repeats before the first one has loaded): that one, not a second.
        if (_themePicker is { } open)
        {
            open.Activate();
            return;
        }
        var owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w is not ThemePickerWindow) ?? this;
        var picker = new ThemePickerWindow(Model.Config);
        _themePicker = picker;
        picker.Closed += (_, _) =>
        {
            if (ReferenceEquals(_themePicker, picker)) _themePicker = null;
        };
        try
        {
            picker.ShowOver(owner);
        }
        catch (InvalidOperationException)
        {
            // The window in front is closing: no picker this time, and the next Ctrl+Alt+T makes a new one.
            _themePicker = null;
        }
    }

    // Once the menu has closed and given the focus back, so the picker keeps it.
    private void ColorTheme_Click(object sender, RoutedEventArgs e) =>
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, ShowThemePicker);
}
