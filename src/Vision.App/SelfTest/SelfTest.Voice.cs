using Vision.App.Infrastructure.Speech;
using Vision.App.Model;
using Vision.App.Model.Voice;
using Vision.App.Views;

namespace Vision.App;

// MARK: - Voice input: the microphone this PC has, and dictation into the prompt with a scripted recognizer

public sealed partial class SelfTest
{
    /// <summary>
    /// Notes whether this PC has a microphone (and one level reading from it), then drives voice input into a chat's prompt with
    /// a scripted recognizer — a CI machine has no microphone, and nothing should be sent to Microsoft — so the listening bar,
    /// the words typed at the caret and revised in place, and the bar's error with its way into Windows Settings are what the
    /// app really does. (Nothing is sent: the demo's model server isn't there.) Each check reads back what the view shows; a
    /// failure is reported under "chat-voice-input".
    /// </summary>
    private async Task CaptureVoice(MainWindow window, AppModel model)
    {
        var dictation = DictationController.Shared;
        try
        {
            var microphone = WindowsMicrophone.Shared;
            var present = await Task.Run(microphone.HasMicrophone);
            double? level = null;
            if (present)
            {
                microphone.StartMeter(value => level = value);
                await Settle(400);
                microphone.StopMeter();
            }
            Note($"voice: {(present ? "a microphone" : "no microphone")} on this PC{(level is { } heard ? $", level {heard:0.00}" : "")}");

            var chat = model.NewChat();
            chat.Title = "Voice input";
            model.Mode = WorkspaceMode.Chat;
            model.Select(chat.Id);
            await Settle();
            var view = window.SelfTestChatView;
            view.SelfTestComposer.Text = "Then";
            view.SelfTestComposer.CaretIndex = 4;

            var engine = new ScriptedDictationEngine();
            dictation.UseEngines((_, phrase) => engine.Begin(phrase), new ScriptedMicrophone());
            dictation.TogglePrompt();
            await Settle(800);
            if (dictation.Phase != DictationPhase.Listening)
                throw new InvalidOperationException($"voice input didn't start: {dictation.ErrorMessage ?? dictation.Phase.ToString()}");

            engine.Say("fix the", final: false);
            engine.Say("fix the parser", final: false);
            dictation.Meter(0.7);
            await Settle(400);
            if (view.SelfTestComposer.Text != "Then fix the parser")
                throw new InvalidOperationException($"the prompt holds \"{view.SelfTestComposer.Text}\"");
            Note($"voice bar: {view.SelfTestDictationBar}");
            Capture(window, "chat-voice-input");

            // The phrase's final result replaces its guesses in place; stopping keeps the words and is one Ctrl+Z.
            engine.Say("Fix the parser.", final: true);
            await Settle(300);
            dictation.Stop();
            await Settle(1500);
            if (dictation.IsActive) throw new InvalidOperationException("voice input didn't stop");
            if (view.SelfTestComposer.Text != "Then Fix the parser.")
                throw new InvalidOperationException($"after stopping the prompt holds \"{view.SelfTestComposer.Text}\"");
            view.SelfTestComposer.Undo();
            Note($"voice: stopped with \"Then Fix the parser.\"; one Ctrl+Z leaves \"{view.SelfTestComposer.Text}\"");
            view.SelfTestComposer.Clear();

            // Why it couldn't start, with the way into Windows Settings.
            engine.FailWith = SpeechPrivacy.FromException(new System.Runtime.InteropServices.COMException("", SpeechPrivacy.OnlineSpeechOff));
            dictation.TogglePrompt();
            await Settle(800);
            if (dictation.ErrorSettingsUri != SpeechPrivacy.SpeechSettings)
                throw new InvalidOperationException($"the error says \"{dictation.ErrorMessage}\" ({dictation.ErrorSettingsUri ?? "no settings page"})");
            Capture(window, "chat-voice-error");
            dictation.Dismiss();
        }
        catch (Exception error)
        {
            Fail("chat-voice-input", error);
        }
        finally
        {
            if (dictation.IsActive) dictation.Shutdown();
            dictation.UseEngines(null);
        }
    }

    /// <summary>A recognizer that hears what the self-test says, on the UI thread.</summary>
    private sealed class ScriptedDictationEngine : IDictationEngine
    {
        private int _phrase = 1;
        public Exception? FailWith { get; set; }
        public bool IsOnDevice => true;
        public string LanguageTag => "en-US";
        public event Action<DictationEvent>? Event;

        public ScriptedDictationEngine Begin(int firstPhrase)
        {
            _phrase = firstPhrase;
            return this;
        }

        public void Say(string text, bool final)
        {
            Event?.Invoke(final ? DictationEvent.Final(_phrase, text) : DictationEvent.Guess(_phrase, text));
            if (final) _phrase++;
        }

        public Task StartAsync(CancellationToken cancellationToken = default) => FailWith is { } failure ? Task.FromException(failure) : Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public Task CancelAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => default;
    }

    /// <summary>A microphone that is always there and always quiet.</summary>
    private sealed class ScriptedMicrophone : IDictationAudio
    {
        public bool HasMicrophone() => true;
        public void StartMeter(Action<double> onLevel) { }
        public void StopMeter() { }
        public event Action? DefaultMicrophoneChanged { add { } remove { } }
    }
}
