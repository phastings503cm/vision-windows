using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace Vision.App.Views;

/// <summary>A GIF that plays, round and round, for the clip popup (Vision for macOS 0.26: a GIF the work made plays in the popup, as a
/// clip does). Each picture of the GIF is put together with what it leaves of the one before (a GIF often stores only what changed), at
/// the time the GIF says, as frozen bitmaps an animation steps through.</summary>
internal static class GifPlayer
{
    /// <summary>The pictures of a GIF as shown, and how long each stays; null when it isn't one with more than one picture. Reads the
    /// file; safe off the UI thread (the bitmaps are frozen).</summary>
    public static (IReadOnlyList<BitmapSource> Frames, IReadOnlyList<TimeSpan> Delays)? Read(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var decoder = new GifBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count <= 1) return null;
            var (width, height) = Size(decoder);
            var canvas = new byte[width * height * 4];
            var frames = new List<BitmapSource>();
            var delays = new List<TimeSpan>();
            foreach (var frame in decoder.Frames)
            {
                var metadata = frame.Metadata as BitmapMetadata;
                var left = Number(metadata, "/imgdesc/Left");
                var top = Number(metadata, "/imgdesc/Top");
                var disposal = Number(metadata, "/grctlext/Disposal");
                var hundredths = Number(metadata, "/grctlext/Delay");
                var before = disposal == 3 ? (byte[])canvas.Clone() : null;
                var part = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
                var pixels = new byte[part.PixelWidth * part.PixelHeight * 4];
                part.CopyPixels(pixels, part.PixelWidth * 4, 0);
                Paint(canvas, width, height, pixels, part.PixelWidth, part.PixelHeight, left, top, clear: false);
                var shown = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, (byte[])canvas.Clone(), width * 4);
                shown.Freeze();
                frames.Add(shown);
                // (As browsers do: a delay under two hundredths is a tenth of a second.)
                delays.Add(TimeSpan.FromMilliseconds(hundredths < 2 ? 100 : hundredths * 10));
                // What the next picture starts from.
                if (disposal == 2) Paint(canvas, width, height, pixels, part.PixelWidth, part.PixelHeight, left, top, clear: true);
                else if (before is not null) canvas = before;
            }
            return (frames, delays);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException
                                       or FileFormatException or InvalidOperationException or OverflowException
                                       or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    /// <summary>An image that steps through <paramref name="frames"/> for ever.</summary>
    public static Image Playing(IReadOnlyList<BitmapSource> frames, IReadOnlyList<TimeSpan> delays)
    {
        var image = new Image { Stretch = Stretch.Uniform, Source = frames[0] };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        var animation = new ObjectAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
        var at = TimeSpan.Zero;
        for (var i = 0; i < frames.Count; i++)
        {
            animation.KeyFrames.Add(new DiscreteObjectKeyFrame(frames[i], KeyTime.FromTimeSpan(at)));
            at += delays[i];
        }
        animation.Duration = new Duration(at);
        image.BeginAnimation(Image.SourceProperty, animation);
        return image;
    }

    /// <summary>The whole picture's size: the logical screen the GIF says, else its largest picture.</summary>
    private static (int Width, int Height) Size(GifBitmapDecoder decoder)
    {
        if (decoder.Metadata is { } metadata)
        {
            var width = Number(metadata, "/logscrdesc/Width");
            var height = Number(metadata, "/logscrdesc/Height");
            if (width > 0 && height > 0) return (width, height);
        }
        return (decoder.Frames.Max(f => f.PixelWidth), decoder.Frames.Max(f => f.PixelHeight));
    }

    private static int Number(BitmapMetadata? metadata, string query)
    {
        try
        {
            return metadata?.GetQuery(query) switch
            {
                ushort value => value,
                byte value => value,
                int value => value,
                _ => 0,
            };
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException or InvalidOperationException)
        {
            return 0;
        }
    }

    /// <summary>Lay a picture on the canvas at its place (what it leaves see-through shows what was there), or clear its place.</summary>
    private static void Paint(byte[] canvas, int width, int height, byte[] pixels, int partWidth, int partHeight, int left, int top, bool clear)
    {
        for (var row = 0; row < partHeight; row++)
        {
            var y = top + row;
            if (y < 0 || y >= height) continue;
            for (var column = 0; column < partWidth; column++)
            {
                var x = left + column;
                if (x < 0 || x >= width) continue;
                var from = (row * partWidth + column) * 4;
                var to = (y * width + x) * 4;
                if (clear)
                {
                    canvas[to] = canvas[to + 1] = canvas[to + 2] = canvas[to + 3] = 0;
                }
                else if (pixels[from + 3] != 0)
                {
                    canvas[to] = pixels[from];
                    canvas[to + 1] = pixels[from + 1];
                    canvas[to + 2] = pixels[from + 2];
                    canvas[to + 3] = pixels[from + 3];
                }
            }
        }
    }
}
