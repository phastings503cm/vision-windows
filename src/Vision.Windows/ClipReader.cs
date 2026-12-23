using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vision.Core;

namespace Vision.Windows;

// MARK: - Reading a clip back
//
// A clip's length and size, and its frames at given moments, decoded with Media Foundation's source reader: the frames the model gets of
// a recording (in one picture, ClipFrames.Sheet), the first frame a card shows before it is played, and the same for a video the work
// made. Frames come out as NV12 from the decoder and are turned into BGRA here (or, from a decoder that won't give NV12, as RGB32 through
// Media Foundation's own converter). A GIF is read with WPF's decoder. Blocking work: never on the UI thread.

public static class ClipReader
{
    /// <summary>The length and size of a video file, or why it can't be shown.</summary>
    public static (ClipInfo? Info, string? Problem) Info(string file)
    {
        var name = Path.GetFileName(file);
        if (!File.Exists(file)) return (null, $"there is no file {file}");
        using var mf = Mf.Start();
        if (mf is null) return (null, ClipWriter.NoMediaFoundation);
        IMFSourceReader? reader = null;
        try
        {
            reader = Open(file);
            var (_, _, _, width, height, _) = Choose(reader);
            var hr = reader.GetPresentationAttribute(Mf.MediaSource, Mf.Duration, out var duration);
            var seconds = hr >= 0 ? duration.Value / (double)TimeSpan.TicksPerSecond : 0;
            if (seconds <= 0 || width < 1 || height < 1) return (null, $"{name} is empty");
            return (new ClipInfo(seconds, width, height), null);
        }
        catch (Exception ex) when (ex is MediaFoundationException or COMException or InvalidCastException)
        {
            return (null, $"{name} can't be read as a video: {ex.Message}");
        }
        finally
        {
            Mf.Release(reader);
        }
    }

    /// <summary>The frames at these times, as far as they can be read, at most <paramref name="maxEdge"/> pixels on the long side.</summary>
    public static IReadOnlyList<ClipFrame> Frames(string file, IReadOnlyList<double> times, int maxEdge, CancellationToken cancellationToken = default)
    {
        var found = new List<ClipFrame>();
        if (!File.Exists(file)) return found;
        using var mf = Mf.Start();
        if (mf is null) return found;
        IMFSourceReader? reader = null;
        try
        {
            reader = Open(file);
            var layout = Choose(reader);
            foreach (var time in times)
            {
                if (cancellationToken.IsCancellationRequested) break;
                if (FrameAt(reader, ref layout, time) is { } frame) found.Add(Shrunk(frame with { At = time }, maxEdge));
            }
        }
        catch (Exception ex) when (ex is MediaFoundationException or COMException or InvalidCastException)
        {
            // What was read so far counts.
        }
        finally
        {
            Mf.Release(reader);
        }
        return found;
    }

    /// <summary>The first frame and the length, for a card; null when the file is gone or can't be played.</summary>
    public static (ClipFrame Frame, ClipInfo Info)? Poster(string file, int maxEdge)
    {
        if (Info(file).Info is not { } info) return null;
        return Frames(file, [0], maxEdge) is [var first, ..] ? (first, info) : null;
    }

    /// <summary>A frame as a picture WPF can show (frozen, so any thread may hand it on).</summary>
    public static BitmapSource Bitmap(ClipFrame frame)
    {
        var bitmap = BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Bgr32, null, frame.Pixels, frame.Width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>A frame as a JPEG, for the model.</summary>
    public static byte[] Jpeg(ClipFrame frame) => ImagePipeline.Encode(Bitmap(frame), jpeg: true);

    private static IMFSourceReader Open(string file)
    {
        IMFAttributes? attributes = null;
        try
        {
            Mf.Check(Mf.MFCreateAttributes(out attributes, 1), "Setting up the video reader");
            // (Only used when the decoder won't hand out NV12: Media Foundation's own converter to RGB32.)
            attributes.SetUINT32(Mf.EnableVideoProcessing, 1);
            Mf.Check(Mf.MFCreateSourceReaderFromURL(file, attributes, out var reader), "Opening the video");
            return reader;
        }
        finally
        {
            Mf.Release(attributes);
        }
    }

    /// <summary>How the decoded frames are laid out: NV12 or RGB32, the plane's stride and height, the picture's own size.</summary>
    private sealed record Layout(bool Nv12, int Stride, int PlaneHeight, int Width, int Height, bool BottomUp);

    private static Layout Choose(IMFSourceReader reader)
    {
        reader.SetStreamSelection(0xFFFF_FFFE, false); // MF_SOURCE_READER_ALL_STREAMS
        Mf.Check(reader.SetStreamSelection(Mf.FirstVideoStream, true), "Finding the picture in the video");
        foreach (var (subtype, nv12) in new[] { (Mf.Nv12, true), (Mf.Rgb32, false) })
        {
            IMFMediaType? wanted = null;
            try
            {
                Mf.Check(Mf.MFCreateMediaType(out wanted), "Describing the frames");
                wanted.SetGUID(Mf.MajorType, Mf.Video);
                wanted.SetGUID(Mf.Subtype, subtype);
                if (reader.SetCurrentMediaType(Mf.FirstVideoStream, IntPtr.Zero, wanted) < 0) continue;
                return Current(reader, nv12);
            }
            finally
            {
                Mf.Release(wanted);
            }
        }
        throw new MediaFoundationException("Decoding the video", unchecked((int)0xC00D36B4)); // MF_E_INVALIDMEDIATYPE
    }

    private static Layout Current(IMFSourceReader reader, bool nv12)
    {
        IMFMediaType? type = null;
        try
        {
            Mf.Check(reader.GetCurrentMediaType(Mf.FirstVideoStream, out type), "Reading the video's frame size");
            Mf.Check(type.GetUINT64(Mf.FrameSize, out var size), "Reading the video's frame size");
            var (planeWidth, planeHeight) = Mf.Split(size);
            int width = (int)planeWidth, height = (int)planeHeight;
            // The picture inside the decoder's frame (which may be padded to a multiple of 16).
            var aperture = new byte[16];
            if (type.GetBlob(Mf.MinimumDisplayAperture, aperture, 16, out var written) >= 0 && written >= 16)
            {
                var w = BitConverter.ToInt32(aperture, 8);
                var h = BitConverter.ToInt32(aperture, 12);
                if (w > 0 && h > 0 && w <= width && h <= height) (width, height) = (w, h);
            }
            var stride = nv12 ? (int)planeWidth : (int)planeWidth * 4;
            var bottomUp = false;
            if (type.GetUINT32(Mf.DefaultStride, out var given) >= 0)
            {
                var signed = unchecked((int)given);
                bottomUp = signed < 0;
                if (Math.Abs(signed) >= (nv12 ? width : width * 4)) stride = Math.Abs(signed);
            }
            return new Layout(nv12, stride, (int)planeHeight, width, height, bottomUp);
        }
        finally
        {
            Mf.Release(type);
        }
    }

    /// <summary>The frame on screen at <paramref name="seconds"/>: the last one that starts at or before it (or the first there is).</summary>
    private static ClipFrame? FrameAt(IMFSourceReader reader, ref Layout layout, double seconds)
    {
        var target = (long)(Math.Max(0, seconds) * TimeSpan.TicksPerSecond);
        Mf.Check(reader.SetCurrentPosition(Guid.Empty, PropVariant.Int64(target)), "Finding a moment in the video");
        ClipFrame? best = null;
        for (var tries = 0; tries < 600; tries++)
        {
            var hr = reader.ReadSample(Mf.FirstVideoStream, 0, out _, out var flags, out var time, out var sample);
            if (hr < 0) break;
            try
            {
                if ((flags & Mf.CurrentMediaTypeChanged) != 0) layout = Current(reader, layout.Nv12);
                if (sample is not null)
                {
                    // (A seek lands on the key frame before the moment: the frames up to it are read through.)
                    if (best is not null && time > target) break;
                    best = Decode(sample, layout);
                    if (time >= target) break;
                }
                if ((flags & Mf.EndOfStream) != 0) break;
            }
            finally
            {
                Mf.Release(sample);
            }
        }
        return best;
    }

    private static ClipFrame? Decode(IMFSample sample, Layout layout)
    {
        IMFMediaBuffer? buffer = null;
        try
        {
            if (sample.ConvertToContiguousBuffer(out buffer) < 0) return null;
            if (buffer.Lock(out var pointer, out _, out var length) < 0) return null;
            try
            {
                var bytes = new byte[length];
                Marshal.Copy(pointer, bytes, 0, (int)length);
                if (layout.Nv12)
                {
                    if (bytes.Length < layout.Stride * layout.PlaneHeight * 3 / 2) return null;
                    return new ClipFrame(0, layout.Width, layout.Height, ClipPixels.FromNv12(bytes, layout.Stride, layout.PlaneHeight, layout.Width, layout.Height));
                }
                var pixels = new byte[layout.Width * layout.Height * 4];
                for (var y = 0; y < layout.Height; y++)
                {
                    var from = (layout.BottomUp ? layout.PlaneHeight - 1 - y : y) * layout.Stride;
                    if (from + layout.Width * 4 > bytes.Length) return null;
                    Buffer.BlockCopy(bytes, from, pixels, y * layout.Width * 4, layout.Width * 4);
                }
                for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
                return new ClipFrame(0, layout.Width, layout.Height, pixels);
            }
            finally
            {
                buffer.Unlock();
            }
        }
        finally
        {
            Mf.Release(buffer);
        }
    }

    private static ClipFrame Shrunk(ClipFrame frame, int maxEdge)
    {
        var (width, height) = ImagePipeline.Fit(frame.Width, frame.Height, maxEdge);
        return width == frame.Width && height == frame.Height
            ? frame
            : frame with { Width = width, Height = height, Pixels = ClipPixels.Scale(frame.Pixels, frame.Width, frame.Height, width, height) };
    }

    // MARK: A GIF

    /// <summary>The frames of an animated GIF (evenly picked, <paramref name="count"/> at most) and its length. Null when it isn't one,
    /// or has only one picture.</summary>
    public static (ClipInfo Info, IReadOnlyList<ClipFrame> Frames)? Gif(byte[] data, int? count = null)
    {
        try
        {
            using var stream = new MemoryStream(data, writable: false);
            var decoder = new GifBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count <= 1) return null;
            var starts = new List<double>();
            var length = 0.0;
            foreach (var frame in decoder.Frames)
            {
                starts.Add(length);
                double? delay = null;
                if (frame.Metadata is BitmapMetadata metadata && metadata.GetQuery("/grctlext/Delay") is ushort hundredths) delay = hundredths / 100.0;
                length += ClipFrames.GifDelay(delay);
            }
            var times = ClipFrames.Times(length, count ?? ClipFrames.FrameCount(length));
            var frames = new List<ClipFrame>();
            foreach (var index in ClipFrames.PicturesAt(starts, times))
            {
                var picture = new FormatConvertedBitmap(decoder.Frames[index], PixelFormats.Bgra32, null, 0);
                var pixels = new byte[picture.PixelWidth * picture.PixelHeight * 4];
                picture.CopyPixels(pixels, picture.PixelWidth * 4, 0);
                frames.Add(new ClipFrame(starts[index], picture.PixelWidth, picture.PixelHeight, pixels));
            }
            if (frames.Count == 0) return null;
            return (new ClipInfo(length, frames[0].Width, frames[0].Height), frames);
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or ArgumentException or IOException
                                       or InvalidOperationException or COMException or OverflowException)
        {
            return null;
        }
    }
}
