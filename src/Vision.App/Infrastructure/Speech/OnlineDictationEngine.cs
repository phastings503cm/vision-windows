using System.Globalization;
using System.Runtime.InteropServices;
using Windows.Media.SpeechRecognition;
using WinLanguage = Windows.Globalization.Language;

namespace Vision.App.Infrastructure.Speech;

// MARK: - Microsoft's online dictation
//
// Windows.Media.SpeechRecognition's dictation topic, in a continuous session: HypothesisGenerated gives the phrase so far,
// ResultGenerated its final result, and the next phrase starts afresh, so each phrase is one number in the transcript (Apple
// instead reports the whole utterance so far; DictationTranscript's merge rules hold either way). It needs Online speech
// recognition on (Settings › Privacy & security › Speech) and the microphone for desktop apps; when Windows refuses, the
// error says which. A session has no one-minute cap as Apple's servers do: when it ends by itself (a long silence, a network
// hiccup) the controller starts a new engine, numbering on from the last phrase. Everything here runs off the UI thread.

public sealed class OnlineDictationEngine(string? languageTag, int firstPhrase) : IDictationEngine
{
    private readonly Lock _lock = new();
    private SpeechRecognizer? _recognizer;
    private int _phrase = Math.Max(1, firstPhrase);
    private bool _started;
    private string _language = languageTag ?? "";

    public bool IsOnDevice => false;
    public string LanguageTag => _language;
    public event Action<DictationEvent>? Event;

    /// <summary>The language a tag names, or Windows' speech language for "": null when Windows has none.</summary>
    internal static WinLanguage? Language(string? tag)
    {
        if (!string.IsNullOrWhiteSpace(tag)) return new WinLanguage(tag.Trim());
        return SpeechRecognizer.SystemSpeechLanguage;
    }

    /// <summary>"English (United Kingdom)" for a tag, in this PC's language.</summary>
    internal static string LanguageName(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return CultureInfo.CurrentUICulture.DisplayName;
        try
        {
            return CultureInfo.GetCultureInfo(tag).DisplayName;
        }
        catch (CultureNotFoundException)
        {
            return tag;
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        // Never two sessions on one recognizer.
        if (_recognizer is not null) await CancelAsync().ConfigureAwait(false);
        await Task.Run(async () =>
        {
            WinLanguage? language;
            try
            {
                language = Language(_language);
            }
            catch (ArgumentException)
            {
                language = null;
            }
            if (language is null)
                throw new DictationFailure($"Voice input doesn't support {LanguageName(_language)}. Pick another language in Settings › General › Voice.");
            _language = language.LanguageTag;
            SpeechRecognizer recognizer;
            try
            {
                recognizer = new SpeechRecognizer(language);
            }
            catch (Exception error) when (error.HResult != SpeechPrivacy.OnlineSpeechOff && error is ArgumentException or COMException)
            {
                throw new DictationFailure(
                    $"Voice input doesn't support {LanguageName(_language)}. Pick another language in Settings › General › Voice.", inner: error);
            }
            try
            {
                recognizer.Constraints.Add(new SpeechRecognitionTopicConstraint(SpeechRecognitionScenario.Dictation, "dictation"));
                var compiled = await recognizer.CompileConstraintsAsync();
                cancellationToken.ThrowIfCancellationRequested();
                if (compiled.Status == SpeechRecognitionResultStatus.TopicLanguageNotSupported)
                    throw new DictationFailure($"Voice input doesn't support {LanguageName(_language)}. Pick another language in Settings › General › Voice.");
                if (compiled.Status != SpeechRecognitionResultStatus.Success)
                    throw new DictationFailure($"Speech recognition isn't available right now — it may need a network connection for {LanguageName(_language)}.");
                var session = recognizer.ContinuousRecognitionSession;
                // The controller stops after two quiet minutes; Windows mustn't give up sooner on its own.
                session.AutoStopSilenceTimeout = TimeSpan.FromSeconds(150);
                recognizer.HypothesisGenerated += OnHypothesis;
                session.ResultGenerated += OnResult;
                session.Completed += OnCompleted;
                lock (_lock) _recognizer = recognizer;
                await session.StartAsync(SpeechContinuousRecognitionMode.Default);
                lock (_lock) _started = true;
            }
            catch (Exception error)
            {
                Release(recognizer);
                if (error is OperationCanceledException) throw;
                throw SpeechPrivacy.FromException(error);
            }
        }, CancellationToken.None).ConfigureAwait(false);
    }

    // Stopping, cancelling and letting go run off the UI thread too, as the recognizer was made there.

    public Task StopAsync() => Task.Run(async () =>
    {
        var (recognizer, started) = Current();
        if (recognizer is null || !started) return;
        try
        {
            // Delivers the phrase still being recognized before it completes.
            await recognizer.ContinuousRecognitionSession.StopAsync();
        }
        catch (Exception error) when (error is InvalidOperationException or COMException or ObjectDisposedException)
        {
            // Already over (it ended by itself): nothing more to hear.
        }
    });

    public Task CancelAsync() => Task.Run(async () =>
    {
        var (recognizer, started) = Current();
        if (recognizer is null) return;
        lock (_lock) _started = false;
        if (!started) return;
        try
        {
            await recognizer.ContinuousRecognitionSession.CancelAsync();
        }
        catch (Exception error) when (error is InvalidOperationException or COMException or ObjectDisposedException)
        {
            // Already over.
        }
    });

    public async ValueTask DisposeAsync()
    {
        await CancelAsync().ConfigureAwait(false);
        SpeechRecognizer? recognizer;
        lock (_lock)
        {
            recognizer = _recognizer;
            _recognizer = null;
        }
        if (recognizer is not null) Release(recognizer);
    }

    private (SpeechRecognizer? Recognizer, bool Started) Current()
    {
        lock (_lock) return (_recognizer, _started);
    }

    private void Release(SpeechRecognizer recognizer)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_recognizer, recognizer)) _recognizer = null;
            _started = false;
        }
        try
        {
            recognizer.HypothesisGenerated -= OnHypothesis;
            recognizer.ContinuousRecognitionSession.ResultGenerated -= OnResult;
            recognizer.ContinuousRecognitionSession.Completed -= OnCompleted;
            recognizer.Dispose();
        }
        catch (Exception error) when (error is InvalidOperationException or COMException or ObjectDisposedException)
        {
            // Going anyway.
        }
    }

    // MARK: The recognizer's events, on its own threads

    private void OnHypothesis(SpeechRecognizer sender, SpeechRecognitionHypothesisGeneratedEventArgs args)
    {
        int phrase;
        lock (_lock) phrase = _phrase;
        Event?.Invoke(DictationEvent.Guess(phrase, args.Hypothesis?.Text ?? ""));
    }

    private void OnResult(SpeechContinuousRecognitionSession sender, SpeechContinuousRecognitionResultGeneratedEventArgs args)
    {
        int phrase;
        lock (_lock) phrase = _phrase++;
        var result = args.Result;
        // A phrase rejected as noise takes its guess away (an empty final result) rather than leaving it in the prompt.
        var heard = result is { Status: SpeechRecognitionResultStatus.Success } && result.Confidence != SpeechRecognitionConfidence.Rejected
            ? result.Text ?? ""
            : "";
        Event?.Invoke(DictationEvent.Final(phrase, heard));
    }

    private void OnCompleted(SpeechContinuousRecognitionSession sender, SpeechContinuousRecognitionCompletedEventArgs args)
    {
        int phrase;
        lock (_lock)
        {
            phrase = _phrase;
            _started = false;
        }
        var status = args.Status;
        var harmless = status is SpeechRecognitionResultStatus.Success or SpeechRecognitionResultStatus.UserCanceled
            or SpeechRecognitionResultStatus.TimeoutExceeded or SpeechRecognitionResultStatus.PauseLimitExceeded;
        Event?.Invoke(DictationEvent.End(phrase, status.ToString(), harmless));
    }
}
