using System.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Vision.Core;
using Windows.Media.SpeechRecognition;

namespace Vision.App.Model;

// MARK: - Voice input (Ctrl+Shift+Space)
//
// Edit › Start Voice Input (Ctrl+Shift+Space), or the microphone beside the prompt's +, listens and types what you say into
// the prompt at the caret. Words appear as they are heard and are corrected in place as the recognizer firms them up.
// Ctrl+Shift+Space again, Esc, or the bar's Stop button stops; so can a pause ("Send when I stop talking") or saying
// "send it" at the end (both off by default, Settings › General › Voice), which also send the prompt. (Vision for macOS
// uses ⇧⌘S; on Windows Ctrl+Shift+S is Save All.)
//
// Recognition is Windows' own continuous dictation (Windows.Media.SpeechRecognition), which needs "Online speech
// recognition" on and microphone access for desktop apps; when Windows refuses, the bar above the prompt says which
// setting to change and opens it. Dictation is online: what you say goes to Microsoft's speech service, so the bar says
// "Listening (Microsoft's speech service)" and a Sensitive chat refuses to start it. What happens to the words — merging
// guesses, typing them in place, the pause and "send it" — is DictationSession's job, in the core; this class owns the
// recognizer and hands its events over on the UI thread.

/// <summary>Voice input: one dictation at a time, into the prompt.</summary>
public sealed partial class VoiceInput : ObservableObject
{
    public static VoiceInput Shared { get; } = new();

    public enum VoicePhase { Idle, Starting, Listening, Finishing }

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsActive))] private VoicePhase _phase;
    /// <summary>Why listening couldn't start or stopped early (or why a reply couldn't be read), shown above the prompt
    /// until dismissed or the next start.</summary>
    [ObservableProperty] private VoiceProblem? _problem;
    /// <summary>When listening began, for the elapsed time.</summary>
    [ObservableProperty] private DateTimeOffset? _startedAt;
    /// <summary>How this dictation ends — "sends when you pause · Esc to stop" — for the bar.</summary>
    [ObservableProperty] private string _hint = "";

    public bool IsActive => Phase != VoicePhase.Idle;

    private SpeechRecognizer? _recognizer;
    private DictationSession? _session;
    private DispatcherTimer? _ticker;
    private Dispatcher? _dispatcher;
    private bool _sendPending;
    /// <summary>Counts starts, so a start still waiting on Windows when it's stopped and started again gives up rather than
    /// running alongside the new one.</summary>
    private int _attempt;
    /// <summary>Counts recognizers released, so events from one that is gone are dropped.</summary>
    private int _hearing;

    private VoiceInput() { }

    /// <summary>Start listening into <paramref name="sink"/>. Does nothing while already listening (stop first).</summary>
    public void Start(IDictationSink sink, DictationOptions options)
    {
        if (Phase != VoicePhase.Idle) return;
        _dispatcher = Dispatcher.CurrentDispatcher;
        Problem = null;
        Phase = VoicePhase.Starting;
        var attempt = ++_attempt;
        // A reply being read aloud would be heard as speech.
        SpeechReader.Shared.Stop();
        _ = BeginAsync(sink, options, attempt);
    }

    /// <summary>Stop listening. With <paramref name="send"/>, the prompt goes once the last words are in.</summary>
    public void Stop(bool send = false)
    {
        if (Phase == VoicePhase.Listening)
        {
            Phase = VoicePhase.Finishing;
            _sendPending = send;
            _ = FinishAsync();
        }
        else if (Phase == VoicePhase.Starting)
        {
            // The start notices when Windows answers, and ends there.
            Phase = VoicePhase.Finishing;
            _sendPending = send;
        }
    }

    private async Task BeginAsync(IDictationSink sink, DictationOptions options, int attempt)
    {
        SpeechRecognizer? recognizer = null;
        try
        {
            if (SpeechRecognizer.SystemSpeechLanguage is not { } language)
            {
                Fail(VoiceProblems.NoSpeechLanguage, attempt);
                return;
            }
            recognizer = new SpeechRecognizer(language);
            recognizer.Constraints.Add(new SpeechRecognitionTopicConstraint(SpeechRecognitionScenario.Dictation, "dictation"));
            var compiled = await recognizer.CompileConstraintsAsync();
            if (attempt != _attempt || Phase != VoicePhase.Starting)
            {
                // Stopped while Windows got ready: nothing was heard.
                recognizer.Dispose();
                if (attempt == _attempt) End();
                return;
            }
            if (compiled.Status != SpeechRecognitionResultStatus.Success)
            {
                recognizer.Dispose();
                Fail(VoiceProblems.FromStatus(compiled.Status.ToString()) ?? VoiceProblems.NoSpeechLanguage, attempt);
                return;
            }
            var continuous = recognizer.ContinuousRecognitionSession;
            // DictationSession stops after two quiet minutes; Windows mustn't stop sooner on its own.
            continuous.AutoStopSilenceTimeout = TimeSpan.FromMinutes(5);
            recognizer.HypothesisGenerated += OnHypothesis;
            continuous.ResultGenerated += OnResult;
            continuous.Completed += OnCompleted;
            _recognizer = recognizer;
            _session = new DictationSession(sink, options, DateTimeOffset.UtcNow);
            await continuous.StartAsync(SpeechContinuousRecognitionMode.Default);
            if (attempt != _attempt) return;
            if (Phase != VoicePhase.Starting)
            {
                // Stopped while the microphone came up: finish as a stop while listening would.
                await FinishAsync();
                return;
            }
            Hint = _session.StopHint;
            StartedAt = DateTimeOffset.UtcNow;
            Phase = VoicePhase.Listening;
            _ticker ??= new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => Tick(), _dispatcher!);
            _ticker.Start();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (attempt != _attempt) return;
            if (ReferenceEquals(_recognizer, recognizer)) Release();
            else recognizer?.Dispose();
            Fail(VoiceProblems.FromHResult(ex.HResult, ex.Message), attempt);
        }
    }

    private void Tick()
    {
        if (Phase != VoicePhase.Listening || _session is not { } session) return;
        switch (session.Tick(DateTimeOffset.UtcNow))
        {
            case DictationStep.Send:
                Stop(send: true);
                break;
            case DictationStep.Stop:
                Stop();
                break;
        }
    }

    /// <summary>Stop the recognizer (its last words still arrive), then put the final words in and maybe send.</summary>
    private async Task FinishAsync()
    {
        _ticker?.Stop();
        if (_recognizer is { } recognizer)
        {
            try
            {
                // StopAsync delivers what was still being heard; a recognizer that hangs is cancelled instead. Whatever the
                // abandoned stop ends with later (cancelled, or failing on a released recognizer) is looked at, so it
                // isn't reported as an unobserved task failure.
                var stop = recognizer.ContinuousRecognitionSession.StopAsync().AsTask();
                _ = stop.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                if (await Task.WhenAny(stop, Task.Delay(TimeSpan.FromSeconds(1.5))) != stop)
                    await recognizer.ContinuousRecognitionSession.CancelAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Already stopped (it ended by itself): nothing more to hear.
            }
            // Results the stop delivered were posted to this thread at normal priority: let them land first.
            await Dispatcher.Yield(DispatcherPriority.Background);
            Release();
        }
        var session = _session;
        _session = null;
        session?.Finish(_sendPending);
        End();
    }

    private void Release()
    {
        if (_recognizer is not { } recognizer) return;
        _recognizer = null;
        Interlocked.Increment(ref _hearing);
        recognizer.HypothesisGenerated -= OnHypothesis;
        recognizer.ContinuousRecognitionSession.ResultGenerated -= OnResult;
        recognizer.ContinuousRecognitionSession.Completed -= OnCompleted;
        try
        {
            recognizer.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }

    private void End()
    {
        _ticker?.Stop();
        _sendPending = false;
        StartedAt = null;
        Hint = "";
        Phase = VoicePhase.Idle;
    }

    /// <summary>Listening couldn't start or broke off: what was heard stays in the prompt, and the bar says why.</summary>
    private void Fail(VoiceProblem problem, int attempt)
    {
        if (attempt != _attempt) return;
        Release();
        var session = _session;
        _session = null;
        session?.Finish(send: false);
        End();
        Problem = problem;
        SystemSounds.Beep.Play();
    }

    /// <summary>Show a problem from elsewhere in voice (reading aloud) in the same bar.</summary>
    public void Report(VoiceProblem problem) => Problem = problem;

    // MARK: The recognizer's events, on its own threads
    //
    // Each is handed to the UI thread with the number of the recognizer it came from: one that lands after its recognizer
    // was released (a late result of a stopped dictation) is dropped.

    private void OnHypothesis(SpeechRecognizer sender, SpeechRecognitionHypothesisGeneratedEventArgs args)
    {
        var text = args.Hypothesis?.Text ?? "";
        var heard = Volatile.Read(ref _hearing);
        _dispatcher?.BeginInvoke(() =>
        {
            if (heard == _hearing) _session?.Hypothesis(text, DateTimeOffset.UtcNow);
        });
    }

    private void OnResult(SpeechContinuousRecognitionSession sender, SpeechContinuousRecognitionResultGeneratedEventArgs args)
    {
        // Noise heard as a word or two (Low or Rejected confidence) is dropped, with the guesses shown for it.
        var result = args.Result;
        var keep = result is not null && DictationSession.Keeps(result.Status.ToString(), result.Confidence.ToString());
        var text = keep ? result!.Text ?? "" : "";
        var heard = Volatile.Read(ref _hearing);
        _dispatcher?.BeginInvoke(() =>
        {
            if (heard == _hearing) _session?.Result(text, DateTimeOffset.UtcNow);
        });
    }

    private void OnCompleted(SpeechContinuousRecognitionSession sender, SpeechContinuousRecognitionCompletedEventArgs args)
    {
        var status = args.Status.ToString();
        var heard = Volatile.Read(ref _hearing);
        _dispatcher?.BeginInvoke(() =>
        {
            // Only an end Windows chose while still listening (a stop we asked for is handled by FinishAsync).
            if (heard != _hearing || Phase != VoicePhase.Listening) return;
            if (VoiceProblems.FromStatus(status) is { } problem) Fail(problem, _attempt);
            else Stop();
        });
    }
}
