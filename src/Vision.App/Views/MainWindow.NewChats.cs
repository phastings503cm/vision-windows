using System.Windows;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;

namespace Vision.App.Views;

// MARK: - Session › Clear Prompt (Vision for macOS 0.26: ⌥⌘⌫; here Ctrl+Alt+Backspace)
//
// Wipes the prompt box on screen clean, as the eraser beside Send does: the text, pictures, files and folders, and the saved copy.
// Ctrl+Z in the prompt brings the text back. Nothing happens in Automations, or with no chat open.

public partial class MainWindow
{
    /// <summary>Ctrl+Alt+Backspace: Clear Prompt, from anywhere in the window (the prompt box itself has no use for the keys).</summary>
    private void RegisterClearPromptShortcut()
    {
        Model.ClearPromptRequested += _chatView.ClearPrompt;
        InputBindings.Add(new KeyBinding(new RelayCommand(Model.ClearPrompt), Key.Back, ModifierKeys.Control | ModifierKeys.Alt));
    }

    private void ClearPrompt_Click(object sender, RoutedEventArgs e) => Model.ClearPrompt();
}
