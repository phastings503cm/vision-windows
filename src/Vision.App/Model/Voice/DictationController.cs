using System.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Vision.App.Infrastructure.Speech;
using Vision.Core;

namespace Vision.App.Model.Voice;

// MARK: - Voice input (Ctrl+Shift+Space)
//
// Session › Start Voice Input (Ctrl+Shift+Space), or the microphone beside the prompt's +, listens and types what you say into
// the prompt at the caret. Words appear as they are heard and are corrected in place as the recognizer firms them up.
// Ctrl+Shift+Space again, Esc, or the bar's Stop button stops; so can a pause ("Send when I stop talking") or saying "send
// it" at the end (both off by default, Settings › General › Voice), which also send the prompt. (Vision for macOS uses ⇧⌘S;
// on Windows Ctrl+Shift+S is Save All.)
//
// Recognition is Microsoft's online dictation, or this PC's own recognizer when "Recognize speech on this PC when possible"
// is on and Windows has one for the language. A recognition session that ends by itself is followed by a fresh one, its
// phrases numbered on, and DictationTranscript joins the pieces; failures close together stop with the reason. Only one
// engine is ever on the microphone: starting one waits for the last to be gone. Engines run off the UI thread and hand over
// plain values; everything here runs on the UI thread. The phases and rules are Vision for macOS's DictationController.
//
// Anything else that wants to listen (the launcher, later) calls Start: NewChat opens a new chat and dictates its first
// prompt, Handler hands the words to a closure.

public enum DictationPhase { Idle, Starting, Listening, Finishing }

/// <summary>Where dictated words go.</summary>
public abstract record DictationTarget
{
    private DictationTarget() { }

    /// <summary>The prompt (the microphone beside it): always the prompt, not whatever has the focus.</summary>
    public sealed record Composer : DictationTarget;

    /// <summary>Whichever text box has the keyboard focus, else the prompt (Ctrl+Shift+Space).</summary>
    public sealed record Focused : DictationTarget;

    /// <summary>A new chat: it opens and its prompt is dictated.</summary>
    public sealed record NewChat : DictationTarget;

    /// <summary>A closure, given everything heard so far each time it changes; <c>final</c> is true once, when listening stops.</summary>
    public sealed record Handler(Action<string, bool> OnText) : DictationTarget;

    /// <summary>A particular place.</summary>
    public sealed record Into(IDictationSink Sink) : DictationTarget;
}

/// <summary>The voice-input settings a dictation reads (Settings › General › Voice).</summary>
public readonly record struct DictationSettings(string Language, bool PreferOnDevice, bool SendOnSilence, double SilenceSeconds, bool VoiceSend)
{
    public static DictationSettings Default => new("", false, false, DictationTiming.DefaultSilenceSeconds, false);
}

public sealed partial class DictationController : ObservableObject
{
    public static DictationController Shared { get; } = new();

    public const string NowhereToType = "Click in the prompt first: there's nowhere to type what you say.";
    public const string MicrophoneWentAway = "The microphone went away.";
    public const string KeepsStopping = "Speech recognition keeps stopping by itself.";
    public const string SensitiveChat =
        "This chat is Sensitive, and voice input would send what you say to Microsoft's online speech service. Turn on " +
        "“Recognize speech on this PC when possible” in Settings › General › Voice for a language this PC recognizes, or type instead.";

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsActive))] private DictationPhase _phase;
    /// <summary>The microphone's loudness, 0–1, for the meter (about fifteen times a second while listening).</summary>
    [ObservableProperty] private double _level;
    /// <summary>When listening began, for the elapsed time.</summary>
    [ObservableProperty] private DateTimeOffset? _startedAt;
    /// <summary>Why listening couldn't start or stopped early, shown above the prompt until dismissed or the next start.</summary>
    [ObservableProperty] private string? _errorMessage;
    /// <summary>The Windows Settings page <see cref="ErrorMessage"/> is about, for its "Open Windows Settings" button.</summary>
    [ObservableProperty] private string? _errorSettingsUri;
    /// <summary>Whether the words are recognized on this PC (otherwise by Microsoft's online service).</summary>
    [ObservableProperty] private bool _isOnDevice;
    /// <summary>What has been heard so far.</summary>
    [ObservableProperty] private string _heard = "";
    /// <summary>Whether the dictation will send its prompt by itself (a pause or "send it"), for the bar to say so.</summary>
    [ObservableProperty] private bool _sendsByItself;

    public bool IsActive => Phase != DictationPhase.Idle;

    /// <summary>The prompt on screen, focused, as a place for words (a new chat when none is open); installed by the window.</summary>
    public Func<IDictationSink?>? ComposerProvider { get; set; }
    /// <summary>The text box with the keyboard focus as a place for words, or null; installed by the window.</summary>
    public Func<IDictationSink?>? FocusedProvider { get; set; }
    /// <summary>Opens a new chat for <see cref="DictationTarget.NewChat"/>; installed by the window.</summary>
    public Action? OpenNewChat { get; set; }

    private Func<DictationSettings> _settings;
    private Func<DictationSettings, int, IDictationEngine> _engines;
    private IDictationAudio _audio;
    private readonly Func<DateTimeOffset> _now;
    private readonly SpeechReader? _reader;
    private readonly Action _beep;

    // The running dictation.
    private IDictationSink? _sink;
    private DictationTranscript _transcript = new();
    private IDictationEngine? _engine;
    /// <summary>Numbers engines; only the live one's events count, so a replaced engine's late words can't land.</summary>
    private int _engineCount;
    private int _liveEngine;
    private int _highestPhrase;
    private DateTimeOffset _lastHeardAt;
    private DateTimeOffset _lastInputRestart = DateTimeOffset.MinValue;
    private readonly DictationFailures _failures = new();
    /// <summary>Sessions that end by themselves without failing, close together: a recognizer that won't stay up.</summary>
    private readonly DictationFailures _ends = new(limit: 8);
    private bool _sendPending;
    /// <summary>Counts starts, so a start still waiting on Windows when it's stopped and started again gives up rather than
    /// running alongside the new one.</summary>
    private int _attempt;
    /// <summary>One engine on the microphone at a time: starting one waits until the last is gone.</summary>
    private readonly SemaphoreSlim _microphone = new(1, 1);
    private DispatcherTimer? _ticker;
    private Dispatcher? _dispatcher;
    private bool _watchingInput;

    /// <param name="settings">The voice settings (Settings › General › Voice); defaults until the app installs its own.</param>
    /// <param name="engines">Makes the recognizer for a dictation, numbering its phrases from the given one.</param>
    /// <param name="audio">The microphone: whether there is one, its level, its changes.</param>
    /// <param name="now">The clock (tests move it themselves).</param>
    /// <param name="reader">Read-aloud, stopped when listening starts (null: <see cref="SpeechReader.Shared"/>).</param>
    /// <param name="beep">The sound a failure makes (null: Windows' beep).</param>
    public DictationController(Func<DictationSettings>? settings = null, Func<DictationSettings, int, IDictationEngine>? engines = null,
                               IDictationAudio? audio = null, Func<DateTimeOffset>? now = null, SpeechReader? reader = null, Action? beep = null)
    {
        _settings = settings ?? (static () => DictationSettings.Default);
        _engines = engines ?? (static (s, phrase) => DictationEngines.Create(s.Language, s.PreferOnDevice, phrase));
        _audio = audio ?? WindowsMicrophone.Shared;
        _now = now ?? (static () => DateTimeOffset.UtcNow);
        _reader = reader;
        _beep = beep ?? (static () => SystemSounds.Beep.Play());
    }

    /// <summary>Where the settings come from (the app's config).</summary>
    public void Install(Func<DictationSettings> settings) => _settings = settings;

    /// <summary>Another recognizer and microphone (the self-test's scripted ones, on a PC that may have no microphone); null
    /// puts Windows' back. Only while idle.</summary>
    internal void UseEngines(Func<DictationSettings, int, IDictationEngine>? engines, IDictationAudio? audio = null)
    {
        if (IsActive) return;
        _engines = engines ?? (static (s, phrase) => DictationEngines.Create(s.Language, s.PreferOnDevice, phrase));
        _audio = audio ?? WindowsMicrophone.Shared;
    }

    private SpeechReader Reader => _reader ?? SpeechReader.Shared;

    /// <summary>Whether words are going into <paramref name="element"/> right now (the prompt holds back auto-correct).</summary>
    public bool IsDictatingInto(object element) => IsActive && _sink?.Owns(element) == true;

    // MARK: Starting and stopping

    /// <summary>Ctrl+Shift+Space: start listening into the focused text box (else the prompt), or stop.</summary>
    public void Toggle()
    {
        if (IsActive) Stop();
        else Start(new DictationTarget.Focused());
    }

    /// <summary>The microphone beside the prompt: start listening into the prompt itself (not into whatever has the focus, such
    /// as the code editor beside the chat), or stop.</summary>
    public void TogglePrompt()
    {
        if (IsActive) Stop();
        else Start(new DictationTarget.Composer());
    }

    /// <summary>Start listening into <paramref name="target"/>. Does nothing while already listening (stop first).</summary>
    public void Start(DictationTarget target)
    {
        if (Phase != DictationPhase.Idle) return;
        _dispatcher = Dispatcher.CurrentDispatcher;
        ErrorMessage = null;
        ErrorSettingsUri = null;
        Phase = DictationPhase.Starting;
        var attempt = ++_attempt;
        // A reply being read aloud would be heard as speech.
        Reader.Stop();
        _ = BeginAsync(target, attempt);
    }

    /// <summary>Stop listening. With <paramref name="send"/>, the prompt goes once the last words are in (the prompt only).</summary>
    public void Stop(bool send = false)
    {
        if (Phase is not (DictationPhase.Starting or DictationPhase.Listening)) return;
        Phase = DictationPhase.Finishing;
        _sendPending = send;
        _ = FinishAsync();
    }

    /// <summary>Dismiss the bar's error.</summary>
    public void Dismiss()
    {
        ErrorMessage = null;
        ErrorSettingsUri = null;
    }

    /// <summary>The app is closing: stop listening at once, sending nothing.</summary>
    public void Shutdown()
    {
        _attempt++;
        StopMonitors();
        var engine = _engine;
        _engine = null;
        _liveEngine = 0;
        _sink = null;
        _sendPending = false;
        Level = 0;
        StartedAt = null;
        SendsByItself = false;
        Phase = DictationPhase.Idle;
        if (engine is not null) _ = DiscardAsync(engine);
    }

    private async Task BeginAsync(DictationTarget requested, int attempt)
    {
        // Still this start, not stopped (or stopped and started again) while it waited.
        bool Current() => Phase == DictationPhase.Starting && _attempt == attempt;
        try
        {
            // Where the words go, first and at once: the focus is the one there was when the shortcut was pressed.
            var sink = await ResolveAsync(requested);
            if (!Current()) return;
            if (sink is null)
            {
                Fail(NowhereToType);
                return;
            }
            if (!await Task.Run(_audio.HasMicrophone))
            {
                if (Current()) Fail(SpeechPrivacy.NoMicrophone, SpeechPrivacy.SoundSettings);
                return;
            }
            if (!Current()) return;
            var settings = _settings();
            _sink = sink;
            _transcript = new DictationTranscript();
            Heard = "";
            _highestPhrase = 0;
            _failures.Reset();
            _ends.Reset();
            SendsByItself = sink.CanSubmit && (settings.SendOnSilence || settings.VoiceSend);
            var engine = await StartEngineAsync(settings, 1, Current, sink, SpeechPrivacy.FromException);
            if (engine is null) return;
            IsOnDevice = engine.IsOnDevice;
            _lastHeardAt = _now();
            StartedAt = _lastHeardAt;
            Phase = DictationPhase.Listening;
            StartMonitors();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (Current()) Fail(SpeechPrivacy.FromException(error));
        }
    }

    /// <summary>A recognizer, started, once the last one is off the microphone — or null when this start is no longer wanted
    /// (stopped meanwhile) or failed (then the dictation has failed with the reason, if it was still wanted).</summary>
    private async Task<IDictationEngine?> StartEngineAsync(DictationSettings settings, int firstPhrase, Func<bool> current, IDictationSink sink,
                                                          Func<Exception, DictationFailure> describe)
    {
        await _microphone.WaitAsync();
        IDictationEngine? engine = null;
        try
        {
            if (!current()) return null;
            engine = await Task.Run(() => _engines(settings, firstPhrase));
            if (!current())
            {
                await DiscardAsync(engine, locked: true);
                return null;
            }
            // Microsoft's online dictation hears what's said; a Sensitive chat's words mustn't reach it.
            if (!engine.IsOnDevice && sink.IsSensitive)
            {
                await DiscardAsync(engine, locked: true);
                Fail(SensitiveChat);
                return null;
            }
            var number = ++_engineCount;
            engine.Event += heard => Post(number, heard);
            _liveEngine = number;
            await engine.StartAsync();
            // Stopped meanwhile, or replaced before it was even up (its session ended at once, or the microphone changed, and
            // another restart took over): off the microphone, so there's never a second engine listening unheard.
            if (!current() || _liveEngine != number)
            {
                if (_liveEngine == number) _liveEngine = 0;
                await DiscardAsync(engine, locked: true);
                return null;
            }
            _engine = engine;
            return engine;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (engine is not null) await DiscardAsync(engine, locked: true);
            if (current()) Fail(describe(error));
            return null;
        }
        finally
        {
            _microphone.Release();
        }
    }

    private async Task FinishAsync()
    {
        try
        {
            StopMonitors();
            var engine = _engine;
            _engine = null;
            if (engine is not null)
            {
                await _microphone.WaitAsync();
                try
                {
                    // The last words arrive shortly after the audio ends; wait a moment for them, not forever.
                    var stop = engine.StopAsync();
                    if (await Task.WhenAny(stop, Task.Delay(TimeSpan.FromSeconds(DictationTiming.FinishWaitSeconds))) != stop)
                        _ = stop.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
                    // What the stop delivered was posted to this thread before it finished: let it land first.
                    await Dispatcher.Yield(DispatcherPriority.Background);
                    _liveEngine = 0;
                    await DiscardAsync(engine, locked: true);
                }
                finally
                {
                    _microphone.Release();
                }
            }

            // The sink stays this dictation's while it takes the last words (the prompt holds back auto-correct until then).
            var sink = _sink;
            var text = _transcript.Text;
            var wantsSend = _sendPending;
            _sendPending = false;
            if (sink is { CanSubmit: true } && _settings().VoiceSend && VoiceCommand.StrippingSend(text) is { } stripped)
            {
                sink.Show(stripped); // takes the spoken command out of the prompt
                sink.Finish(stripped);
                // Always: the composer's own send decides whether there is anything to go (words typed before, pictures, file or
                // folder chips), and does nothing when there isn't.
                sink.Submit();
            }
            else
            {
                sink?.Finish(text);
                if (wantsSend && sink is { CanSubmit: true } && text.Length > 0) sink.Submit();
            }
        }
        finally
        {
            // Whatever the place for the words did, listening is over: a sink that threw mustn't leave voice input stuck at
            // "Finishing…", where neither the shortcut nor the microphone could start it again.
            _sink = null;
            _liveEngine = 0;
            Level = 0;
            StartedAt = null;
            SendsByItself = false;
            Phase = DictationPhase.Idle;
        }
    }

    private void Fail(DictationFailure failure) => Fail(failure.Message, failure.SettingsUri);

    private void Fail(string message, string? settingsUri = null)
    {
        // The bar above the prompt says why; the beep is for when no prompt is on screen.
        _beep();
        ErrorMessage = message;
        ErrorSettingsUri = settingsUri;
        StopMonitors();
        var engine = _engine;
        _engine = null;
        _liveEngine = 0;
        _sink?.Finish(_transcript.Text);
        _sink = null;
        _transcript = new DictationTranscript();
        _sendPending = false;
        Level = 0;
        StartedAt = null;
        SendsByItself = false;
        Phase = DictationPhase.Idle;
        if (engine is not null) _ = DiscardAsync(engine);
    }

    /// <summary>Off the microphone for good.</summary>
    private async Task DiscardAsync(IDictationEngine engine, bool locked = false)
    {
        if (!locked) await _microphone.WaitAsync();
        try
        {
            try
            {
                await engine.CancelAsync();
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // Going anyway.
            }
            try
            {
                await engine.DisposeAsync();
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // Going anyway.
            }
        }
        finally
        {
            if (!locked) _microphone.Release();
        }
    }

    // MARK: What the recognizer heard

    /// <summary>From the engine's thread to this one, with the engine's number.</summary>
    private void Post(int engine, DictationEvent heard)
    {
        var dispatcher = _dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;
        dispatcher.BeginInvoke(() => Received(engine, heard));
    }

    private void Received(int engine, DictationEvent heard)
    {
        if (engine != _liveEngine || Phase is not (DictationPhase.Listening or DictationPhase.Finishing)) return;
        if (heard.Text is { } text)
        {
            _highestPhrase = Math.Max(_highestPhrase, heard.Phrase);
            var before = _transcript.Text;
            _transcript.Apply(text, heard.Phrase, heard.IsFinal);
            var now = _transcript.Text;
            if (now != before)
            {
                Heard = now;
                _lastHeardAt = _now();
                _sink?.Show(now);
            }
        }
        if (!heard.Ended || Phase != DictationPhase.Listening) return;
        // The session ended by itself while still listening (a long silence, a network hiccup): carry on in a fresh one.
        // Repeated failures stop with the reason instead of looping.
        var at = _now();
        if (!heard.Harmless && _failures.Add(at))
        {
            Fail($"Speech recognition keeps failing: {heard.Failure}.");
            return;
        }
        if (_ends.Add(at))
        {
            Fail(KeepsStopping);
            return;
        }
        _ = RestartAsync(Math.Max(_highestPhrase + 1, heard.Phrase), SpeechPrivacy.FromException);
    }

    /// <summary>A fresh recognizer in place of the one there was, numbering on from <paramref name="firstPhrase"/>.</summary>
    private async Task RestartAsync(int firstPhrase, Func<Exception, DictationFailure> describe)
    {
        var attempt = _attempt;
        bool Current() => Phase == DictationPhase.Listening && _attempt == attempt;
        var old = _engine;
        _engine = null;
        _liveEngine = 0; // the old one's late words are dropped
        if (old is not null) await DiscardAsync(old);
        if (!Current() || _sink is not { } sink) return;
        var engine = await StartEngineAsync(_settings(), firstPhrase, Current, sink, describe);
        if (engine is not null) IsOnDevice = engine.IsOnDevice;
    }

    // MARK: The meter, the clock, pauses, the microphone changing

    private void StartMonitors()
    {
        _ticker ??= new DispatcherTimer(TimeSpan.FromSeconds(DictationTiming.TickSeconds), DispatcherPriority.Background, (_, _) => Tick(),
            _dispatcher ?? Dispatcher.CurrentDispatcher);
        _ticker.Start();
        _audio.StartMeter(OnLevel);
        if (!_watchingInput)
        {
            _audio.DefaultMicrophoneChanged += OnMicrophoneChanged;
            _watchingInput = true;
        }
    }

    private void StopMonitors()
    {
        _ticker?.Stop();
        _audio.StopMeter();
        if (_watchingInput)
        {
            _audio.DefaultMicrophoneChanged -= OnMicrophoneChanged;
            _watchingInput = false;
        }
    }

    private void OnLevel(double level)
    {
        var dispatcher = _dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;
        dispatcher.BeginInvoke(DispatcherPriority.Background, () => Meter(level));
    }

    /// <summary>Rise quickly, fall gently, so the meter reads as a voice rather than flicker.</summary>
    internal void Meter(double level)
    {
        if (Phase != DictationPhase.Listening) return;
        Level = DictationMeter.Smooth(Level, level);
    }

    private void OnMicrophoneChanged()
    {
        var dispatcher = _dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;
        dispatcher.BeginInvoke(InputChanged);
    }

    /// <summary>A microphone plugged in or taken away while listening: start again on the new input. (Starting can itself
    /// announce a change, and so can starting the replacement: changes within a second of either are part of that.)</summary>
    internal void InputChanged()
    {
        var now = _now();
        if (Phase != DictationPhase.Listening || StartedAt is not { } started
            || (now - started).TotalSeconds <= DictationTiming.RestartDebounceSeconds
            || (now - _lastInputRestart).TotalSeconds <= DictationTiming.RestartDebounceSeconds) return;
        _lastInputRestart = now;
        _ = RestartForInputAsync();
    }

    private async Task RestartForInputAsync()
    {
        var attempt = _attempt;
        bool Current() => Phase == DictationPhase.Listening && _attempt == attempt;
        _audio.StopMeter();
        try
        {
            if (!await Task.Run(_audio.HasMicrophone))
            {
                if (Current()) Fail(SpeechPrivacy.NoMicrophone, SpeechPrivacy.SoundSettings);
                return;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (Current()) Fail(MicrophoneWentAway);
            return;
        }
        if (!Current()) return;
        await RestartAsync(_highestPhrase + 1,
            error => error is DictationFailure { SettingsUri: not null } known ? known : new DictationFailure(MicrophoneWentAway, inner: error));
        if (!Current()) return;
        _lastInputRestart = _now();
        _audio.StartMeter(OnLevel);
    }

    /// <summary>Every quarter second while listening: "send it" and a pause, the pause that sends, two minutes of nothing.</summary>
    internal void Tick()
    {
        if (Phase != DictationPhase.Listening || _sink is not { } sink) return;
        var settings = _settings();
        var quiet = (_now() - _lastHeardAt).TotalSeconds;
        switch (DictationTiming.Next(quiet, sink.CanSubmit, settings.VoiceSend, settings.SendOnSilence, settings.SilenceSeconds, _transcript.Text))
        {
            case DictationStep.Send:
                Stop(send: true);
                break;
            case DictationStep.Stop:
                Stop();
                break;
        }
    }

    // MARK: Targets

    private async Task<IDictationSink?> ResolveAsync(DictationTarget requested)
    {
        switch (requested)
        {
            case DictationTarget.Into into:
                return into.Sink;
            case DictationTarget.Handler handler:
                return new HandlerSink(handler.OnText);
            case DictationTarget.Composer:
                return ComposerProvider?.Invoke();
            case DictationTarget.Focused:
                return FocusedProvider?.Invoke() ?? ComposerProvider?.Invoke();
            case DictationTarget.NewChat:
                OpenNewChat?.Invoke();
                // The chat's prompt appears once the new chat is laid out.
                for (var i = 0; i < 40; i++)
                {
                    if (ComposerProvider?.Invoke() is { } composer) return composer;
                    await Task.Delay(50);
                }
                return null;
            default:
                return null;
        }
    }
}
