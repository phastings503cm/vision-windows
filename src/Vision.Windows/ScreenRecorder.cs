using System.Diagnostics;
using Vision.Core;

namespace Vision.Windows;

// MARK: - Recording a window or a part of the screen
//
// The same capture the screenshot tool makes, over and over: one window by itself with PrintWindow (also when another window covers it,
// so a clip of a game shows the game and nothing else of the desktop), or a part of the screen with BitBlt, up to thirty times a
// second on a thread of its own. Each frame is shrunk to the clip's size (ClipSize) and handed to the encoder (ClipWriter); a frame
// that is the same as the one before isn't, so a clip of something that stands still is one long frame. Nothing needs a permission from
// Windows. (Vision for macOS records with ScreenCaptureKit: ScreenRecorder.swift, 0.26.)

internal sealed class ScreenRecorder : IDisposable
{
    private readonly ClipWriter _writer;
    private readonly Func<Capture?> _capture;
    private readonly string _what;
    private readonly Thread _thread;
    private readonly Stopwatch _clock = new();
    private readonly ManualResetEventSlim _first = new(false);
    private volatile bool _stop;
    private volatile string? _ended;
    private byte[]? _previous;

    private ScreenRecorder(ClipWriter writer, Func<Capture?> capture, string what)
    {
        _writer = writer;
        _capture = capture;
        _what = what;
        _thread = new Thread(Loop) { IsBackground = true, Name = "record_video" };
        _thread.SetApartmentState(ApartmentState.MTA);
    }

    /// <summary>Why the recording ended by itself (the window closed or was minimized). Null while it runs.</summary>
    public string? EndedEarly => _ended;

    /// <summary>How long it has recorded.</summary>
    public TimeSpan Elapsed => _clock.Elapsed;

    /// <summary>Start recording one window (<paramref name="window"/>) or a part of the screen (<paramref name="area"/>) into
    /// <paramref name="file"/>, and wait for the first picture. Throws <see cref="ClipException"/> when nothing comes.</summary>
    public static async Task<ScreenRecorder> StartAsync(WindowInfo? window, ScreenRect area, string file, CancellationToken cancellationToken)
    {
        Func<Capture?> capture = window is { } hit ? () => ScreenCapture.Window(hit, out _) : () => ScreenCapture.Screen(area);
        var first = await Task.Run(capture, cancellationToken).ConfigureAwait(false)
                    ?? throw new ClipException(window is null
                        ? "nothing came from that part of the screen (is the PC locked, or a UAC prompt up?)"
                        : "nothing came from that window (is it minimized, or did it close?)");
        var (width, height) = ClipSize.Fitted(first.Width, first.Height);
        var writer = new ClipWriter(file, width, height);
        var recorder = new ScreenRecorder(writer, capture, window?.Label ?? "that part of the screen");
        recorder._clock.Start();
        recorder._thread.Start();
        try
        {
            await Task.Run(() => recorder._first.Wait(TimeSpan.FromSeconds(5), cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            recorder.Abandon();
            throw;
        }
        if (writer.Frames == 0)
        {
            var why = recorder.EndedEarly;
            recorder.Abandon();
            throw new ClipException(why ?? "nothing came from that window (is it minimized, or did it close?)");
        }
        return recorder;
    }

    private void Loop()
    {
        var frame = TimeSpan.FromSeconds(1.0 / ClipWriter.FramesPerSecond);
        var misses = 0;
        try
        {
            while (!_stop)
            {
                var began = _clock.Elapsed;
                var capture = _capture();
                if (capture is null)
                {
                    // A frame now and then can fail (the window redrawing); one that never comes back closed or was minimized.
                    if (++misses >= 15)
                    {
                        _ended = $"the recording ended by itself ({_what} closed or was minimized)";
                        break;
                    }
                }
                else
                {
                    misses = 0;
                    var pixels = ClipPixels.Scale(capture.Pixels, capture.Width, capture.Height, _writer.Width, _writer.Height);
                    if (_previous is null || !pixels.AsSpan().SequenceEqual(_previous))
                    {
                        if (_writer.Add(pixels, began)) _previous = pixels;
                    }
                    _first.Set();
                }
                var wait = frame - (_clock.Elapsed - began);
                if (wait > TimeSpan.Zero) Thread.Sleep(wait);
            }
        }
        catch (Exception ex)
        {
            // (A thread of its own: anything it let out would end the app. The clip ends here, with what it has.)
            _ended = $"the recording ended by itself ({ex.Message})";
        }
        finally
        {
            _first.Set();
        }
    }

    /// <summary>Stop recording and close the file: the last frame lasts until now (or until it ended by itself).</summary>
    public void Finish()
    {
        var end = _clock.Elapsed;
        var early = _ended is not null;
        _stop = true;
        _thread.Join(TimeSpan.FromSeconds(5));
        _writer.Finish(early ? null : end);
    }

    /// <summary>Stop recording and keep nothing.</summary>
    public void Abandon()
    {
        _stop = true;
        if (_thread.IsAlive) _thread.Join(TimeSpan.FromSeconds(5));
        _writer.Cancel();
    }

    /// <summary>Stop recording; a recording that wasn't finished keeps nothing (its file goes, and Media Foundation is let go of). (The
    /// event the thread signals is left to the collector, which is safe whenever it ends.)</summary>
    public void Dispose() => Abandon();
}
