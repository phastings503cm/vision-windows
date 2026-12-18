using Vision.App.Infrastructure.Speech;
using Vision.App.Model;
using Vision.App.Model.Voice;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>Reading replies aloud, through a recording output and a clock the tests move: a replaced reply's late end leaves the
/// new one speaking, the speaker toggles, code blocks aren't read, nothing is read while voice input listens, a stopped turn
/// isn't read when it ends, only an answer is read, and the ElevenLabs voice plays its audio, falls back to the Windows voice
/// with a notice, never hears a Sensitive chat, and goes quiet without a word when stopped. Vision for macOS's SpeechReader.</summary>
public sealed class SpeechReaderTests
{
    /// <summary>Records what it was asked to speak or play; the test says when each sound ends.</summary>
    private sealed class RecordingOutput : ISpeechOutput
    {
        private int _number;
        public List<(int Number, string Text, double Pace)> Spoken { get; } = [];
        public List<(int Number, byte[] Audio, double Speed)> Played { get; } = [];
        public int Stops { get; private set; }
        public int? Playing { get; private set; }

        public int Speak(string text, double pace)
        {
            Playing = ++_number;
            Spoken.Add((_number, text, pace));
            return _number;
        }

        public int Play(byte[] audio, double speed)
        {
            Playing = ++_number;
            Played.Add((_number, audio, speed));
            return _number;
        }

        public void StopAll()
        {
            Stops++;
            if (Playing is { } stopped)
            {
                Playing = null;
                Finished?.Invoke(stopped, null);
            }
        }

        public bool IsBusy => Playing is not null;
        public event Action<int, string?>? Finished;

        public void End(int number, string? failure = null)
        {
            if (Playing == number) Playing = null;
            Finished?.Invoke(number, failure);
        }

        public void Dispose() { }
    }

    private sealed class Rig
    {
        public DateTimeOffset Now = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);
        public ReadAloudSettings Settings = ReadAloudSettings.Default with { ReadReplies = true };
        public bool Listening;
        public RecordingOutput Output { get; } = new();
        public List<string> Notices { get; } = [];
        public List<(string Text, SpeechDefaults Chosen)> Fetched { get; } = [];
        public Func<string, CancellationToken, Task<byte[]>> Fetch = (_, _) => Task.FromResult<byte[]>([1, 2, 3]);
        public SpeechReader Reader { get; }

        public Rig()
        {
            Reader = new SpeechReader(Output, () => Settings, (text, chosen, token) =>
            {
                Fetched.Add((text, chosen));
                return Fetch(text, token);
            }, () => Listening, () => Now);
            Reader.Notice += Notices.Add;
        }

        public void UseElevenLabs(string voice = "voice-7") =>
            Settings = Settings with { Engine = "elevenlabs", HasElevenLabsKey = true, Defaults = new SpeechDefaults(voice, "Aria", "eleven_v4") };
    }

    private static SessionVM Chat(params (MessageRole Role, string Text)[] messages)
    {
        var chat = new SessionVM("chat-1", "Chat", null);
        foreach (var (role, text) in messages) chat.AppendMessage(role, text);
        return chat;
    }

    private static async Task Settle()
    {
        for (var i = 0; i < 5; i++) await Task.Delay(10);
    }

    [Fact]
    public void ALateEndOfAReplacedReplyKeepsTheNewOneSpeaking() => UiThread.Run(() =>
    {
        var rig = new Rig();
        rig.Reader.Speak("Reply A");
        var a = rig.Output.Spoken[^1].Number;
        rig.Reader.Speak("Reply B");
        Assert.Equal("Reply B", rig.Reader.Speaking);
        rig.Output.End(a); // A's end arrives after B started
        Assert.Equal("Reply B", rig.Reader.Speaking);
        rig.Output.End(rig.Output.Spoken[^1].Number);
        Assert.Null(rig.Reader.Speaking);
        Assert.False(rig.Reader.IsSpeaking);
        return Task.CompletedTask;
    });

    [Fact]
    public void ToggleOnTheSameReplyStops() => UiThread.Run(() =>
    {
        var rig = new Rig();
        rig.Reader.Toggle("A reply.");
        Assert.True(rig.Reader.IsSpeaking);
        rig.Reader.Toggle("A reply.");
        Assert.False(rig.Reader.IsSpeaking);
        Assert.True(rig.Output.Stops > 0);
        rig.Reader.Toggle("Another reply.");
        Assert.Equal("Another reply.", rig.Reader.Speaking);
        return Task.CompletedTask;
    });

    [Fact]
    public void CodeBlocksAreNotSpoken() => UiThread.Run(() =>
    {
        var rig = new Rig { Settings = ReadAloudSettings.Default with { Pace = 1.25 } };
        rig.Reader.Speak("Here's the fix:\n\n```cs\nvar x = 1;\n```\n\nSee **this**.");
        Assert.Equal(("Here's the fix:\n\n(code block)\n\nSee this.", 1.25), (rig.Output.Spoken.Single().Text, rig.Output.Spoken.Single().Pace));
        return Task.CompletedTask;
    });

    [Fact]
    public void NothingIsSpokenWhileListening() => UiThread.Run(() =>
    {
        var rig = new Rig { Listening = true };
        rig.Reader.Speak("A reply.");
        Assert.Empty(rig.Output.Spoken);
        Assert.False(rig.Reader.IsSpeaking);
        return Task.CompletedTask;
    });

    [Fact]
    public void AStoppedTurnIsNotReadWhenItEnds() => UiThread.Run(() =>
    {
        var rig = new Rig();
        var chat = Chat((MessageRole.User, "Do it"), (MessageRole.Assistant, "Partly done"));
        rig.Reader.Stop(hushing: chat.Id);
        rig.Now = rig.Now.AddSeconds(5);
        rig.Reader.TurnEnded(chat);
        Assert.Empty(rig.Output.Spoken);
        // The hush is used up, and an old one doesn't count.
        rig.Reader.Stop(hushing: chat.Id);
        rig.Now = rig.Now.AddSeconds(31);
        rig.Reader.TurnEnded(chat);
        Assert.Equal("Partly done", rig.Output.Spoken.Single().Text);
        return Task.CompletedTask;
    });

    [Fact]
    public void StoppingWithNothingRunningLeavesNoHush() => UiThread.Run(() =>
    {
        var rig = new Rig();
        var chat = Chat((MessageRole.Assistant, "Done."));
        rig.Reader.Speak("Something else.");
        rig.Reader.Stop(hushing: null); // Ctrl+. with nothing running: quiet, nothing hushed
        Assert.False(rig.Reader.IsSpeaking);
        rig.Reader.TurnEnded(chat);
        Assert.Equal("Done.", rig.Output.Spoken[^1].Text);
        return Task.CompletedTask;
    });

    [Fact]
    public void OnlyAnAssistantReplyIsRead() => UiThread.Run(() =>
    {
        var rig = new Rig();
        rig.Reader.TurnEnded(Chat((MessageRole.Assistant, "Done."), (MessageRole.Notice, "Stopped.")));
        rig.Reader.TurnEnded(Chat((MessageRole.Assistant, "Done."), (MessageRole.Error, "The model refused.")));
        rig.Reader.TurnEnded(Chat((MessageRole.User, "Hello")));
        rig.Reader.TurnEnded(Chat((MessageRole.Assistant, "   ")));
        Assert.Empty(rig.Output.Spoken);
        return Task.CompletedTask;
    });

    [Fact]
    public void TurnEndedReadsTheLastReply() => UiThread.Run(() =>
    {
        // The last message, not the last entry: a tool call after the answer doesn't hide it.
        var rig = new Rig();
        var chat = Chat((MessageRole.User, "Check it"), (MessageRole.Assistant, "All good."));
        chat.AddFinishedTool("t1", "read_file", "README.md", "Read", null, ok: true, rig.Now);
        rig.Reader.TurnEnded(chat);
        Assert.Equal("All good.", rig.Output.Spoken.Single().Text);
        return Task.CompletedTask;
    });

    [Fact]
    public void ReadRepliesOffReadsNothing() => UiThread.Run(() =>
    {
        var rig = new Rig { Settings = ReadAloudSettings.Default };
        rig.Reader.TurnEnded(Chat((MessageRole.Assistant, "Done.")));
        Assert.Empty(rig.Output.Spoken);
        // The speaker still reads when asked.
        rig.Reader.Speak("Done.");
        Assert.Single(rig.Output.Spoken);
        return Task.CompletedTask;
    });

    // MARK: ElevenLabs

    [Fact]
    public void TheElevenLabsVoicePlaysItsAudio() => UiThread.Run(async () =>
    {
        var rig = new Rig();
        rig.UseElevenLabs();
        rig.Settings = rig.Settings with { Pace = 1.4 };
        rig.Reader.Speak("Hello **there**.");
        Assert.Equal("Hello **there**.", rig.Reader.Speaking); // speaking while the audio is on its way
        await Settle();
        Assert.Equal(("Hello there.", new SpeechDefaults("voice-7", "Aria", "eleven_v4")), rig.Fetched.Single());
        var played = rig.Output.Played.Single();
        Assert.Equal([1, 2, 3], played.Audio);
        Assert.Equal(1.3, played.Speed); // ElevenLabs' audio plays within 0.7×–1.3×
        Assert.Empty(rig.Output.Spoken);
        rig.Output.End(played.Number);
        Assert.False(rig.Reader.IsSpeaking);
        Assert.Empty(rig.Notices);
    });

    [Fact]
    public void AFailedRequestFallsBackToTheWindowsVoiceAndSaysWhy() => UiThread.Run(async () =>
    {
        var rig = new Rig { Fetch = (_, _) => Task.FromException<byte[]>(new IntegrationException("ElevenLabs is rate limiting this key. Wait a moment and try again.")) };
        rig.UseElevenLabs();
        rig.Reader.Speak("A reply.");
        await Settle();
        Assert.Equal("Read Aloud used the Windows voice: ElevenLabs is rate limiting this key. Wait a moment and try again.", rig.Notices.Single());
        Assert.Equal("A reply.", rig.Output.Spoken.Single().Text);
        Assert.Equal("A reply.", rig.Reader.Speaking);
    });

    [Fact]
    public void AudioThatWontPlayFallsBack() => UiThread.Run(async () =>
    {
        var rig = new Rig();
        rig.UseElevenLabs();
        rig.Reader.Speak("A reply.");
        await Settle();
        rig.Output.End(rig.Output.Played.Single().Number, "the file is damaged");
        Assert.Equal("Read Aloud used the Windows voice: ElevenLabs' audio couldn't be played (the file is damaged)", rig.Notices.Single());
        Assert.Equal("A reply.", rig.Output.Spoken.Single().Text);
        Assert.True(rig.Reader.IsSpeaking);
    });

    [Fact]
    public void StoppingCancelsTheRequestAndSaysNothing() => UiThread.Run(async () =>
    {
        CancellationToken seen = default;
        var rig = new Rig
        {
            Fetch = async (_, token) =>
            {
                seen = token;
                await Task.Delay(Timeout.Infinite, token);
                return [];
            },
        };
        rig.UseElevenLabs();
        rig.Reader.Speak("A reply.");
        await Settle();
        Assert.True(rig.Reader.IsSpeaking);
        rig.Reader.Stop();
        await Settle();
        Assert.True(seen.IsCancellationRequested);
        Assert.False(rig.Reader.IsSpeaking);
        Assert.Empty(rig.Notices);
        Assert.Empty(rig.Output.Spoken);
        Assert.Empty(rig.Output.Played);
    });

    [Fact]
    public void AudioForAReplyNoLongerWantedIsDropped() => UiThread.Run(async () =>
    {
        var first = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var rig = new Rig { Fetch = (_, _) => ++calls == 1 ? first.Task : Task.FromResult<byte[]>([9]) };
        rig.UseElevenLabs();
        rig.Reader.Speak("First reply.");
        rig.Reader.Speak("Second reply.");
        await Settle();
        first.SetResult([1]); // the first answer comes back late
        await Settle();
        Assert.Equal([9], rig.Output.Played.Single().Audio);
        Assert.Equal("Second reply.", rig.Reader.Speaking);
    });

    [Fact]
    public void ASensitiveChatsReplyNeverGoesToElevenLabs() => UiThread.Run(async () =>
    {
        var rig = new Rig();
        rig.UseElevenLabs();
        var chat = Chat((MessageRole.Assistant, "Patient notes summarised."));
        chat.Sensitive = true;
        rig.Reader.TurnEnded(chat);
        await Settle();
        Assert.Empty(rig.Fetched);
        Assert.Equal("Patient notes summarised.", rig.Output.Spoken.Single().Text);
        Assert.Equal(ReadAloudChoice.SensitiveNotice, rig.Notices.Single());
        // The speaker in the chat on screen asks the same.
        rig.Reader.SensitiveOnScreen = () => true;
        rig.Reader.Speak("Another one.");
        await Settle();
        Assert.Empty(rig.Fetched);
    });

    [Fact]
    public void WithoutAKeyTheWindowsVoiceReadsQuietly() => UiThread.Run(async () =>
    {
        var rig = new Rig();
        rig.UseElevenLabs();
        rig.Settings = rig.Settings with { HasElevenLabsKey = false };
        rig.Reader.Speak("A reply.");
        await Settle();
        Assert.Empty(rig.Fetched);
        Assert.Empty(rig.Notices);
        Assert.Single(rig.Output.Spoken);
    });
}
