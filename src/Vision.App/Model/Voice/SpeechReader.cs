using CommunityToolkit.Mvvm.ComponentModel;
using Vision.App.Infrastructure.Speech;
using Vision.Core;

namespace Vision.App.Model.Voice;

// MARK: - Reading replies aloud
//
// The speaker beside a reply (or its right-click Read Aloud) speaks it with a Windows voice; "Read replies aloud" (Settings ›
// General › Voice) speaks each reply in the chat on screen when its turn ends. Markdown is turned into plain sentences first
// (SpeechText): code blocks become "code block", links their words. Speech stops when you send a prompt, start voice input,
// press Ctrl+. (or the composer's Stop) or click the speaker again; a turn you stopped isn't read when it ends soon after.
//
// With an ElevenLabs key saved (Settings › Integrations) the voice can be an ElevenLabs one instead: the text goes to ElevenLabs
// off the UI thread and the MP3 that comes back plays. Stopping cancels a request still on its way. When the request fails, the
// Windows voice reads the reply instead and the app's banner says why; a Sensitive chat's replies never go to ElevenLabs.
// Vision for macOS's SpeechReader. All on the UI thread.

/// <summary>The read-aloud settings a reading uses.</summary>
public readonly record struct ReadAloudSettings(bool ReadReplies, double Pace, string Engine, bool HasElevenLabsKey, SpeechDefaults Defaults)
{
    public static ReadAloudSettings Default => new(false, ReadAloudPace.Normal, ReadAloudEngines.SystemRaw, false, new SpeechDefaults());
}

public sealed partial class SpeechReader : ObservableObject
{
    public static SpeechReader Shared { get; } = new();

    /// <summary>What is being read (the reply's markdown), null when quiet.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsSpeaking))] private string? _speaking;

    public bool IsSpeaking => Speaking is not null;

    /// <summary>Whether the chat on screen is Sensitive (its replies don't go to ElevenLabs); installed by the chat view.</summary>
    public Func<bool>? SensitiveOnScreen { get; set; }

    /// <summary>Says why the Windows voice took over (the app's banner).</summary>
    public event Action<string>? Notice;

    private ISpeechOutput _output;
    private Func<ReadAloudSettings> _settings;
    private Func<string, SpeechDefaults, CancellationToken, Task<byte[]>> _fetch;
    private readonly Func<bool>? _listening;
    private readonly Func<DateTimeOffset> _now;

    /// <summary>The sound being played. The output reports a sound's end later, after the next one may have started; only the
    /// current one's end means quiet.</summary>
    private int? _current;
    /// <summary>The text of the ElevenLabs audio playing, for the Windows voice to read should it fail to play.</summary>
    private string? _recorded;
    private double _pace = ReadAloudPace.Normal;
    /// <summary>Counts readings: a stop or a newer reading changes it, and audio fetched for an older one is dropped.</summary>
    private int _reading;
    /// <summary>The request on its way to ElevenLabs; cancelled by <see cref="Stop()"/>.</summary>
    private CancellationTokenSource? _fetching;
    /// <summary>Chats whose turn the person stopped, and when: the reply cut short isn't read when the turn ends (soon after).</summary>
    private readonly Dictionary<string, DateTimeOffset> _hushed = new(StringComparer.Ordinal);

    /// <param name="output">Where the sound goes (null: nowhere until the app installs Windows' speech).</param>
    /// <param name="settings">The read-aloud settings (null: the defaults).</param>
    /// <param name="fetch">ElevenLabs' audio for a text (null: none, so the Windows voice reads).</param>
    /// <param name="listening">Whether voice input listens (null: <see cref="DictationController.Shared"/>).</param>
    /// <param name="now">The clock (tests move it themselves).</param>
    public SpeechReader(ISpeechOutput? output = null, Func<ReadAloudSettings>? settings = null,
                        Func<string, SpeechDefaults, CancellationToken, Task<byte[]>>? fetch = null, Func<bool>? listening = null,
                        Func<DateTimeOffset>? now = null)
    {
        _output = output ?? new SilentOutput();
        _output.Finished += OnFinished;
        _settings = settings ?? (static () => ReadAloudSettings.Default);
        _fetch = fetch ?? NoFetch;
        _listening = listening;
        _now = now ?? (static () => DateTimeOffset.UtcNow);
    }

    private static Task<byte[]> NoFetch(string text, SpeechDefaults chosen, CancellationToken cancellationToken) =>
        Task.FromException<byte[]>(new IntegrationException(ElevenLabsReadAloud.NoKey));

    /// <summary>Where the sound goes, the settings, and ElevenLabs' audio (the app, at launch).</summary>
    public void Install(ISpeechOutput output, Func<ReadAloudSettings> settings, Func<string, SpeechDefaults, CancellationToken, Task<byte[]>> fetch)
    {
        Stop();
        _output.Finished -= OnFinished;
        _output.Dispose();
        _output = output;
        _output.Finished += OnFinished;
        _settings = settings;
        _fetch = fetch;
    }

    private bool Listening => _listening?.Invoke() ?? DictationController.Shared.IsActive;

    /// <summary>Read <paramref name="markdown"/> aloud, replacing anything being read. <paramref name="sensitive"/>: whether
    /// it is a Sensitive chat's (null: the chat on screen's).</summary>
    public void Speak(string markdown, bool? sensitive = null)
    {
        var text = SpeechText.Plain(markdown);
        Stop();
        // A voice reading while voice input listens would be heard as speech.
        if (text.Length == 0 || Listening) return;
        // Speaking before the voice is chosen, so the speaker shows as active while ElevenLabs' audio is on its way.
        Speaking = markdown;
        var settings = _settings();
        _pace = settings.Pace;
        var choice = ReadAloudChoice.For(settings.Engine, settings.HasElevenLabsKey, sensitive ?? SensitiveOnScreen?.Invoke() ?? false,
            settings.Defaults);
        if (choice.Notice is { } notice) Notice?.Invoke(notice);
        if (choice.ElevenLabs) _ = SpeakWithElevenLabsAsync(text, choice.Defaults);
        else SpeakWithWindowsVoice(text);
    }

    private void SpeakWithWindowsVoice(string text)
    {
        _recorded = null;
        _current = _output.Speak(text, _pace);
    }

    /// <summary>Ask ElevenLabs for the audio off the UI thread, then play it — unless reading stopped meanwhile.</summary>
    private async Task SpeakWithElevenLabsAsync(string text, SpeechDefaults chosen)
    {
        var reading = ++_reading;
        var fetching = new CancellationTokenSource();
        _fetching = fetching;
        try
        {
            var audio = await _fetch(text, chosen, fetching.Token);
            if (reading != _reading) return;
            _fetching = null;
            _recorded = text;
            _current = _output.Play(audio, ReadAloudPace.ForRecordedAudio(_pace));
        }
        catch (OperationCanceledException)
        {
            // Stopped: nothing to say.
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (reading != _reading) return;
            _fetching = null;
            FallBack(text, error.Message);
        }
        finally
        {
            if (ReferenceEquals(_fetching, fetching)) _fetching = null;
            fetching.Dispose();
        }
    }

    /// <summary>The ElevenLabs voice didn't work: say why, and read it with the Windows voice.</summary>
    private void FallBack(string text, string reason)
    {
        Notice?.Invoke(ReadAloudChoice.Fallback(reason));
        if (Speaking is null) return;
        SpeakWithWindowsVoice(text);
    }

    private void OnFinished(int sound, string? failure)
    {
        if (sound != _current) return;
        var recorded = _recorded;
        _current = null;
        _recorded = null;
        if (failure is not null && recorded is not null)
        {
            FallBack(recorded, $"ElevenLabs' audio couldn't be played ({failure})");
            return;
        }
        if (failure is not null) Notice?.Invoke($"Couldn't read the reply aloud: {failure}");
        Speaking = null;
    }

    /// <summary>Read it, or stop if it's the one being read.</summary>
    public void Toggle(string markdown)
    {
        if (Speaking == markdown) Stop();
        else Speak(markdown);
    }

    public void Stop()
    {
        if (Speaking is null && !_output.IsBusy && _fetching is null && _current is null) return;
        Speaking = null;
        _current = null;
        _recorded = null;
        _reading++;
        var fetching = _fetching;
        _fetching = null;
        fetching?.Cancel();
        _output.StopAll();
    }

    /// <summary>The Stop button or Ctrl+.: quiet now, and don't read out the reply that stopping cuts short.</summary>
    public void Stop(string? hushing)
    {
        Stop();
        if (hushing is not null) _hushed[hushing] = _now();
    }

    /// <summary>Don't read out the reply <paramref name="sessionId"/>'s turn ends on (the chat is being deleted), without
    /// stopping what is being read now.</summary>
    public void Hush(string sessionId) => _hushed[sessionId] = _now();

    /// <summary>A turn in the chat on screen ended: with "Read replies aloud" on, read its last answer.</summary>
    public void TurnEnded(SessionVM session)
    {
        DateTimeOffset? stoppedAt = _hushed.Remove(session.Id, out var at) ? at : null;
        if (stoppedAt is { } stopped && (_now() - stopped).TotalSeconds < DictationTiming.HushSeconds) return;
        if (!_settings().ReadReplies || ReplyToRead(session) is not { } reply) return;
        Speak(reply.Text, session.Sensitive);
    }

    /// <summary>The reply a finished turn reads: the chat's last message, when it is an answer with words in it — not a notice
    /// ("Stopped.") or an error. (The last message, not the last entry: a tool call after it doesn't hide it.)</summary>
    internal static MessageEntryVM? ReplyToRead(SessionVM session) =>
        session.Entries.OfType<MessageEntryVM>().LastOrDefault() is { IsAssistant: true } reply && !string.IsNullOrWhiteSpace(reply.Text)
            ? reply
            : null;

    /// <summary>The app is closing.</summary>
    public void Shutdown()
    {
        Stop();
        _output.Dispose();
    }

    /// <summary>No sound at all: before the app installs Windows' speech (and in tests that don't give one).</summary>
    private sealed class SilentOutput : ISpeechOutput
    {
        private int _number;
        public int Speak(string text, double pace) => ++_number;
        public int Play(byte[] audio, double speed) => ++_number;
        public void StopAll() { }
        public bool IsBusy => false;
        public event Action<int, string?>? Finished { add { } remove { } }
        public void Dispose() { }
    }
}
