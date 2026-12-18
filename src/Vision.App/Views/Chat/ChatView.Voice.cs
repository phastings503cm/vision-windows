using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.App.Model.Voice;

namespace Vision.App.Views.Chat;

// MARK: - Voice in the chat
//
// The microphone beside the prompt's + (and Ctrl+Shift+Space, Session › Start Voice Input) types what you say into the prompt
// at the caret; the bar above the prompt shows that it is listening, for how long, and how to stop — or why it couldn't, with
// a button to the Windows Settings page that fixes it. The words belong to the chat they started in: when another chat comes
// on screen (the view is shared), the chat view leaves the screen, or the chat turns Sensitive while Microsoft's online
// service listens, listening stops. Auto-correct waits while the recognizer is still revising the words. "Read replies
// aloud" reads each reply in the chat on screen when its turn ends — a change from running to not in the same chat, not a
// switch from a busy chat to an idle one.

public partial class ChatView
{
    /// <summary>Whether the chat on screen was running when last looked at, so a turn's end is noticed.</summary>
    private bool _shownRunning;
    private SessionVM? _voiceSession;

    private void InitVoice()
    {
        var dictation = DictationController.Shared;
        PropertyChangedEventManager.AddHandler(dictation, OnDictationChanged, nameof(DictationController.Phase));
        SpeechReader.Shared.SensitiveOnScreen = () => _session?.Sensitive == true;
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible || !DictationController.Shared.IsDictatingInto(Composer)) return;
            // Off screen: stop, sending nothing. Switching between Chat and Code mode takes this view out and puts it straight
            // back, so look again once that has settled.
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (!IsVisible && DictationController.Shared.IsDictatingInto(Composer)) DictationController.Shared.Stop();
            });
        };
        UpdateMicButton();
    }

    /// <summary>The chat on screen changes (called first thing as the view lets one chat go and takes another).</summary>
    private void SwitchVoice(SessionVM? next)
    {
        if (_voiceSession is { } old) old.PropertyChanged -= OnVoiceSessionChanged;
        // Words heard for the chat that was on screen don't go into the next one.
        if (!ReferenceEquals(_voiceSession, next) && DictationController.Shared.IsDictatingInto(Composer)) DictationController.Shared.Stop();
        _voiceSession = next;
        _shownRunning = next?.Running == true;
        if (next is not null) next.PropertyChanged += OnVoiceSessionChanged;
    }

    private void OnVoiceSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not SessionVM session || !ReferenceEquals(session, _voiceSession)) return;
        switch (e.PropertyName)
        {
            case nameof(SessionVM.Running):
                // A turn in the chat on screen ended: "Read replies aloud" reads its reply.
                if (_shownRunning && !session.Running && IsVisible) SpeechReader.Shared.TurnEnded(session);
                _shownRunning = session.Running;
                break;
            case nameof(SessionVM.Sensitive):
                // Microsoft's online dictation mustn't hear a Sensitive chat.
                if (session.Sensitive && DictationController.Shared is { IsOnDevice: false } dictation && dictation.IsDictatingInto(Composer)) dictation.Stop();
                break;
        }
    }

    /// <summary>The prompt as a place for dictated words (the microphone, or Ctrl+Shift+Space with nothing else focused): focused,
    /// its caret and selection where they were. Null with no chat on screen.</summary>
    internal IDictationSink? DictationSink()
    {
        if (_session is not { } session) return null;
        // A correction waiting to run would rewrite the box under the first words.
        _autoCorrectTimer?.Stop();
        Composer.Focus();
        return new ComposerSink(this, session);
    }

    /// <summary>For the self-test: what the listening bar says.</summary>
    internal string SelfTestDictationBar => Dictation.Visibility == Visibility.Visible ? Dictation.SelfTestText : "";

    /// <summary>Whether <paramref name="element"/> is this chat's prompt.</summary>
    internal bool IsComposer(object? element) => ReferenceEquals(element, Composer);

    /// <summary>Send what the prompt holds, as Enter does (voice input's "send it" and "Send when I stop talking").</summary>
    internal void SendFromVoice() => Send();

    /// <summary>Whether voice input is typing into this prompt right now (auto-correct waits).</summary>
    private bool DictatingHere => DictationController.Shared.IsDictatingInto(Composer);

    private void Mic_Click(object sender, RoutedEventArgs e) => DictationController.Shared.TogglePrompt();

    /// <summary>Quiet a reply being read: sending a prompt, or Stop (<paramref name="hushing"/>: the chat whose cut-short reply
    /// isn't read when its turn ends).</summary>
    private static void StopReading(string? hushing = null) => SpeechReader.Shared.Stop(hushing);

    private void OnDictationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(UpdateMicButton);
            return;
        }
        UpdateMicButton();
    }

    private void UpdateMicButton()
    {
        var active = DictationController.Shared.IsActive;
        MicButton.Content = Infrastructure.Icons.Microphone;
        MicButton.SetResourceReference(ForegroundProperty, active ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush");
        MicButton.ToolTip = active ? "Stop listening (Ctrl+Shift+Space)" : "Voice input: type by talking (Ctrl+Shift+Space)";
        AutomationProperties.SetName(MicButton, active ? "Stop voice input" : "Start voice input");
    }

    /// <summary>One chat's prompt as a place for dictated words. It can send; it stops taking words when another chat comes on
    /// screen (the view is shared) or the view leaves the screen.</summary>
    private sealed class ComposerSink(ChatView view, SessionVM session) : TextBoxSink(view.Composer)
    {
        private bool OnScreen => ReferenceEquals(view._session, session);

        protected override bool Accepts => OnScreen;

        public override bool CanSubmit => OnScreen;

        public override bool IsSensitive => session.Sensitive;

        /// <summary>As Enter does, on the next pass of the UI thread, once the box has the final words: it steers into a
        /// running turn, and pictures and linked files go too; with nothing to send it does nothing.</summary>
        public override void Submit()
        {
            if (!OnScreen) return;
            view.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (OnScreen) view.SendFromVoice();
            });
        }
    }
}
