namespace Vision.Core;

// MARK: - One dictation, from the first word to the send
//
// The app's voice input owns the microphone and the recognizer (Windows.Media.SpeechRecognition); everything it decides
// about the words is here, driven by plain calls so it can be tested without either: a guess or a final result for the
// phrase being spoken, a tick four times a second (is it time to send?), and the finish. The caller hands each event over
// on its UI thread.

/// <summary>Where dictated words land: the prompt, in the app.</summary>
public interface IDictationSink
{
    /// <summary>Everything heard so far.</summary>
    void Show(string transcript);

    /// <summary>Listening stopped; <paramref name="transcript"/> is final.</summary>
    void Finish(string transcript);

    /// <summary>Whether the words can be sent from here (the prompt can; it can't once its chat is no longer on screen).</summary>
    bool CanSubmit { get; }

    /// <summary>Send, as Enter does: whatever the prompt holds goes, attachments included; nothing happens when it's empty.</summary>
    void Submit();
}

/// <summary>Settings › General › Voice, for one dictation.</summary>
public sealed record DictationOptions
{
    /// <summary>"Send when I stop talking": a pause stops listening and sends the prompt.</summary>
    public bool SendOnSilence { get; init; }

    /// <summary>How long a pause that is.</summary>
    public TimeSpan Silence { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Saying "send it" at the end sends the prompt, without the words.</summary>
    public bool VoiceSend { get; init; }

    /// <summary>Nothing heard for this long: stop, so the microphone doesn't stay open by accident.</summary>
    public TimeSpan GiveUpAfter { get; init; } = TimeSpan.FromMinutes(2);
}

/// <summary>What a tick decided.</summary>
public enum DictationStep
{
    Continue,
    /// <summary>Stop listening and send the prompt.</summary>
    Send,
    /// <summary>Stop listening; send nothing.</summary>
    Stop,
}

/// <summary>One dictation: merges the recognizer's phrases, types them into the sink, and decides when to send.</summary>
public sealed class DictationSession
{
    /// <summary>"Send it", then this much quiet, sends (so "send it to Sam" still has a moment to go on).</summary>
    public static readonly TimeSpan SendItPause = TimeSpan.FromSeconds(0.9);

    private readonly IDictationSink _sink;
    private readonly DictationOptions _options;
    private readonly DictationTranscript _transcript = new() { DetectsRestarts = false };
    private int _phrase = 1;
    private DateTimeOffset _lastHeard;

    public DictationSession(IDictationSink sink, DictationOptions options, DateTimeOffset now)
    {
        _sink = sink;
        _options = options;
        _lastHeard = now;
    }

    /// <summary>What has been heard so far.</summary>
    public string Heard => _transcript.Text;

    public bool IsFinished { get; private set; }

    /// <summary>Whether this dictation will send by itself (a pause or "send it").</summary>
    public bool SendsByItself => _sink.CanSubmit && (_options.SendOnSilence || _options.VoiceSend);

    /// <summary>The bar's note on how this dictation ends: what sends it, if anything, and how to stop.</summary>
    public string StopHint =>
        !_sink.CanSubmit ? "Esc or Ctrl+Shift+Space to stop"
        : _options.SendOnSilence ? "sends when you pause · Esc to stop"
        : _options.VoiceSend ? "say \u201Csend it\u201D to send · Esc to stop"
        : "Esc or Ctrl+Shift+Space to stop";

    /// <summary>Whether a phrase's final result (Windows' SpeechRecognitionResultStatus and SpeechRecognitionConfidence, by
    /// name) is words to keep. Noise half-heard as words — a cough, a voice across the room — comes back Low or Rejected;
    /// Microsoft's continuous-dictation sample drops those, and so does this (the phrase's guesses go with it).</summary>
    public static bool Keeps(string status, string confidence) => status == "Success" && confidence is ("High" or "Medium");

    /// <summary>A guess at the phrase being spoken; the next guess or its result replaces it.</summary>
    public void Hypothesis(string text, DateTimeOffset now) => Apply(text, isFinal: false, now);

    /// <summary>The phrase's final text; what is heard next is a new phrase.</summary>
    public void Result(string text, DateTimeOffset now)
    {
        Apply(text, isFinal: true, now);
        _phrase++;
    }

    private void Apply(string text, bool isFinal, DateTimeOffset now)
    {
        if (IsFinished) return;
        var before = Heard;
        _transcript.Apply(text, _phrase, isFinal);
        var after = Heard;
        if (after == before) return;
        _lastHeard = now;
        _sink.Show(after);
    }

    /// <summary>A quarter-second tick: whether a pause, a spoken "send it" or a long silence ends the dictation.</summary>
    public DictationStep Tick(DateTimeOffset now)
    {
        if (IsFinished) return DictationStep.Continue;
        var quiet = now - _lastHeard;
        var canSubmit = _sink.CanSubmit;
        // "Send it" at the end, followed by a short pause: stop and send.
        if (canSubmit && _options.VoiceSend && quiet > SendItPause && VoiceCommand.StrippingSend(Heard) is not null) return DictationStep.Send;
        // "Send when I stop talking".
        if (canSubmit && _options.SendOnSilence && !_transcript.IsEmpty && quiet > _options.Silence) return DictationStep.Send;
        if (quiet > _options.GiveUpAfter) return DictationStep.Stop;
        return DictationStep.Continue;
    }

    /// <summary>Listening stopped: the last words go in, and — when <paramref name="send"/> asks, or the words end with
    /// "send it" — the prompt goes. "Send it" always hands over to the prompt's own send, which decides whether there is
    /// anything to go (words typed before, pictures, files): a picture with no words still goes.</summary>
    public void Finish(bool send)
    {
        if (IsFinished) return;
        IsFinished = true;
        var text = Heard;
        if (_sink.CanSubmit && _options.VoiceSend && VoiceCommand.StrippingSend(text) is { } stripped)
        {
            _sink.Show(stripped);
            _sink.Finish(stripped);
            _sink.Submit();
            return;
        }
        _sink.Finish(text);
        if (send && _sink.CanSubmit && text.Length > 0) _sink.Submit();
    }

    /// <summary>How long it has listened: "1:05".</summary>
    public static string Elapsed(TimeSpan time)
    {
        var total = Math.Max(0, (int)time.TotalSeconds);
        return $"{total / 60}:{total % 60:00}";
    }
}

/// <summary>Why voice input (or reading aloud) couldn't work, in plain words, with the Windows Settings page that fixes it.</summary>
public sealed record VoiceProblem(string Message, string? SettingsUri = null);

/// <summary>The problems voice input meets on Windows, and what they're called in the recognizer's errors.</summary>
public static class VoiceProblems
{
    public const string MicrophoneSettings = "ms-settings:privacy-microphone";
    public const string SpeechPrivacySettings = "ms-settings:privacy-speech";
    public const string SpeechLanguageSettings = "ms-settings:speech";
    public const string SoundSettings = "ms-settings:sound";

    // The recognizer's HRESULTs (the same ones Microsoft's speech samples check).
    /// <summary>Online speech recognition is off (SPERR_SPEECH_PRIVACY_POLICY_NOT_ACCEPTED).</summary>
    public const int PrivacyDeclined = unchecked((int)0x80045509);
    /// <summary>No recognizer for the language (SPERR_NOT_FOUND).</summary>
    public const int RecognizerNotFound = unchecked((int)0x8004503A);
    /// <summary>No microphone to capture from (MF_E_NO_CAPTURE_DEVICES_AVAILABLE).</summary>
    public const int NoCaptureDevices = unchecked((int)0xC00DABE0);
    /// <summary>Access denied: the microphone is off for desktop apps (E_ACCESSDENIED).</summary>
    public const int AccessDenied = unchecked((int)0x80070005);

    public static VoiceProblem MicrophoneDenied { get; } = new(
        "Vision isn't allowed to use the microphone. Turn on Microphone access and “Let desktop apps access your microphone” " +
        "in Windows Settings › Privacy & security › Microphone.", MicrophoneSettings);

    public static VoiceProblem OnlineSpeechOff { get; } = new(
        "Voice input uses Windows' online speech recognition, which is off. Turn it on in Windows Settings › Privacy & security › Speech.",
        SpeechPrivacySettings);

    public static VoiceProblem NoSpeechLanguage { get; } = new(
        "Windows has no speech recognition for your language. Add a speech language in Windows Settings › Time & language › Speech.",
        SpeechLanguageSettings);

    public static VoiceProblem NoMicrophone { get; } = new(
        "No microphone found. Connect one, or pick an input in Windows Settings › System › Sound.", SoundSettings);

    public static VoiceProblem NoNetwork { get; } = new(
        "Speech recognition couldn't reach Microsoft's speech service. Check the network connection and try again.");

    /// <summary>Windows' dictation is recognized by Microsoft's speech service, which a Sensitive chat's words mustn't reach.</summary>
    public static VoiceProblem SensitiveChat { get; } = new(
        "Voice input is off in Sensitive chats: Windows' speech recognition sends what you say to Microsoft's speech service. " +
        "Type the prompt, or turn Sensitive off with /sensitive off.");

    public static VoiceProblem NoVoice { get; } = new(
        "Windows has no voice to read with. Add one in Windows Settings › Time & language › Speech.", SpeechLanguageSettings);

    /// <summary>A recognizer exception, by its HRESULT; anything unknown says what Windows said.</summary>
    public static VoiceProblem FromHResult(int hresult, string? detail) => hresult switch
    {
        PrivacyDeclined => OnlineSpeechOff,
        RecognizerNotFound => NoSpeechLanguage,
        NoCaptureDevices => NoMicrophone,
        AccessDenied => MicrophoneDenied,
        _ => new VoiceProblem("Voice input couldn't start: " + (string.IsNullOrWhiteSpace(detail) ? $"error 0x{hresult:X8}" : detail.Trim())),
    };

    /// <summary>A recognition status (Windows' SpeechRecognitionResultStatus, by name) that ended listening; null for the
    /// ones that are a normal end (success, a long silence, a cancel).</summary>
    public static VoiceProblem? FromStatus(string status) => status switch
    {
        "Success" or "TimeoutExceeded" or "UserCanceled" or "PauseLimitExceeded" => null,
        "TopicLanguageNotSupported" or "GrammarLanguageMismatch" => NoSpeechLanguage,
        "NetworkFailure" => NoNetwork,
        "MicrophoneUnavailable" => NoMicrophone,
        "AudioQualityFailure" => new VoiceProblem("The microphone's sound is too poor to recognize. Check the input in Windows Settings › System › Sound.", SoundSettings),
        _ => new VoiceProblem($"Speech recognition stopped ({status})."),
    };
}
