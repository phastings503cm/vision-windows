using System.Globalization;
using System.Speech.Recognition;

namespace Vision.App.Infrastructure.Speech;

// MARK: - Dictation on this PC
//
// "Recognize speech on this PC when possible" (Settings › General › Voice): the desktop speech recognizer (SAPI, the one
// Windows Speech Recognition uses) with its dictation grammar, so what is said doesn't leave the PC. Windows ships it for a
// handful of languages (English, French, German, Spanish, Japanese, Chinese); for any other the online engine listens. It
// is made and driven on a thread-pool thread, so its events come on its own threads and not through the UI's.

public sealed class LocalDictationEngine(CultureInfo culture, int firstPhrase) : IDictationEngine
{
    private readonly Lock _lock = new();
    private SpeechRecognitionEngine? _engine;
    private TaskCompletionSource? _completed;
    private int _phrase = Math.Max(1, firstPhrase);
    private bool _running;

    public bool IsOnDevice => true;
    public string LanguageTag => culture.Name;
    public event Action<DictationEvent>? Event;

    /// <summary>The installed desktop recognizer's language for <paramref name="tag"/> ("" = <paramref name="fallbackTag"/>,
    /// Windows' speech language): the same language and region, else the same language. Null when there is none. Reads the
    /// registry: call off the UI thread.</summary>
    public static CultureInfo? Recognizer(string? tag, string? fallbackTag = null)
    {
        var wanted = string.IsNullOrWhiteSpace(tag) ? fallbackTag : tag;
        if (string.IsNullOrWhiteSpace(wanted)) wanted = CultureInfo.CurrentUICulture.Name;
        CultureInfo target;
        try
        {
            target = CultureInfo.GetCultureInfo(wanted.Trim());
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
        var installed = Installed();
        return installed.FirstOrDefault(c => string.Equals(c.Name, target.Name, StringComparison.OrdinalIgnoreCase))
               ?? installed.FirstOrDefault(c => string.Equals(c.TwoLetterISOLanguageName, target.TwoLetterISOLanguageName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The languages the desktop recognizer has on this PC (none when it isn't there at all).</summary>
    public static IReadOnlyList<CultureInfo> Installed()
    {
        try
        {
            return SpeechRecognitionEngine.InstalledRecognizers().Select(r => r.Culture).ToList();
        }
        catch (Exception error) when (error is InvalidOperationException or PlatformNotSupportedException or System.Runtime.InteropServices.COMException
                                          or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        // Never two recognitions on one engine.
        if (_engine is not null) await CancelAsync().ConfigureAwait(false);
        await Task.Run(() =>
        {
            SpeechRecognitionEngine engine;
            try
            {
                engine = new SpeechRecognitionEngine(culture);
            }
            catch (ArgumentException error)
            {
                throw new DictationFailure(
                    $"Voice input doesn't support {culture.DisplayName}. Pick another language in Settings › General › Voice.", inner: error);
            }
            try
            {
                engine.LoadGrammar(new DictationGrammar());
                try
                {
                    engine.SetInputToDefaultAudioDevice();
                }
                catch (InvalidOperationException error)
                {
                    throw new DictationFailure(SpeechPrivacy.NoMicrophone, SpeechPrivacy.SoundSettings, error);
                }
                cancellationToken.ThrowIfCancellationRequested();
                engine.SpeechHypothesized += OnHypothesized;
                engine.SpeechRecognized += OnRecognized;
                engine.SpeechRecognitionRejected += OnRejected;
                engine.RecognizeCompleted += OnCompleted;
                var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_lock)
                {
                    _engine = engine;
                    _completed = completed;
                    _running = true;
                }
                engine.RecognizeAsync(RecognizeMode.Multiple);
            }
            catch (Exception error)
            {
                Release(engine);
                if (error is OperationCanceledException) throw;
                throw SpeechPrivacy.FromException(error);
            }
        }, CancellationToken.None).ConfigureAwait(false);
    }

    public Task StopAsync() => Task.Run(StopHereAsync);

    private async Task StopHereAsync()
    {
        SpeechRecognitionEngine? engine;
        Task? completed;
        lock (_lock)
        {
            engine = _running ? _engine : null;
            completed = _completed?.Task;
        }
        if (engine is null) return;
        try
        {
            // Finishes the phrase being heard, then completes.
            engine.RecognizeAsyncStop();
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
        {
            return;
        }
        if (completed is not null) await completed.ConfigureAwait(false);
    }

    public Task CancelAsync() => Task.Run(CancelHere);

    private void CancelHere()
    {
        SpeechRecognitionEngine? engine;
        lock (_lock)
        {
            engine = _running ? _engine : null;
            _running = false;
        }
        try
        {
            engine?.RecognizeAsyncCancel();
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
        {
            // Already over.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CancelAsync().ConfigureAwait(false);
        SpeechRecognitionEngine? engine;
        lock (_lock)
        {
            engine = _engine;
            _engine = null;
        }
        if (engine is not null) await Task.Run(() => Release(engine)).ConfigureAwait(false);
    }

    private void Release(SpeechRecognitionEngine engine)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_engine, engine)) _engine = null;
            _running = false;
            _completed?.TrySetResult();
        }
        try
        {
            engine.SpeechHypothesized -= OnHypothesized;
            engine.SpeechRecognized -= OnRecognized;
            engine.SpeechRecognitionRejected -= OnRejected;
            engine.RecognizeCompleted -= OnCompleted;
            engine.Dispose();
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
        {
            // Going anyway.
        }
    }

    // MARK: The recognizer's events, on its own threads

    private void OnHypothesized(object? sender, SpeechHypothesizedEventArgs e)
    {
        int phrase;
        lock (_lock) phrase = _phrase;
        Event?.Invoke(DictationEvent.Guess(phrase, e.Result?.Text ?? ""));
    }

    private void OnRecognized(object? sender, SpeechRecognizedEventArgs e)
    {
        int phrase;
        lock (_lock) phrase = _phrase++;
        Event?.Invoke(DictationEvent.Final(phrase, e.Result?.Text ?? ""));
    }

    /// <summary>Heard as noise: the phrase's guess goes.</summary>
    private void OnRejected(object? sender, SpeechRecognitionRejectedEventArgs e)
    {
        int phrase;
        lock (_lock) phrase = _phrase++;
        Event?.Invoke(DictationEvent.Final(phrase, ""));
    }

    private void OnCompleted(object? sender, RecognizeCompletedEventArgs e)
    {
        int phrase;
        TaskCompletionSource? completed;
        lock (_lock)
        {
            phrase = _phrase;
            _running = false;
            completed = _completed;
        }
        completed?.TrySetResult();
        var harmless = e.Error is null;
        Event?.Invoke(DictationEvent.End(phrase, e.Error?.Message ?? (e.Cancelled ? "Cancelled" : "Completed"), harmless));
    }
}
