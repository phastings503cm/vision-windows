using Vision.Core;

namespace Vision.Core.Tests.Text;

/// <summary>One dictation end to end, with a pretend prompt: the recognizer's guesses typed in place, "send when I stop
/// talking", a spoken "send it", and the plain messages for what Windows refuses.</summary>
public sealed class DictationSessionTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);

    /// <summary>A prompt box: what Show and Finish put in it (typed through DictationTyping, as the app does) and whether
    /// it was sent.</summary>
    private sealed class Prompt(string text = "", bool canSubmit = true) : IDictationSink
    {
        private DictationTyping? _typing;
        public string Text { get; private set; } = text;
        public int Shows { get; private set; }
        public int Submits { get; private set; }
        public string? Finished { get; private set; }

        public void Show(string transcript)
        {
            Shows++;
            _typing ??= new DictationTyping(Text, Text.Length);
            if (_typing.Show(Text, Text.Length, transcript) is { } e) Text = Text.Remove(e.Start, e.Length).Insert(e.Start, e.Replacement);
        }

        public void Finish(string transcript)
        {
            if (transcript.Length > 0) Show(transcript);
            Finished = transcript;
        }

        public bool CanSubmit { get; set; } = canSubmit;
        public void Submit() => Submits++;
    }

    [Fact]
    public void GuessesAreTypedInPlaceAndPhrasesFollowEachOther()
    {
        var prompt = new Prompt();
        var session = new DictationSession(prompt, new DictationOptions(), T0);
        session.Hypothesis("open the", T0);
        session.Hypothesis("open the settings", T0);
        session.Result("Open the settings file.", T0);
        session.Hypothesis("then", T0);
        session.Result("Then raise the timeout.", T0);
        Assert.Equal("Open the settings file. Then raise the timeout.", prompt.Text);
        session.Finish(send: false);
        Assert.Equal("Open the settings file. Then raise the timeout.", prompt.Finished);
        Assert.Equal(0, prompt.Submits);
    }

    [Fact]
    public void TheSameWordsAgainDontRetype()
    {
        var prompt = new Prompt();
        var session = new DictationSession(prompt, new DictationOptions(), T0);
        session.Hypothesis("hello", T0);
        session.Hypothesis("hello", T0);
        Assert.Equal(1, prompt.Shows);
    }

    [Fact]
    public void ARejectedPhraseDropsItsGuess()
    {
        var prompt = new Prompt();
        var session = new DictationSession(prompt, new DictationOptions(), T0);
        session.Result("Keep this.", T0);
        session.Hypothesis("uh", T0);
        session.Result("", T0);
        Assert.Equal("Keep this.", prompt.Text);
    }

    [Fact]
    public void SendWhenIStopTalkingSendsAfterThePause()
    {
        var prompt = new Prompt();
        var session = new DictationSession(prompt, new DictationOptions { SendOnSilence = true }, T0);
        // Nothing said yet: a long quiet doesn't send an empty prompt.
        Assert.Equal(DictationStep.Continue, session.Tick(T0.AddSeconds(5)));
        session.Result("Run the tests.", T0.AddSeconds(6));
        Assert.Equal(DictationStep.Continue, session.Tick(T0.AddSeconds(7)));
        Assert.Equal(DictationStep.Send, session.Tick(T0.AddSeconds(8.5)));
        session.Finish(send: true);
        Assert.Equal(1, prompt.Submits);
    }

    [Fact]
    public void WithoutTheOptionsAPauseOnlyStopsAfterTwoMinutes()
    {
        var session = new DictationSession(new Prompt(), new DictationOptions(), T0);
        session.Result("Run the tests.", T0);
        Assert.Equal(DictationStep.Continue, session.Tick(T0.AddSeconds(30)));
        Assert.Equal(DictationStep.Stop, session.Tick(T0.AddMinutes(2.1)));
    }

    [Fact]
    public void SayingSendItStripsTheWordsAndSends()
    {
        var prompt = new Prompt();
        var session = new DictationSession(prompt, new DictationOptions { VoiceSend = true }, T0);
        session.Result("Fix the parser.", T0);
        session.Result("Send it.", T0.AddSeconds(1));
        Assert.Equal("Fix the parser. Send it.", prompt.Text);
        // A moment's quiet after "send it", in case the sentence goes on ("send it to Sam").
        Assert.Equal(DictationStep.Continue, session.Tick(T0.AddSeconds(1.5)));
        Assert.Equal(DictationStep.Send, session.Tick(T0.AddSeconds(2)));
        session.Finish(send: true);
        Assert.Equal("Fix the parser.", prompt.Text);
        Assert.Equal(1, prompt.Submits);
    }

    [Fact]
    public void SendItWithNoWordsStillHandsOverToThePromptsSend()
    {
        // A picture attached and "send it": the prompt's own send decides there is something to go.
        var prompt = new Prompt();
        var session = new DictationSession(prompt, new DictationOptions { VoiceSend = true }, T0);
        session.Result("Send it.", T0);
        session.Finish(send: false);
        Assert.Equal("", prompt.Text);
        Assert.Equal(1, prompt.Submits);
    }

    [Fact]
    public void SendItIsLeftAloneWhenTheOptionIsOff()
    {
        var prompt = new Prompt();
        var session = new DictationSession(prompt, new DictationOptions(), T0);
        session.Result("Fix it and send it.", T0);
        Assert.Equal(DictationStep.Continue, session.Tick(T0.AddSeconds(3)));
        session.Finish(send: false);
        Assert.Equal("Fix it and send it.", prompt.Text);
        Assert.Equal(0, prompt.Submits);
    }

    [Fact]
    public void APromptThatCantSendNeverSends()
    {
        var prompt = new Prompt(canSubmit: false);
        var session = new DictationSession(prompt, new DictationOptions { VoiceSend = true, SendOnSilence = true }, T0);
        Assert.False(session.SendsByItself);
        session.Result("Send it.", T0);
        Assert.Equal(DictationStep.Continue, session.Tick(T0.AddSeconds(5)));
        session.Finish(send: true);
        Assert.Equal(0, prompt.Submits);
    }

    [Fact]
    public void TheBarSaysWhatSendsTheDictation()
    {
        string Hint(DictationOptions options, bool canSubmit = true) => new DictationSession(new Prompt(canSubmit: canSubmit), options, T0).StopHint;
        Assert.Equal("Esc or Ctrl+Shift+Space to stop", Hint(new DictationOptions()));
        Assert.Equal("sends when you pause · Esc to stop", Hint(new DictationOptions { SendOnSilence = true }));
        Assert.Equal("sends when you pause · Esc to stop", Hint(new DictationOptions { SendOnSilence = true, VoiceSend = true }));
        // Only "send it": a pause sends nothing, so the bar doesn't say it does.
        Assert.Equal("say \u201Csend it\u201D to send · Esc to stop", Hint(new DictationOptions { VoiceSend = true }));
        Assert.Equal("Esc or Ctrl+Shift+Space to stop", Hint(new DictationOptions { SendOnSilence = true }, canSubmit: false));
    }

    [Fact]
    public void NoiseHeardAsAWordIsDropped()
    {
        Assert.True(DictationSession.Keeps("Success", "High"));
        Assert.True(DictationSession.Keeps("Success", "Medium"));
        Assert.False(DictationSession.Keeps("Success", "Low"));
        Assert.False(DictationSession.Keeps("Success", "Rejected"));
        Assert.False(DictationSession.Keeps("AudioQualityFailure", "High"));

        // A cough guessed as "the" and then dropped: the prompt is empty again, and a pause sends nothing.
        var prompt = new Prompt();
        var session = new DictationSession(prompt, new DictationOptions { SendOnSilence = true }, T0);
        session.Hypothesis("the", T0);
        Assert.Equal("the", prompt.Text);
        session.Result(DictationSession.Keeps("Success", "Rejected") ? "the" : "", T0.AddSeconds(1));
        Assert.Equal("", prompt.Text);
        Assert.Equal(DictationStep.Continue, session.Tick(T0.AddSeconds(10)));
    }

    [Fact]
    public void NothingLandsAfterTheFinish()
    {
        var prompt = new Prompt();
        var session = new DictationSession(prompt, new DictationOptions(), T0);
        session.Result("Done.", T0);
        session.Finish(send: false);
        session.Result("late words", T0);
        Assert.Equal("Done.", prompt.Text);
        Assert.Equal(DictationStep.Continue, session.Tick(T0.AddHours(1)));
    }

    [Fact]
    public void TheListeningClockReadsMinutesAndSeconds()
    {
        Assert.Equal("0:00", DictationSession.Elapsed(TimeSpan.Zero));
        Assert.Equal("1:05", DictationSession.Elapsed(TimeSpan.FromSeconds(65.4)));
        Assert.Equal("0:00", DictationSession.Elapsed(TimeSpan.FromSeconds(-3)));
    }

    [Fact]
    public void WindowsRefusalsPointToTheSettingThatFixesThem()
    {
        Assert.Equal(VoiceProblems.MicrophoneSettings, VoiceProblems.FromHResult(VoiceProblems.AccessDenied, "Access is denied.").SettingsUri);
        Assert.Equal(VoiceProblems.SpeechPrivacySettings, VoiceProblems.FromHResult(VoiceProblems.PrivacyDeclined, null).SettingsUri);
        Assert.Equal(VoiceProblems.SpeechLanguageSettings, VoiceProblems.FromHResult(VoiceProblems.RecognizerNotFound, null).SettingsUri);
        Assert.Equal(VoiceProblems.SoundSettings, VoiceProblems.FromHResult(VoiceProblems.NoCaptureDevices, null).SettingsUri);
        Assert.Contains("Privacy & security › Microphone", VoiceProblems.MicrophoneDenied.Message);
        Assert.Contains("Privacy & security › Speech", VoiceProblems.OnlineSpeechOff.Message);
        Assert.Contains("Microsoft's speech service", VoiceProblems.SensitiveChat.Message);
        Assert.Null(VoiceProblems.SensitiveChat.SettingsUri);
        var other = VoiceProblems.FromHResult(unchecked((int)0x80004005), null);
        Assert.Equal("Voice input couldn't start: error 0x80004005", other.Message);
        Assert.Null(other.SettingsUri);
    }

    [Fact]
    public void ANormalEndIsNoProblem()
    {
        Assert.Null(VoiceProblems.FromStatus("Success"));
        Assert.Null(VoiceProblems.FromStatus("TimeoutExceeded"));
        Assert.Null(VoiceProblems.FromStatus("UserCanceled"));
        Assert.Same(VoiceProblems.NoNetwork, VoiceProblems.FromStatus("NetworkFailure"));
        Assert.Same(VoiceProblems.NoSpeechLanguage, VoiceProblems.FromStatus("TopicLanguageNotSupported"));
        Assert.Same(VoiceProblems.NoMicrophone, VoiceProblems.FromStatus("MicrophoneUnavailable"));
    }
}
