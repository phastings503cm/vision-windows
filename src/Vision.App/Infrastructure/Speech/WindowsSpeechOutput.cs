using System.IO;
using System.Windows.Threading;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.SpeechSynthesis;
using Windows.Storage.Streams;

namespace Vision.App.Infrastructure.Speech;

// MARK: - Speech out of the speakers
//
// A reply read with a Windows voice: Windows.Media.SpeechSynthesis makes the audio off the UI thread (the voice chosen in
// Settings › Time & language › Speech, at the reading pace), and a Windows.Media.Playback.MediaPlayer plays it. ElevenLabs'
// MP3 plays through the same kind of player. Each sound gets a number; a player's end (or failure) comes back with its
// number, so a late end of something replaced can't end what replaced it. No extra package: both are in Windows.

/// <summary>Where read-aloud's sound goes.</summary>
public interface ISpeechOutput : IDisposable
{
    /// <summary>Speak <paramref name="text"/> with the Windows voice at <paramref name="pace"/> (1 = normal); its number.</summary>
    int Speak(string text, double pace);

    /// <summary>Play recorded audio (MP3) at <paramref name="speed"/>; its number.</summary>
    int Play(byte[] audio, double speed);

    /// <summary>Stop whatever is playing or being made.</summary>
    void StopAll();

    /// <summary>Whether something is being made or played.</summary>
    bool IsBusy { get; }

    /// <summary>A sound ended (failure null) or couldn't be made or played (failure says why). On the UI thread.</summary>
    event Action<int, string?>? Finished;
}

public sealed class WindowsSpeechOutput(Dispatcher dispatcher) : ISpeechOutput
{
    private int _number;
    private int _playing;
    private MediaPlayer? _player;
    private MediaSource? _source;
    private IRandomAccessStream? _stream;

    public event Action<int, string?>? Finished;

    public bool IsBusy => _playing != 0;

    public int Speak(string text, double pace)
    {
        var number = Begin();
        _ = SpeakAsync(number, text, pace);
        return number;
    }

    private async Task SpeakAsync(int number, string text, double pace)
    {
        try
        {
            var stream = await Task.Run(async () =>
            {
                using var synthesizer = new SpeechSynthesizer();
                synthesizer.Options.SpeakingRate = Math.Clamp(pace, 0.5, 2.0);
                return await synthesizer.SynthesizeTextToStreamAsync(text);
            });
            if (number != _playing)
            {
                stream.Dispose();
                return;
            }
            Start(number, stream, stream.ContentType, 1.0);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (number != _playing) return;
            _playing = 0;
            Finished?.Invoke(number, HasVoices() ? error.Message : "Windows has no voice to read with. Add one in Settings › Time & language › Speech.");
        }
    }

    public int Play(byte[] audio, double speed)
    {
        var number = Begin();
        try
        {
            Start(number, new MemoryStream(audio, writable: false).AsRandomAccessStream(), "audio/mpeg", speed);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _playing = 0;
            var failure = error.Message;
            dispatcher.BeginInvoke(() => Finished?.Invoke(number, failure));
        }
        return number;
    }

    /// <summary>A new number, and nothing else playing.</summary>
    private int Begin()
    {
        Release();
        var number = ++_number;
        _playing = number;
        return number;
    }

    /// <summary>Play <paramref name="stream"/> in a player of its own: its events say which sound ended.</summary>
    private void Start(int number, IRandomAccessStream stream, string contentType, double speed)
    {
        var player = new MediaPlayer { AudioCategory = MediaPlayerAudioCategory.Speech };
        player.MediaEnded += (_, _) => dispatcher.BeginInvoke(() => Ended(number, null));
        player.MediaFailed += (_, args) =>
        {
            var failure = string.IsNullOrWhiteSpace(args.ErrorMessage) ? args.Error.ToString() : args.ErrorMessage;
            dispatcher.BeginInvoke(() => Ended(number, failure));
        };
        // The speed holds once the media is open (opening sets it back to normal).
        player.MediaOpened += (sender, _) =>
        {
            try
            {
                sender.PlaybackSession.PlaybackRate = speed;
            }
            catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                // At normal speed, then.
            }
        };
        var source = MediaSource.CreateFromStream(stream, contentType);
        player.Source = source;
        _player = player;
        _source = source;
        _stream = stream;
        player.Play();
    }

    private void Ended(int number, string? failure)
    {
        if (number != _playing) return;
        _playing = 0;
        Release();
        Finished?.Invoke(number, failure);
    }

    public void StopAll()
    {
        var stopped = _playing;
        _playing = 0;
        Release();
        if (stopped != 0) Finished?.Invoke(stopped, null);
    }

    private void Release()
    {
        var (player, source, stream) = (_player, _source, _stream);
        (_player, _source, _stream) = (null, null, null);
        try
        {
            player?.Pause();
            player?.Dispose();
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException or ObjectDisposedException)
        {
            // Going anyway.
        }
        // The source holds the media pipeline until it is closed, not until the player is.
        source?.Dispose();
        stream?.Dispose();
    }

    private static bool HasVoices()
    {
        try
        {
            return SpeechSynthesizer.AllVoices.Count > 0;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _playing = 0;
        Release();
    }
}
