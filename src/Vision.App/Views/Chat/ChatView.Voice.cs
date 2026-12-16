using System.Windows;
using System.Windows.Threading;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Chat;

// MARK: - Voice in the chat
//
// The microphone beside the prompt's + (and Ctrl+Shift+Space, Edit › Start Voice Input) types what you say into the prompt
// at the caret; the bar above the prompt shows that it is listening, for how long, and how to stop — or why it couldn't,
// with a button to the Windows Settings page that fixes it. "Read replies aloud" reads each reply in the chat on screen
// when its turn ends.

public partial class ChatView
{
    /// <summary>Whether the chat on screen was running, so a turn's end is noticed (not a switch to an idle chat).</summary>
    private bool _wasRunning;
    private DispatcherTimer? _voiceClock;

    private void InitVoice()
    {
        var voice = VoiceInput.Shared;
        voice.PropertyChanged += (_, _) => UpdateVoiceBar();
        SpeechReader.Shared.Failed += voice.Report;
        SpeechReader.Shared.Rate = _model.Config.ReadAloudRate;
        _model.Config.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppConfig.ReadAloudRate)) SpeechReader.Shared.Rate = _model.Config.ReadAloudRate;
        };
        UpdateVoiceBar();
    }

    /// <summary>Ctrl+Shift+Space and the microphone: start listening into this chat's prompt, or stop.</summary>
    public void ToggleVoiceInput()
    {
        var voice = VoiceInput.Shared;
        if (voice.IsActive)
        {
            voice.Stop();
            return;
        }
        if (_session is not { } session) return;
        // The words go in at the caret, where it was left.
        Composer.Focus();
        var config = _model.Config;
        voice.Start(new ComposerDictation(this, session.Id),
            new DictationOptions { SendOnSilence = config.VoiceSendOnSilence, VoiceSend = config.VoiceSendPhrase });
    }

    private void Mic_Click(object sender, RoutedEventArgs e) => ToggleVoiceInput();

    private void VoiceStop_Click(object sender, RoutedEventArgs e) => VoiceInput.Shared.Stop();

    private void VoiceDismiss_Click(object sender, RoutedEventArgs e) => VoiceInput.Shared.Problem = null;

    private void VoiceSettings_Click(object sender, RoutedEventArgs e)
    {
        if (VoiceInput.Shared.Problem?.SettingsUri is { } uri) ShellIntegration.Open(uri);
    }

    private void UpdateVoiceBar()
    {
        var voice = VoiceInput.Shared;
        var active = voice.IsActive;
        MicButton.SetResourceReference(ForegroundProperty, active ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush");
        MicButton.ToolTip = active ? "Stop listening (Ctrl+Shift+Space)" : "Voice input: type by talking (Ctrl+Shift+Space)";
        System.Windows.Automation.AutomationProperties.SetName(MicButton, active ? "Stop voice input" : "Start voice input");

        if (active)
        {
            VoiceBar.Visibility = Visibility.Visible;
            VoiceGlyph.Text = Icons.Microphone;
            VoiceGlyph.SetResourceReference(ForegroundProperty,
                voice.Phase == VoiceInput.VoicePhase.Listening ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush");
            VoiceHint.Text = voice.SendsByItself ? "sends when you stop · Esc to stop" : "Esc or Ctrl+Shift+Space to stop";
            VoiceHint.Visibility = Visibility.Visible;
            VoiceStopButton.Visibility = Visibility.Visible;
            VoiceStopButton.IsEnabled = voice.Phase != VoiceInput.VoicePhase.Finishing;
            VoiceSettingsButton.Visibility = Visibility.Collapsed;
            VoiceDismissButton.Visibility = Visibility.Collapsed;
            ShowVoiceStatus();
            _voiceClock ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => ShowVoiceStatus(), Dispatcher);
            _voiceClock.Start();
            return;
        }
        _voiceClock?.Stop();
        if (voice.Problem is { } problem)
        {
            VoiceBar.Visibility = Visibility.Visible;
            VoiceGlyph.Text = Icons.Warning;
            VoiceGlyph.SetResourceReference(ForegroundProperty, "SystemFillColorCriticalBrush");
            VoiceStatus.Text = problem.Message;
            VoiceHint.Visibility = Visibility.Collapsed;
            VoiceStopButton.Visibility = Visibility.Collapsed;
            VoiceSettingsButton.Visibility = problem.SettingsUri is null ? Visibility.Collapsed : Visibility.Visible;
            VoiceDismissButton.Visibility = Visibility.Visible;
            return;
        }
        VoiceBar.Visibility = Visibility.Collapsed;
    }

    /// <summary>"Listening 0:12", "Starting…", "Finishing…".</summary>
    private void ShowVoiceStatus()
    {
        var voice = VoiceInput.Shared;
        VoiceStatus.Text = voice.Phase switch
        {
            VoiceInput.VoicePhase.Starting => "Starting…",
            VoiceInput.VoicePhase.Finishing => "Finishing…",
            _ => "Listening  " + DictationSession.Elapsed(DateTimeOffset.UtcNow - (voice.StartedAt ?? DateTimeOffset.UtcNow)),
        };
    }

    /// <summary>A turn in the chat on screen ended (not a switch to another chat): "Read replies aloud" reads its reply.</summary>
    private void NoticeTurnEnd()
    {
        var running = _session?.Running == true;
        if (_wasRunning && !running && _session is { } session) SpeechReader.Shared.TurnEnded(session, _model.Config.ReadRepliesAloud);
        _wasRunning = running;
    }

    /// <summary>One dictated edit, into the prompt (one undo step each, as typing is).</summary>
    private void ApplyDictation(DictationEdit edit)
    {
        var text = Composer.Text;
        if (edit.Start + edit.Length > text.Length) return;
        Composer.Select(edit.Start, edit.Length);
        Composer.SelectedText = edit.Replacement;
        Composer.Select(Math.Min(edit.Caret, Composer.Text.Length), 0);
    }

    /// <summary>The prompt of one chat as a place for dictated words. When another chat comes on screen (the view is
    /// shared), the words stop going in and nothing is sent.</summary>
    private sealed class ComposerDictation : IDictationSink
    {
        private readonly ChatView _view;
        private readonly string _sessionId;
        private readonly DictationTyping _typing;

        public ComposerDictation(ChatView view, string sessionId)
        {
            _view = view;
            _sessionId = sessionId;
            _typing = new DictationTyping(view.Composer.Text, view.Composer.SelectionStart, view.Composer.SelectionLength);
        }

        private bool OnScreen => _view._session?.Id == _sessionId;

        public void Show(string transcript)
        {
            if (!OnScreen) return;
            if (_typing.Show(_view.Composer.Text, _view.Composer.CaretIndex, transcript) is { } edit) _view.ApplyDictation(edit);
        }

        public void Finish(string transcript)
        {
            if (transcript.Length > 0) Show(transcript);
        }

        public bool CanSubmit => OnScreen;

        /// <summary>As Enter does, once the box has the final words: attachments and linked files go too.</summary>
        public void Submit()
        {
            if (OnScreen) _view.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (OnScreen) _view.Send();
            });
        }
    }
}
