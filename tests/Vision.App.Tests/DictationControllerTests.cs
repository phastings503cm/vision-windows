using System.Windows.Controls;
using Vision.App.Infrastructure.Speech;
using Vision.App.Model.Voice;

namespace Vision.App.Tests;

/// <summary>Voice input's controller, driven through scripted recognizers and a clock the tests move: the words revise in
/// place, "send it" and a pause send through the prompt's own send, two quiet minutes stop, a session that ends by itself is
/// followed by a fresh one numbering on, failures close together stop with the reason, one engine at a time on the microphone,
/// a microphone change restarts, and Microsoft's online dictation stays out of Sensitive chats. Vision for macOS's dictation
/// rules; nothing here touches a real microphone.</summary>
public sealed class DictationControllerTests
{
    // MARK: Fakes

    /// <summary>A recognizer that says what the test tells it to.</summary>
    private sealed class ScriptedEngine(int firstPhrase, bool onDevice, Action<string> log, int number) : IDictationEngine
    {
        public int FirstPhrase { get; } = firstPhrase;
        public bool IsOnDevice => onDevice;
        public string LanguageTag => "en-US";
        public event Action<DictationEvent>? Event;
        public TaskCompletionSource? StartGate { get; set; }
        public Exception? StartFailure { get; set; }
        public bool Started { get; private set; }
        public bool Stopped { get; private set; }
        public bool Cancelled { get; private set; }
        public bool Disposed { get; private set; }

        public async Task StartAsync(CancellationToken cancellationToken = default)
        {
            log($"start {number}");
            if (StartGate is { } gate) await gate.Task;
            if (StartFailure is { } failure) throw failure;
            Started = true;
        }

        public Task StopAsync()
        {
            Stopped = true;
            return Task.CompletedTask;
        }

        public Task CancelAsync()
        {
            Cancelled = true;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            log($"dispose {number}");
            return default;
        }

        public void Guess(int phrase, string text) => Event?.Invoke(DictationEvent.Guess(phrase, text));
        public void Final(int phrase, string text) => Event?.Invoke(DictationEvent.Final(phrase, text));
        public void End(int phrase, string failure, bool harmless) => Event?.Invoke(DictationEvent.End(phrase, failure, harmless));
    }

    private sealed class FakeAudio : IDictationAudio
    {
        public volatile bool Present = true;
        public int MeterStarts;
        public bool HasMicrophone() => Present;
        public void StartMeter(Action<double> onLevel) => MeterStarts++;
        public void StopMeter() { }
        public event Action? DefaultMicrophoneChanged;
        public void Change() => DefaultMicrophoneChanged?.Invoke();
    }

    /// <summary>A place for words that records what it was given.</summary>
    private sealed class RecordingSink : IDictationSink
    {
        public List<string> Shown { get; } = [];
        public string? Finished { get; private set; }
        public int Submits { get; private set; }
        public bool CanSubmit { get; set; } = true;
        public bool IsSensitive { get; set; }
        public void Show(string transcript) => Shown.Add(transcript);
        public void Finish(string transcript) => Finished = transcript;
        public void Submit() => Submits++;
    }

    /// <summary>A text box that can send, like the prompt.</summary>
    private sealed class SendingBoxSink(TextBox box) : TextBoxSink(box)
    {
        public int Submits { get; private set; }
        public override bool CanSubmit => true;
        public override void Submit() => Submits++;
    }

    private sealed class Rig
    {
        private readonly Lock _lock = new();
        public DateTimeOffset Now = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);
        public DictationSettings Settings = DictationSettings.Default;
        public bool OnDevice;
        public List<ScriptedEngine> Engines { get; } = [];
        public List<string> Log { get; } = [];
        public FakeAudio Audio { get; } = new();
        public int Beeps;
        /// <summary>Changes each new engine before it is handed over.</summary>
        public Action<ScriptedEngine>? Prepare;
        public SpeechReader Reader { get; }
        public DictationController Controller { get; }

        public Rig()
        {
            Reader = new SpeechReader(listening: () => false, now: () => Now);
            Controller = new DictationController(() => Settings, MakeEngine, Audio, () => Now, Reader, () => Beeps++);
        }

        private IDictationEngine MakeEngine(DictationSettings settings, int firstPhrase)
        {
            lock (_lock)
            {
                var engine = new ScriptedEngine(firstPhrase, OnDevice, Note, Engines.Count + 1);
                Note($"create {Engines.Count + 1}");
                Prepare?.Invoke(engine);
                Engines.Add(engine);
                return engine;
            }
        }

        private void Note(string line)
        {
            lock (_lock) Log.Add(line);
        }

        public ScriptedEngine Engine(int index)
        {
            lock (_lock) return Engines[index];
        }

        public int EngineCount
        {
            get
            {
                lock (_lock) return Engines.Count;
            }
        }

        public async Task<ScriptedEngine> ListenAsync(IDictationSink sink)
        {
            Controller.Start(new DictationTarget.Into(sink));
            await Until(() => Controller.Phase == DictationPhase.Listening, "listening");
            return Engine(EngineCount - 1);
        }

        public void Wait(double seconds) => Now = Now.AddSeconds(seconds);
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 500; i++)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
        throw new TimeoutException($"Never got to: {what}");
    }

    /// <summary>Lets what the engines posted reach the controller.</summary>
    private static async Task Settle()
    {
        for (var i = 0; i < 5; i++) await Task.Delay(15);
    }

    // MARK: Words

    [Fact]
    public void PartialResultsRevisePlacedText() => UiThread.Run(async () =>
    {
        var rig = new Rig();
        var sink = new RecordingSink();
        var engine = await rig.ListenAsync(sink);
        engine.Guess(1, "fix the");
        engine.Guess(1, "fix the bug");
        engine.Final(1, "Fix the bug.");
        await Settle();
        Assert.Equal(["fix the", "fix the bug", "Fix the bug."], sink.Shown);
        Assert.Equal("Fix the bug.", rig.Controller.Heard);
        rig.Controller.Stop();
        await Until(() => rig.Controller.Phase == DictationPhase.Idle, "idle");
        Assert.Equal("Fix the bug.", sink.Finished);
        Assert.Equal(0, sink.Submits);
        Assert.True(engine.Stopped);
        Assert.True(engine.Disposed);
    });

    [Fact]
    public void SayingSendItSendsAfterAShortPause() => UiThread.Run(async () =>
    {
        var rig = new Rig { Settings = DictationSettings.Default with { VoiceSend = true } };
        var sink = new RecordingSink();
        var engine = await rig.ListenAsync(sink);
        Assert.True(rig.Controller.SendsByItself);
        engine.Final(1, "fix it send it");
        await Settle();
        rig.Wait(0.5);
        rig.Controller.Tick();
        Assert.Equal(DictationPhase.Listening, rig.Controller.Phase); // not yet: a short pause first
        rig.Wait(0.5);
        rig.Controller.Tick();
        await Until(() => rig.Controller.Phase == DictationPhase.Idle, "idle");
        Assert.Equal("fix it", sink.Finished);
        Assert.Equal("fix it", sink.Shown[^1]); // the command taken out of the prompt
        Assert.Equal(1, sink.Submits);
    });

    [Fact]
    public void SendWhenIStopTalkingWaitsForThePause() => UiThread.Run(async () =>
    {
        var rig = new Rig { Settings = DictationSettings.Default with { SendOnSilence = true } };
        var sink = new RecordingSink();
        var engine = await rig.ListenAsync(sink);
        engine.Final(1, "fix it");
        await Settle();
        rig.Wait(1.9);
        rig.Controller.Tick();
        Assert.Equal(DictationPhase.Listening, rig.Controller.Phase);
        rig.Wait(0.2);
        rig.Controller.Tick();
        await Until(() => rig.Controller.Phase == DictationPhase.Idle, "idle");
        Assert.Equal("fix it", sink.Finished);
        Assert.Equal(1, sink.Submits);
    });

    [Fact]
    public void NothingHeardForTwoMinutesStopsWithoutSending() => UiThread.Run(async () =>
    {
        var rig = new Rig { Settings = DictationSettings.Default with { SendOnSilence = true } };
        var sink = new RecordingSink();
        await rig.ListenAsync(sink);
        rig.Wait(60);
        rig.Controller.Tick();
        Assert.Equal(DictationPhase.Listening, rig.Controller.Phase); // nothing heard: a pause doesn't send
        rig.Wait(61);
        rig.Controller.Tick();
        await Until(() => rig.Controller.Phase == DictationPhase.Idle, "idle");
        Assert.Equal(0, sink.Submits);
        Assert.Null(rig.Controller.ErrorMessage);
    });

    [Fact]
    public void APauseWithNothingHeardDoesNotSubmit() => UiThread.Run(async () =>
    {
        var rig = new Rig { Settings = DictationSettings.Default with { SendOnSilence = true } };
        var sink = new RecordingSink();
        await rig.ListenAsync(sink);
        rig.Controller.Stop(send: true);
        await Until(() => rig.Controller.Phase == DictationPhase.Idle, "idle");
        Assert.Equal("", sink.Finished);
        Assert.Equal(0, sink.Submits);
    });

    [Fact]
    public void SendItWithOnlyAPictureInTheBoxStillSubmits() => UiThread.Run(async () =>
    {
        // The composer's own send decides whether there's anything to go (a picture, a linked file): the command always asks.
        var rig = new Rig { Settings = DictationSettings.Default with { VoiceSend = true } };
        var sink = new RecordingSink();
        var engine = await rig.ListenAsync(sink);
        engine.Final(1, "send it");
        await Settle();
        rig.Wait(1);
        rig.Controller.Tick();
        await Until(() => rig.Controller.Phase == DictationPhase.Idle, "idle");
        Assert.Equal("", sink.Finished);
        Assert.Equal(1, sink.Submits);
    });

    [Fact]
    public void SendItRemovesTheCommandFromThePrompt() => UiThread.Run(async () =>
    {
        var rig = new Rig { Settings = DictationSettings.Default with { VoiceSend = true } };
        var box = new TextBox();
        var sink = new SendingBoxSink(box);
        var engine = await rig.ListenAsync(sink);
        engine.Guess(1, "fix the parser");
        engine.Final(1, "Fix the parser. Send it.");
        await Settle();
        Assert.Equal("Fix the parser. Send it.", box.Text);
        rig.Wait(1);
        rig.Controller.Tick();
        await Until(() => rig.Controller.Phase == DictationPhase.Idle, "idle");
        Assert.Equal("Fix the parser.", box.Text);
        Assert.Equal(1, sink.Submits);
    });

    // MARK: Sessions that end, failures

    [Fact]
    public void AHarmlessSessionEndRestartsSilently() => UiThread.Run(async () =>
    {
        var rig = new Rig();
        var sink = new RecordingSink();
        var first = await rig.ListenAsync(sink);
        first.Final(1, "one");
        first.End(2, "TimeoutExceeded", harmless: true);
        await Until(() => rig.EngineCount == 2 && rig.Engine(1).Started, "a fresh session");
        var second = rig.Engine(1);
        Assert.Equal(2, second.FirstPhrase); // the phrases number on
        Assert.True(first.Disposed);
        Assert.Null(rig.Controller.ErrorMessage);
        Assert.Equal(DictationPhase.Listening, rig.Controller.Phase);
        second.Final(2, "two");
        first.Final(1, "stray"); // the old session's late words don't land
        await Settle();
        Assert.Equal("one two", rig.Controller.Heard);
        Assert.Equal(0, rig.Beeps);
    });

    [Fact]
    public void FourFailuresInTenSecondsStopWithTheReason() => UiThread.Run(async () =>
    {
        var rig = new Rig();
        var sink = new RecordingSink();
        await rig.ListenAsync(sink);
        for (var i = 0; i < 4; i++)
        {
            var engine = rig.Engine(rig.EngineCount - 1);
            await Until(() => engine.Started, "started");
            engine.Final(i + 1, $"word{i}");
            engine.End(i + 2, "NetworkFailure", harmless: false);
            rig.Wait(1);
            if (i < 3) await Until(() => rig.EngineCount == i + 2, "a fresh session");
        }
        await Until(() => rig.Controller.Phase == DictationPhase.Idle, "idle");
        Assert.Equal("Speech recognition keeps failing: NetworkFailure.", rig.Controller.ErrorMessage);
        Assert.Equal(1, rig.Beeps);
        Assert.Equal("word0 word1 word2 word3", sink.Finished); // what was heard stays in the prompt
    });

    [Fact]
    public void AnEngineThatCantStartSaysWhyWithItsSettingsPage() => UiThread.Run(async () =>
    {
        var rig = new Rig { Prepare = engine => engine.StartFailure = SpeechPrivacy.FromException(new System.Runtime.InteropServices.COMException("", SpeechPrivacy.OnlineSpeechOff)) };
        rig.Controller.Start(new DictationTarget.Into(new RecordingSink()));
        await Until(() => rig.Controller.Phase == DictationPhase.Idle, "idle");
        Assert.Equal(SpeechPrivacy.OnlineSpeechOffMessage, rig.Controller.ErrorMessage);
        Assert.Equal(SpeechPrivacy.SpeechSettings, rig.Controller.ErrorSettingsUri);
        Assert.True(rig.Engine(0).Disposed);
        // The next start clears it.
        rig.Prepare = null;
        await rig.ListenAsync(new RecordingSink());
        Assert.Null(rig.Controller.ErrorMessage);
    });

    [Fact]
    public void NoMicrophoneSaysWhereToPickOne() => UiThread.Run(async () =>
    {
        var rig = new Rig();
        rig.Audio.Present = false;
        rig.Controller.Start(new DictationTarget.Into(new RecordingSink()));
        await Until(() => rig.Controller.Phase == DictationPhase.Idle, "idle");
        Assert.Equal("No microphone found. Connect one, or pick an input in Settings › System › Sound.", rig.Controller.ErrorMessage);
        Assert.Equal("ms-settings:sound", rig.Controller.ErrorSettingsUri);
        Assert.Equal(0, rig.EngineCount);
    });

    [Fact]
    public void NoComposerSaysWhy() => UiThread.Run(async () =>
    {
        var rig = new Rig();
        rig.Controller.ComposerProvider = () => null;
        rig.Controller.Start(new DictationTarget.Composer());
        await Until(() => rig.Controller.Phase == DictationPhase.Idle, "idle");
        Assert.Equal("Click in the prompt first: there's nowhere to type what you say.", rig.Controller.ErrorMessage);
        Assert.Equal(0, rig.EngineCount);
        rig.Controller.Dismiss();
        Assert.Null(rig.Controller.ErrorMessage);
    });

    [Fact]
    public void TheFocusedBoxTakesTheWordsElseThePrompt() => UiThread.Run(async () =>
    {
        var rig = new Rig();
        var prompt = new RecordingSink();
        var field = new RecordingSink { CanSubmit = false };
        rig.Controller.ComposerProvider = () => prompt;
        rig.Controller.FocusedProvider = () => field;
        rig.Controller.Toggle();
        await Until(() => rig.Controller.Phase == DictationPhase.Listening, "listening");
        Assert.False(rig.Controller.SendsByItself);
        rig.Engine(0).Final(1, "hello");
        await Settle();
        Assert.Equal(["hello"], field.Shown);
        rig.Controller.Toggle();
        await Until(() => rig.Controller.Phase == DictationPhase.Idle, "idle");
        // Nothing focused that takes words: the prompt.
        rig.Controller.FocusedProvider = () => null;
        rig.Controller.Toggle();
        await Until(() => rig.Controller.Phase == DictationPhase.Listening, "listening");
        rig.Engine(1).Final(1, "there");
        await Settle();
        Assert.Equal(["there"], prompt.Shown);
        // The microphone always types into the prompt, whatever has the focus.
        rig.Controller.Stop();
        await Until(() => rig.Controller.Phase == DictationPhase.Idle, "idle");
        rig.Controller.FocusedProvider = () => field;
        rig.Controller.TogglePrompt();
        await Until(() => rig.Controller.Phase == DictationPhase.Listening, "listening");
        rig.Engine(2).Final(1, "again");
        await Settle();
        Assert.Equal(["there", "again"], prompt.Shown);
    });

    [Fact]
    public void AHandlerHearsEveryChangeThenTheFinalWords() => UiThread.Run(async () =>
    {
        var rig = new Rig();
        var heard = new List<(string, bool)>();
        rig.Controller.Start(new DictationTarget.Handler((text, final) => heard.Add((text, final))));
        await Until(() => rig.Controller.Phase == DictationPhase.Listening, "listening");
        rig.Engine(0).Guess(1, "open");
        rig.Engine(0).Final(1, "Open it.");
        await Settle();
        rig.Controller.Stop(send: true);
        await Until(() => rig.Controller.Phase == DictationPhase.Idle, "idle");
        Assert.Equal([("open", false), ("Open it.", false), ("Open it.", true)], heard);
    });

    // MARK: One engine on the microphone

    [Fact]
    public void StopThenStartDuringStartupRunsOneEngine() => UiThread.Run(async () =>
    {
        var rig = new Rig();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Prepare = engine =>
        {
            if (engine.FirstPhrase == 1 && rig.Engines.Count == 0) engine.StartGate = gate;
        };
        var sink = new RecordingSink();
        rig.Controller.Start(new DictationTarget.Into(sink));
        await Until(() => rig.EngineCount == 1, "the first engine");
        rig.Controller.Stop();
        await Until(() => rig.Controller.Phase == DictationPhase.Idle, "idle");
        rig.Controller.Start(new DictationTarget.Into(sink));
        await Settle();
        Assert.Equal(1, rig.EngineCount); // the second waits while the first is still on the microphone
        gate.SetResult();
        await Until(() => rig.Controller.Phase == DictationPhase.Listening, "listening");
        var first = rig.Engine(0);
        var second = rig.Engine(1);
        Assert.True(first.Cancelled);
        Assert.True(first.Disposed);
        Assert.True(second.Started);
        // The second engine was made only once the first was gone.
        Assert.True(rig.Log.IndexOf("dispose 1") < rig.Log.IndexOf("create 2"), string.Join(", ", rig.Log));
        // And the first one's words go nowhere.
        first.Final(1, "ghost");
        second.Final(1, "real");
        await Settle();
        Assert.Equal("real", rig.Controller.Heard);
    });

    [Fact]
    public void AnEngineReplacedWhileItStartsIsLetGo() => UiThread.Run(async () =>
    {
        // The session ends by itself and a fresh engine starts slowly; before it is up the microphone changes and another
        // restart takes over. The slow one mustn't be left on the microphone, listening with nobody hearing it.
        var rig = new Rig();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = await rig.ListenAsync(new RecordingSink());
        rig.Prepare = engine =>
        {
            if (rig.Engines.Count == 1) engine.StartGate = gate;
        };
        first.End(1, "TimeoutExceeded", harmless: true);
        await Until(() => rig.EngineCount == 2, "the fresh engine");
        rig.Wait(2);
        rig.Audio.Change();
        await Settle();
        gate.SetResult();
        await Until(() => rig.EngineCount == 3 && rig.Engine(2).Started, "the engine for the new microphone");
        await Settle();
        var replaced = rig.Engine(1);
        Assert.True(replaced.Cancelled);
        Assert.True(replaced.Disposed);
        Assert.False(rig.Engine(2).Disposed);
        Assert.Equal(DictationPhase.Listening, rig.Controller.Phase);
        rig.Engine(2).Final(1, "heard");
        replaced.Final(1, "lost");
        await Settle();
        Assert.Equal("heard", rig.Controller.Heard);
    });

    [Fact]
    public void APlaceThatFailsToTakeTheLastWordsStillEndsListening() => UiThread.Run(async () =>
    {
        var rig = new Rig();
        await rig.ListenAsync(new ThrowingSink());
        rig.Controller.Stop();
        await Until(() => rig.Controller.Phase == DictationPhase.Idle, "idle");
        Assert.Null(rig.Controller.StartedAt);
        // Voice input isn't stuck at "Finishing…": it starts again.
        await rig.ListenAsync(new RecordingSink());
    });

    /// <summary>A place for words that breaks when listening ends.</summary>
    private sealed class ThrowingSink : IDictationSink
    {
        public void Show(string transcript) { }
        public void Finish(string transcript) => throw new InvalidOperationException("the box went away");
        public bool CanSubmit => false;
        public void Submit() { }
    }

    // MARK: Read aloud, Sensitive chats

    [Fact]
    public void StartingVoiceInputStopsReadAloud() => UiThread.Run(async () =>
    {
        var rig = new Rig();
        rig.Reader.Speak("A reply being read.");
        Assert.True(rig.Reader.IsSpeaking);
        await rig.ListenAsync(new RecordingSink());
        Assert.False(rig.Reader.IsSpeaking);
    });

    [Fact]
    public void ASensitiveChatKeepsMicrosoftsDictationOut() => UiThread.Run(async () =>
    {
        var rig = new Rig();
        rig.Controller.Start(new DictationTarget.Into(new RecordingSink { IsSensitive = true }));
        await Until(() => rig.Controller.Phase == DictationPhase.Idle, "idle");
        Assert.Equal(DictationController.SensitiveChat, rig.Controller.ErrorMessage);
        Assert.False(rig.Engine(0).Started);
        Assert.True(rig.Engine(0).Disposed);
        // Recognized on this PC, nothing leaves it: a Sensitive chat may dictate.
        rig.OnDevice = true;
        await rig.ListenAsync(new RecordingSink { IsSensitive = true });
        Assert.True(rig.Controller.IsOnDevice);
    });

    // MARK: The microphone changing

    [Fact]
    public void ADeviceChangeWithinASecondOfStartingIsIgnored() => UiThread.Run(async () =>
    {
        var rig = new Rig();
        await rig.ListenAsync(new RecordingSink());
        rig.Wait(0.5);
        rig.Audio.Change();
        await Settle();
        Assert.Equal(1, rig.EngineCount);
    });

    [Fact]
    public void ADeviceChangeRestartsWithANewEngine() => UiThread.Run(async () =>
    {
        var rig = new Rig();
        var sink = new RecordingSink();
        var first = await rig.ListenAsync(sink);
        first.Final(1, "one");
        await Settle();
        rig.Wait(2);
        rig.Audio.Change();
        await Until(() => rig.EngineCount == 2 && rig.Engine(1).Started, "the new engine");
        var second = rig.Engine(1);
        Assert.True(first.Disposed);
        Assert.Equal(2, second.FirstPhrase);
        second.Final(2, "two");
        await Settle();
        Assert.Equal("one two", rig.Controller.Heard);
        // A second change straight after the restart is part of it.
        rig.Audio.Change();
        await Settle();
        Assert.Equal(2, rig.EngineCount);
        Assert.Null(rig.Controller.ErrorMessage);
    });

    [Fact]
    public void AFailedRestartAfterStoppingSaysNothing() => UiThread.Run(async () =>
    {
        var rig = new Rig();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await rig.ListenAsync(new RecordingSink());
        rig.Prepare = engine =>
        {
            engine.StartGate = gate;
            engine.StartFailure = new InvalidOperationException("the device went");
        };
        rig.Wait(2);
        rig.Audio.Change();
        await Until(() => rig.EngineCount == 2, "the new engine");
        rig.Controller.Stop();
        gate.SetResult();
        await Until(() => rig.Controller.Phase == DictationPhase.Idle, "idle");
        await Settle();
        Assert.Null(rig.Controller.ErrorMessage);
        Assert.Equal(0, rig.Beeps);
    });

    [Fact]
    public void AFailedRestartWhileListeningSaysTheMicrophoneWentAway() => UiThread.Run(async () =>
    {
        var rig = new Rig();
        await rig.ListenAsync(new RecordingSink());
        rig.Prepare = engine => engine.StartFailure = new InvalidOperationException("the device went");
        rig.Wait(2);
        rig.Audio.Change();
        await Until(() => rig.Controller.Phase == DictationPhase.Idle, "idle");
        Assert.Equal("The microphone went away.", rig.Controller.ErrorMessage);
    });

    [Fact]
    public void TheMeterRisesAtOnceAndFallsGentlyWhileListening() => UiThread.Run(async () =>
    {
        var rig = new Rig();
        rig.Controller.Meter(0.9);
        Assert.Equal(0, rig.Controller.Level); // not listening yet
        await rig.ListenAsync(new RecordingSink());
        rig.Controller.Meter(0.8);
        Assert.Equal(0.8, rig.Controller.Level, 9);
        rig.Controller.Meter(0.2);
        Assert.Equal(0.65, rig.Controller.Level, 9);
        rig.Controller.Stop();
        await Until(() => rig.Controller.Phase == DictationPhase.Idle, "idle");
        Assert.Equal(0, rig.Controller.Level);
    });
}
