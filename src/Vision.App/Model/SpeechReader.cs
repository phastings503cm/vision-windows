using System.Windows.Threading;
using Vision.Core;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.SpeechSynthesis;

namespace Vision.App.Model;

// MARK: - Reading replies aloud
//
// The speaker under a reply speaks it with a Windows voice (Windows.Media.SpeechSynthesis, played through a MediaPlayer);
// "Read replies aloud" (Settings › General › Voice) speaks each reply in the chat on screen when its turn ends. Markdown is
// turned into plain sentences first (SpeechText): code blocks become "code block", links their words. Speech stops when
// you send a prompt, start voice input, press Ctrl+. or click the speaker again.

/// <summary>Reads replies aloud, one at a time.</summary>
public sealed class SpeechReader
{
    public static SpeechReader Shared { get; } = new();

    /// <summary>A reply the person stopped (Stop or Ctrl+.) isn't read when its turn ends soon after.</summary>
    internal static readonly TimeSpan HushFor = TimeSpan.FromSeconds(30);

    private SpeechSynthesizer? _synthesizer;
    private MediaPlayer? _player;
    private MediaSource? _source;
    private SpeechSynthesisStream? _stream;
    /// <summary>Counts what was asked to be read. A player reports its end (or failure) later, after the next reply may
    /// have started; only the current one's end means quiet.</summary>
    private int _utterance;
    /// <summary>Chats whose turn the person stopped, and when.</summary>
    private readonly Dictionary<string, DateTimeOffset> _hushed = new(StringComparer.Ordinal);

    private SpeechReader() { }

    /// <summary>The reply being read, null when quiet.</summary>
    public MessageEntryVM? Speaking { get; private set; }

    public bool IsSpeaking => Speaking is not null;

    /// <summary>Reading started or stopped (on the UI thread).</summary>
    public event Action? Changed;

    /// <summary>Reading couldn't start: no voice, or Windows refused.</summary>
    public event Action<VoiceProblem>? Failed;

    /// <summary>1 is Windows' normal pace (Settings › General › Voice › Reading speed).</summary>
    public double Rate { get; set; } = 1.0;

    /// <summary>Read <paramref name="reply"/> aloud, replacing anything being read.</summary>
    public async void Speak(MessageEntryVM reply)
    {
        var text = SpeechText.Plain(reply.Text);
        Stop();
        // A voice reading while voice input listens would be heard as speech.
        if (text.Length == 0 || VoiceInput.Shared.IsActive) return;
        var utterance = ++_utterance;
        var dispatcher = Dispatcher.CurrentDispatcher;
        Speaking = reply;
        Changed?.Invoke();
        try
        {
            _synthesizer ??= new SpeechSynthesizer();
            _synthesizer.Options.SpeakingRate = Math.Clamp(Rate, 0.5, 2.0);
            var stream = await _synthesizer.SynthesizeTextToStreamAsync(text);
            if (utterance != _utterance)
            {
                stream.Dispose();
                return;
            }
            // A player per reply: its events say which reply ended, so a late one can't end the next.
            var player = new MediaPlayer { AudioCategory = MediaPlayerAudioCategory.Speech, PlaybackRate = 1.0 };
            player.MediaEnded += (_, _) => dispatcher.BeginInvoke(() => Ended(utterance));
            player.MediaFailed += (_, _) => dispatcher.BeginInvoke(() => Ended(utterance));
            var source = MediaSource.CreateFromStream(stream, stream.ContentType);
            player.Source = source;
            _player = player;
            _source = source;
            _stream = stream;
            player.Play();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (utterance != _utterance) return;
            Ended(utterance);
            Failed?.Invoke(HasVoices() ? new VoiceProblem("Couldn't read the reply aloud: " + ex.Message) : VoiceProblems.NoVoice);
        }
    }

    private static bool HasVoices()
    {
        try
        {
            return SpeechSynthesizer.AllVoices.Count > 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    /// <summary>Read it, or stop if it's the one being read.</summary>
    public void Toggle(MessageEntryVM reply)
    {
        if (ReferenceEquals(Speaking, reply)) Stop();
        else Speak(reply);
    }

    public void Stop()
    {
        _utterance++;
        if (_player is { } player)
        {
            _player = null;
            try
            {
                player.Pause();
                player.Dispose();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }
        // The source holds the media pipeline until it is closed, not until the player is.
        _source?.Dispose();
        _source = null;
        _stream?.Dispose();
        _stream = null;
        if (Speaking is null) return;
        Speaking = null;
        Changed?.Invoke();
    }

    /// <summary>Stop (the Stop button, Ctrl+.): quiet now, and don't read out the reply that stopping cuts short.</summary>
    public void Stop(string? hushing)
    {
        Stop();
        if (hushing is not null) _hushed[hushing] = DateTimeOffset.UtcNow;
    }

    /// <summary>A turn in the chat on screen ended: with "Read replies aloud" on, read its last answer.</summary>
    public void TurnEnded(SessionVM session, bool readReplies)
    {
        DateTimeOffset? hushedAt = _hushed.Remove(session.Id, out var at) ? at : null;
        if (ReplyToRead(session, readReplies, hushedAt, DateTimeOffset.UtcNow) is { } reply) Speak(reply);
    }

    /// <summary>The reply a finished turn reads out: the chat's last message, when it is a reply with words in it — not a
    /// notice ("Stopped.") or an error, and not one the person just stopped.</summary>
    internal static MessageEntryVM? ReplyToRead(SessionVM session, bool readReplies, DateTimeOffset? hushedAt, DateTimeOffset now)
    {
        if (!readReplies || (hushedAt is { } at && now - at < HushFor)) return null;
        return session.Entries.OfType<MessageEntryVM>().LastOrDefault() is { IsAssistant: true } reply && reply.Text.Trim().Length > 0
            ? reply
            : null;
    }

    private void Ended(int utterance)
    {
        if (utterance != _utterance) return;
        Stop();
    }
}
