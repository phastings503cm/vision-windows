using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using ICSharpCode.AvalonEdit.Editing;
using Vision.App.Model;
using Vision.App.Model.Voice;

namespace Vision.App.Views;

// MARK: - Voice input in the window: Ctrl+Shift+Space, Esc, and Session › Start Voice Input / Stop Speaking
//
// Ctrl+Shift+Space types what you say into whichever text box has the keyboard focus — the prompt, the code editor, a field —
// and into the prompt when none does (opening a chat when none is open); again, Esc or the bar's Stop stops. (Vision for
// macOS's ⇧⌘S; Ctrl+Shift+S is Save All here.) While it listens, Esc stops it wherever the focus is in the window, before
// anything else hears the key. Session › Stop Speaking quiets a reply being read.

public partial class MainWindow
{
    private void InitVoice()
    {
        var dictation = DictationController.Shared;
        dictation.ComposerProvider = DictationComposer;
        dictation.FocusedProvider = DictationFocused;
        dictation.OpenNewChat = () =>
        {
            if (Model.Mode == WorkspaceMode.Automations) Model.SwitchModeForChosenChat(WorkspaceMode.Chat);
            // With an empty prompt: what is said isn't sent along with something left unsent before (that waits for the next new chat).
            Model.NewChat(emptyBox: true);
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        };
        PreviewKeyDown += OnVoicePreviewKeyDown;
        if (VoiceMenuItem.Parent is MenuItem session) session.SubmenuOpened += (_, _) => UpdateVoiceMenu();
    }

    /// <summary>Ctrl+Shift+Space: voice input into the focused text box (else the prompt), or stop.</summary>
    private void RegisterVoiceShortcut() =>
        InputBindings.Add(new KeyBinding(new RelayCommand(() => DictationController.Shared.Toggle()), Key.Space, ModifierKeys.Control | ModifierKeys.Shift));

    /// <summary>The prompt on screen, ready for dictated words: a chat opened when there is none, the chat panel shown in Code
    /// mode, Chat mode instead of Automations (which has no prompt).</summary>
    private IDictationSink? DictationComposer()
    {
        if (Model.Mode == WorkspaceMode.Automations) Model.Mode = WorkspaceMode.Chat;
        if (Model.Host.Selected is null) Model.NewChat();
        if (Model.IsCodeMode && !Model.Code.ShowChat) Model.Code.ShowChat = true;
        return _chatView.DictationSink();
    }

    /// <summary>The text box with the keyboard focus, when it takes typing: the prompt, the code editor, or any other editable
    /// box in the window (not a password box, nor a read-only transcript text). Null otherwise: the prompt then takes the words.</summary>
    private IDictationSink? DictationFocused()
    {
        switch (Keyboard.FocusedElement)
        {
            case TextBox box when _chatView.IsComposer(box):
                return _chatView.DictationSink();
            case TextBox { IsReadOnly: false, IsEnabled: true } box when Window.GetWindow(box) == this:
                return new TextBoxSink(box);
            case TextArea { IsEnabled: true } area when area.ReadOnlySectionProvider.CanInsert(area.Caret.Offset) && Window.GetWindow(area) == this:
                return new EditorSink(area);
            default:
                return null;
        }
    }

    /// <summary>Esc with no modifiers stops listening wherever the focus is, before the prompt (or anything else) hears it.</summary>
    private void OnVoicePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || (Keyboard.Modifiers & ~ModifierKeys.Windows) != ModifierKeys.None) return;
        if (DictationController.Shared.Phase != DictationPhase.Listening) return;
        DictationController.Shared.Stop();
        e.Handled = true;
    }

    private void UpdateVoiceMenu()
    {
        VoiceMenuItem.Header = DictationController.Shared.IsActive ? "Stop V_oice Input" : "Start V_oice Input";
        StopSpeakingMenuItem.IsEnabled = SpeechReader.Shared.IsSpeaking;
    }

    // Once the menu has closed and given the focus back, so the words go where the focus was.
    private void Voice_Click(object sender, RoutedEventArgs e) =>
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, DictationController.Shared.Toggle);

    private void StopSpeaking_Click(object sender, RoutedEventArgs e) => SpeechReader.Shared.Stop();
}
