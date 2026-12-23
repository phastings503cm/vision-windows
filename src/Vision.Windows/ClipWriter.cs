using System.IO;
using System.Runtime.InteropServices;
using Vision.Core;

namespace Vision.Windows;

// MARK: - Writing a clip
//
// Frames in, an H.264 .mp4 out: at most 1280 pixels on the long side (ClipSize), no sound, small enough to keep every one. Media
// Foundation's sink writer does the encoding (Windows' own H.264 encoder, in hardware where the PC has one). Frames come as 32-bit BGRA
// rows, top-down, and are turned into NV12 here, which every H.264 encoder takes. What feeds it sends a frame only when something
// changed, so a frame is written when the next one comes, lasting until then; the last one lasts until the recording ends. The same
// shape as Vision for macOS's ClipWriter.swift (0.26).

/// <summary>A clip that couldn't be made or read, with what to do about it.</summary>
public sealed class ClipException(string message) : Exception(message);

internal sealed class ClipWriter : IDisposable
{
    public const int FramesPerSecond = 30;
    /// <summary>Plenty for a window at this size, and about half a megabyte a second at most.</summary>
    public const int BitRate = 4_000_000;

    private readonly string _file;
    private readonly MfScope _mf;
    private readonly Lock _lock = new();
    private IMFSinkWriter? _writer;
    private readonly uint _stream;
    private readonly byte[] _nv12;
    /// <summary>The newest frame, not written yet, and when it was (from the clip's zero, in 100 ns units).</summary>
    private byte[]? _pending;
    private long _pendingAt;
    private long? _began;
    private int _written;
    private bool _closed;

    public int Width { get; }
    public int Height { get; }

    /// <summary>A writer for frames of <paramref name="width"/> × <paramref name="height"/> (even numbers) into <paramref name="file"/>.
    /// Throws <see cref="ClipException"/> when this PC can't write H.264.</summary>
    public ClipWriter(string file, int width, int height)
    {
        _file = file;
        Width = width;
        Height = height;
        _nv12 = new byte[width * height * 3 / 2];
        _mf = Mf.Start() ?? throw new ClipException(NoMediaFoundation);
        IMFAttributes? attributes = null;
        IMFMediaType? output = null, input = null;
        try
        {
            Mf.Check(Mf.MFCreateAttributes(out attributes, 2), "Setting up the video writer");
            attributes.SetUINT32(Mf.EnableHardwareTransforms, 1);
            attributes.SetUINT32(Mf.DisableThrottling, 1);
            Mf.Check(Mf.MFCreateSinkWriterFromURL(file, IntPtr.Zero, attributes, out var writer), "Starting a video file");
            _writer = writer;
            Mf.Check(Mf.MFCreateMediaType(out output), "Describing the video");
            output.SetGUID(Mf.MajorType, Mf.Video);
            output.SetGUID(Mf.Subtype, Mf.H264);
            output.SetUINT32(Mf.AverageBitRate, BitRate);
            output.SetUINT32(Mf.InterlaceMode, Mf.VideoInterlaceProgressive);
            output.SetUINT32(Mf.Mpeg2Profile, Mf.H264ProfileMain);
            output.SetUINT64(Mf.FrameSize, Mf.Pair((uint)width, (uint)height));
            output.SetUINT64(Mf.FrameRate, Mf.Pair(FramesPerSecond, 1));
            output.SetUINT64(Mf.PixelAspectRatio, Mf.Pair(1, 1));
            Mf.Check(writer.AddStream(output, out _stream), $"Setting up H.264 at {width}×{height}");
            Mf.Check(Mf.MFCreateMediaType(out input), "Describing the frames");
            input.SetGUID(Mf.MajorType, Mf.Video);
            input.SetGUID(Mf.Subtype, Mf.Nv12);
            input.SetUINT32(Mf.InterlaceMode, Mf.VideoInterlaceProgressive);
            input.SetUINT64(Mf.FrameSize, Mf.Pair((uint)width, (uint)height));
            input.SetUINT64(Mf.FrameRate, Mf.Pair(FramesPerSecond, 1));
            input.SetUINT64(Mf.PixelAspectRatio, Mf.Pair(1, 1));
            Mf.Check(writer.SetInputMediaType(_stream, input, null), "Handing frames to the H.264 encoder");
            Mf.Check(writer.BeginWriting(), "Starting to write the video");
        }
        catch (Exception ex) when (ex is MediaFoundationException or COMException or InvalidCastException)
        {
            Abandon();
            throw new ClipException($"this PC can't write H.264 video at {width}×{height} ({ex.Message})");
        }
        finally
        {
            Mf.Release(attributes);
            Mf.Release(output);
            Mf.Release(input);
        }
    }

    public const string NoMediaFoundation =
        "this PC has no Media Foundation, which records and plays video (Windows N editions get it with the Media Feature Pack: Settings › Apps › Optional features)";

    /// <summary>How many frames are in the clip so far.</summary>
    public int Frames
    {
        get
        {
            lock (_lock) return _written + (_pending is null ? 0 : 1);
        }
    }

    /// <summary>Add a frame (BGRA, top-down, Width × Height) taken at <paramref name="at"/> (on any clock, the same one throughout).
    /// Returns whether it is in the clip: one that came out of order isn't.</summary>
    public bool Add(byte[] bgra, TimeSpan at)
    {
        lock (_lock)
        {
            if (_closed || _writer is null || bgra.Length < Width * Height * 4) return false;
            var ticks = at.Ticks;
            _began ??= ticks;
            var time = ticks - _began.Value;
            if (_pending is not null && time <= _pendingAt) return false;
            if (_pending is not null && !WriteLocked(_pending, _pendingAt, time - _pendingAt)) return false;
            _pending = bgra;
            _pendingAt = time;
            return true;
        }
    }

    /// <summary>Close the file. <paramref name="end"/> (on the frames' clock) is when the recording stopped: the last frame is held
    /// until then. Throws <see cref="ClipException"/> when there was nothing to write or the file couldn't be finished.</summary>
    public void Finish(TimeSpan? end = null)
    {
        lock (_lock)
        {
            if (_closed) return;
            _closed = true;
            try
            {
                if (_pending is null || _writer is null) throw new ClipException("there was no picture to record");
                var frame = TimeSpan.TicksPerSecond / FramesPerSecond;
                var last = Math.Max(frame, end is { } stop && _began is { } began ? stop.Ticks - began - _pendingAt : frame);
                if (!WriteLocked(_pending, _pendingAt, last)) throw new ClipException("the video couldn't be written");
                _pending = null;
                Mf.Check(_writer.DoFinalize(), "Finishing the video");
            }
            catch (Exception ex) when (ex is MediaFoundationException or COMException)
            {
                Abandon();
                throw new ClipException($"the video couldn't be finished ({ex.Message})");
            }
            catch (ClipException)
            {
                Abandon();
                throw;
            }
            Mf.Release(_writer);
            _writer = null;
            _mf.Dispose();
        }
    }

    /// <summary>Give up on the clip and remove what there is of it.</summary>
    public void Cancel()
    {
        lock (_lock)
        {
            if (_closed && _writer is null) return;
            _closed = true;
            Abandon();
        }
    }

    public void Dispose() => Cancel();

    private void Abandon()
    {
        Mf.Release(_writer);
        _writer = null;
        _pending = null;
        _mf.Dispose();
        try
        {
            if (File.Exists(_file)) File.Delete(_file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private bool WriteLocked(byte[] bgra, long at, long duration)
    {
        IMFMediaBuffer? buffer = null;
        IMFSample? sample = null;
        try
        {
            ClipPixels.ToNv12(bgra, Width, Height, _nv12);
            Mf.Check(Mf.MFCreateMemoryBuffer((uint)_nv12.Length, out buffer), "Making room for a frame");
            Mf.Check(buffer.Lock(out var pointer, out _, out _), "Writing a frame");
            try
            {
                Marshal.Copy(_nv12, 0, pointer, _nv12.Length);
            }
            finally
            {
                buffer.Unlock();
            }
            buffer.SetCurrentLength((uint)_nv12.Length);
            Mf.Check(Mf.MFCreateSample(out sample), "Making a frame");
            sample.AddBuffer(buffer);
            sample.SetSampleTime(at);
            sample.SetSampleDuration(Math.Max(1, duration));
            Mf.Check(_writer!.WriteSample(_stream, sample), "Encoding a frame");
            _written++;
            return true;
        }
        catch (Exception ex) when (ex is MediaFoundationException or COMException)
        {
            return false;
        }
        finally
        {
            Mf.Release(sample);
            Mf.Release(buffer);
        }
    }
}

/// <summary>Turning pixels into what the encoder takes and back, and making them smaller.</summary>
internal static class ClipPixels
{
    /// <summary>BGRA (top-down) to NV12: the Y plane, then U and V interleaved at half the size either way. BT.601, video range.</summary>
    public static void ToNv12(byte[] bgra, int width, int height, byte[] nv12)
    {
        var uv = width * height;
        for (var y = 0; y < height; y++)
        {
            var row = y * width * 4;
            for (var x = 0; x < width; x++)
            {
                var i = row + x * 4;
                int b = bgra[i], g = bgra[i + 1], r = bgra[i + 2];
                nv12[y * width + x] = (byte)(((66 * r + 129 * g + 25 * b + 128) >> 8) + 16);
            }
        }
        for (var y = 0; y < height / 2; y++)
        {
            for (var x = 0; x < width / 2; x++)
            {
                int r = 0, g = 0, b = 0;
                for (var dy = 0; dy < 2; dy++)
                {
                    for (var dx = 0; dx < 2; dx++)
                    {
                        var i = ((y * 2 + dy) * width + x * 2 + dx) * 4;
                        b += bgra[i];
                        g += bgra[i + 1];
                        r += bgra[i + 2];
                    }
                }
                r /= 4;
                g /= 4;
                b /= 4;
                var at = uv + y * width + x * 2;
                nv12[at] = (byte)Math.Clamp(((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128, 0, 255);
                nv12[at + 1] = (byte)Math.Clamp(((112 * r - 94 * g - 18 * b + 128) >> 8) + 128, 0, 255);
            }
        }
    }

    /// <summary>NV12 (with the given stride and plane height) to BGRA, top-down, the part <paramref name="width"/> ×
    /// <paramref name="height"/> from the top left.</summary>
    public static byte[] FromNv12(ReadOnlySpan<byte> nv12, int stride, int planeHeight, int width, int height)
    {
        var bgra = new byte[width * height * 4];
        var uvStart = stride * planeHeight;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var c = nv12[y * stride + x] - 16;
                var uv = uvStart + y / 2 * stride + x / 2 * 2;
                var d = nv12[uv] - 128;
                var e = nv12[uv + 1] - 128;
                var i = (y * width + x) * 4;
                bgra[i] = Clip((298 * c + 516 * d + 128) >> 8);
                bgra[i + 1] = Clip((298 * c - 100 * d - 208 * e + 128) >> 8);
                bgra[i + 2] = Clip((298 * c + 409 * e + 128) >> 8);
                bgra[i + 3] = 255;
            }
        }
        return bgra;
    }

    private static byte Clip(int value) => (byte)Math.Clamp(value, 0, 255);

    /// <summary>BGRA pixels scaled to <paramref name="width"/> × <paramref name="height"/>, each target pixel the average of a few of the
    /// source's under it (good for shrinking a capture to the clip's size).</summary>
    public static byte[] Scale(byte[] source, int sourceWidth, int sourceHeight, int width, int height)
    {
        if (sourceWidth == width && sourceHeight == height) return source;
        var output = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            var sy0 = (int)((long)y * sourceHeight / height);
            var sy1 = Math.Max(sy0 + 1, (int)((long)(y + 1) * sourceHeight / height));
            for (var x = 0; x < width; x++)
            {
                var sx0 = (int)((long)x * sourceWidth / width);
                var sx1 = Math.Max(sx0 + 1, (int)((long)(x + 1) * sourceWidth / width));
                int b = 0, g = 0, r = 0, n = 0;
                for (var sy = sy0; sy < sy1 && sy < sourceHeight; sy += Math.Max(1, (sy1 - sy0) / 2))
                {
                    for (var sx = sx0; sx < sx1 && sx < sourceWidth; sx += Math.Max(1, (sx1 - sx0) / 2))
                    {
                        var i = (sy * sourceWidth + sx) * 4;
                        b += source[i];
                        g += source[i + 1];
                        r += source[i + 2];
                        n++;
                    }
                }
                var o = (y * width + x) * 4;
                output[o] = (byte)(b / n);
                output[o + 1] = (byte)(g / n);
                output[o + 2] = (byte)(r / n);
                output[o + 3] = 255;
            }
        }
        return output;
    }
}
