namespace Vision.App.Infrastructure.Speech;

// MARK: - A speech recognizer, as voice input sees it
//
// Two engines turn the microphone into words: Microsoft's online dictation (Windows.Media.SpeechRecognition) and, when
// "Recognize speech on this PC when possible" is on and Windows has a recognizer for the language, the desktop recognizer
// on this PC (System.Speech). Each reports phrases: guesses while a phrase is spoken, then its final result, numbered so
// the controller's transcript keeps each phrase in its place (DictationTranscript's "generation"). Events come on the
// engine's own threads and carry only plain values; the controller hands them to the UI thread.

/// <summary>Something an engine heard or went through. <see cref="Phrase"/> numbers the phrase a text belongs to (numbering
/// carries on across engines in one dictation); <see cref="Ended"/> says the recognition session ended by itself, with the
/// reason in <see cref="Failure"/> and whether that's only "nothing was said" or a stop (<see cref="Harmless"/>).</summary>
public sealed record DictationEvent(int Phrase, string? Text, bool IsFinal, bool Ended = false, string? Failure = null, bool Harmless = true)
{
    public static DictationEvent Guess(int phrase, string text) => new(phrase, text, false);
    public static DictationEvent Final(int phrase, string text) => new(phrase, text, true);
    public static DictationEvent End(int phrase, string? failure, bool harmless) => new(phrase, null, false, true, failure, harmless);
}

/// <summary>Why voice input couldn't start or carry on, said for the person — with the Windows Settings page that fixes it,
/// when there is one (the bar's "Open Windows Settings").</summary>
public sealed class DictationFailure(string message, string? settingsUri = null, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>An ms-settings: page, or null.</summary>
    public string? SettingsUri { get; } = settingsUri;
}

/// <summary>A speech recognizer listening to the default microphone.</summary>
public interface IDictationEngine : IAsyncDisposable
{
    /// <summary>Whether the words are recognized on this PC (otherwise by Microsoft's online service).</summary>
    bool IsOnDevice { get; }

    /// <summary>The language it listens for (BCP-47).</summary>
    string LanguageTag { get; }

    /// <summary>What it heard; raised on any thread.</summary>
    event Action<DictationEvent>? Event;

    /// <summary>Start listening. Throws <see cref="DictationFailure"/> when it can't, saying why.</summary>
    Task StartAsync(CancellationToken cancellationToken = default);

    /// <summary>Stop listening and let the words still being recognized arrive.</summary>
    Task StopAsync();

    /// <summary>Stop at once, dropping anything not yet recognized.</summary>
    Task CancelAsync();
}

/// <summary>The microphone itself: whether there is one, its level for the meter, and word when the default one changes (a
/// headset plugged in or taken away).</summary>
public interface IDictationAudio
{
    /// <summary>Whether Windows has a default recording device. May block briefly: call off the UI thread.</summary>
    bool HasMicrophone();

    /// <summary>Report the microphone's level (0–1, already on the meter's scale) about fifteen times a second until
    /// <see cref="StopMeter"/>; raised on any thread. Starting again replaces the running meter.</summary>
    void StartMeter(Action<double> onLevel);

    void StopMeter();

    /// <summary>The default recording device changed; raised on any thread while someone listens.</summary>
    event Action? DefaultMicrophoneChanged;
}
