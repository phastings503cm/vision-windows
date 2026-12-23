using System.Globalization;

namespace Vision.Core;

// MARK: - A clip, as a model can look at it
//
// Models take pictures, not videos. So what a model gets of a clip is a few of its frames in order, in one picture (one, because a local
// model may take only a handful of pictures in a request), each with its number and time, and in words which of them differ. The words
// matter as much: "nothing moved between any two frames" is what a stuck game looks like, and a small model, or one without vision,
// reads that more surely than it compares six pictures. Plain pixels here (32-bit BGRA rows, top-down); decoding the video and encoding
// the JPEG are Windows' (Vision.Windows.ClipReader). The same layout and words as Vision for macOS (ClipFrames.swift, 0.26).

/// <summary>A clip's length and size (in pixels, the way it is shown).</summary>
public sealed record ClipInfo(double Seconds, int Width, int Height)
{
    /// <summary>"4.5 s", "12 s", "2:05".</summary>
    public string Length => LengthOf(Seconds);

    public static string LengthOf(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0 || seconds >= 360_000) return "";
        if (seconds < 9.95) return seconds.ToString("0.0", CultureInfo.InvariantCulture) + " s";
        var whole = (int)Math.Round(seconds);
        return whole < 60 ? $"{whole} s" : $"{whole / 60}:{whole % 60:00}";
    }
}

/// <summary>One frame of a clip: when it is, and its pixels (BGRA, top-down, stride = Width × 4).</summary>
public sealed record ClipFrame(double At, int Width, int Height, byte[] Pixels);

/// <summary>The size a clip is recorded at.</summary>
public static class ClipSize
{
    public const double LongEdge = 1280;

    /// <summary><paramref name="width"/> × <paramref name="height"/> pixels, shrunk to at most LongEdge on the long side (never
    /// enlarged), in even numbers: H.264 takes no odd ones.</summary>
    public static (int Width, int Height) Fitted(double width, double height, double longEdge = LongEdge)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0) return (64, 64);
        var scale = Math.Min(1, longEdge / Math.Max(width, height));
        int Even(double value) => Math.Max(64, (int)Math.Round(value * scale / 2, MidpointRounding.AwayFromZero) * 2);
        return (Even(width), Even(height));
    }
}

public static class ClipFrames
{
    /// <summary>How many frames of a clip this long the model gets.</summary>
    public static int FrameCount(double seconds) => seconds < 1.5 ? 4 : seconds <= 8 ? 6 : 9;

    /// <summary><paramref name="count"/> moments spread over the clip, the first at its start and the last just before its end.</summary>
    public static IReadOnlyList<double> Times(double seconds, int count)
    {
        if (count <= 1 || seconds <= 0) return [0];
        var last = Math.Max(0, seconds - 0.05);
        return Enumerable.Range(0, count).Select(i => last * i / (count - 1)).ToList();
    }

    /// <summary>Which pictures of a GIF to show for these moments, by the times its pictures start (each once).</summary>
    public static IReadOnlyList<int> PicturesAt(IReadOnlyList<double> starts, IReadOnlyList<double> times)
    {
        var used = new List<int>();
        foreach (var time in times)
        {
            var index = 0;
            for (var i = 0; i < starts.Count; i++)
            {
                if (starts[i] <= time) index = i;
            }
            if (!used.Contains(index)) used.Add(index);
        }
        return used;
    }

    /// <summary>A GIF picture's delay as browsers play it: a delay next to nothing means "not said".</summary>
    public static double GifDelay(double? seconds) => seconds is { } s && s >= 0.011 ? s : 0.1;

    // MARK: One picture of several frames

    /// <summary>How the frames are laid out in one picture.</summary>
    public sealed record Layout(int Columns, int Rows, int CellWidth, int CellHeight)
    {
        public int Width => Columns * CellWidth + (Columns + 1) * Space;
        public int Height => Rows * (CellHeight + Caption) + (Rows + 1) * Space;
    }

    public const int Space = 6;
    public const int Caption = 26;

    /// <summary>The grid that shows <paramref name="count"/> frames of this shape largest in a picture of <paramref name="edge"/>
    /// pixels at most either way.</summary>
    public static Layout LayoutFor(int count, int width, int height, int edge = 1600)
    {
        count = Math.Max(1, count);
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        var best = new Layout(1, count, 1, 1);
        for (var columns = 1; columns <= count; columns++)
        {
            var rows = (count + columns - 1) / columns;
            var roomWide = (edge - (columns + 1) * Space) / (double)columns;
            var roomHigh = (edge - (rows + 1) * Space) / (double)rows - Caption;
            // Never larger than the frame itself: there is nothing more to see in it.
            var scale = Math.Min(1, Math.Min(roomWide / width, roomHigh / height));
            if (scale <= 0) continue;
            var next = new Layout(columns, rows, Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale)));
            // (Small frames fit in many ways: the most compact one, not a long strip.)
            var isTighter = Math.Max(next.Width, next.Height) < Math.Max(best.Width, best.Height);
            if (next.CellWidth > best.CellWidth || (next.CellWidth == best.CellWidth && isTighter)) best = next;
        }
        return best;
    }

    /// <summary>The frames in one picture, in order, left to right and top to bottom, each under its number and time ("1   0.0 s"). BGRA
    /// pixels and their size; null without frames. (The caller encodes it as a JPEG.)</summary>
    public static ClipFrame? Sheet(IReadOnlyList<ClipFrame> frames, int edge = 1600)
    {
        if (frames.Count == 0) return null;
        var first = frames[0];
        var grid = LayoutFor(frames.Count, first.Width, first.Height, edge);
        var width = grid.Width;
        var height = grid.Height;
        var pixels = new byte[width * height * 4];
        // A dark grey behind everything (0.12, 0.12, 0.13).
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 33;
            pixels[i + 1] = 31;
            pixels[i + 2] = 31;
            pixels[i + 3] = 255;
        }
        for (var index = 0; index < frames.Count; index++)
        {
            var left = Space + index % grid.Columns * (grid.CellWidth + Space);
            var top = Space + index / grid.Columns * (grid.CellHeight + Caption + Space);
            var words = $"{index + 1}   {frames[index].At.ToString("0.0", CultureInfo.InvariantCulture)} s";
            PixelFont.Draw(words, pixels, width, height, left + 4, top + 6);
            Scale(frames[index], pixels, width, left, top + Caption, grid.CellWidth, grid.CellHeight);
        }
        return new ClipFrame(0, width, height, pixels);
    }

    /// <summary>Draw <paramref name="frame"/> into the sheet at (x, y), <paramref name="w"/> × <paramref name="h"/> pixels, each target
    /// pixel the average of the frame's pixels it covers (a box filter: good for shrinking, which is what a sheet does).</summary>
    private static void Scale(ClipFrame frame, byte[] sheet, int sheetWidth, int x, int y, int w, int h)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || frame.Pixels.Length < frame.Width * frame.Height * 4) return;
        for (var row = 0; row < h; row++)
        {
            var sy0 = row * frame.Height / h;
            var sy1 = Math.Max(sy0 + 1, (row + 1) * frame.Height / h);
            for (var column = 0; column < w; column++)
            {
                var sx0 = column * frame.Width / w;
                var sx1 = Math.Max(sx0 + 1, (column + 1) * frame.Width / w);
                long b = 0, g = 0, r = 0, n = 0;
                // (At most a few hundred samples a pixel; a sheet is small.)
                var stepY = Math.Max(1, (sy1 - sy0) / 4);
                var stepX = Math.Max(1, (sx1 - sx0) / 4);
                for (var sy = sy0; sy < sy1; sy += stepY)
                {
                    for (var sx = sx0; sx < sx1; sx += stepX)
                    {
                        var at = (sy * frame.Width + sx) * 4;
                        b += frame.Pixels[at];
                        g += frame.Pixels[at + 1];
                        r += frame.Pixels[at + 2];
                        n++;
                    }
                }
                var to = ((y + row) * sheetWidth + x + column) * 4;
                sheet[to] = (byte)(b / n);
                sheet[to + 1] = (byte)(g / n);
                sheet[to + 2] = (byte)(r / n);
                sheet[to + 3] = 255;
            }
        }
    }

    // MARK: What moved

    /// <summary>Which frames look different from the one before them: one answer for each pair, in order.</summary>
    public static IReadOnlyList<bool> Changes(IReadOnlyList<ClipFrame> frames)
    {
        var maps = frames.Select(Brightness).ToList();
        return maps.Zip(maps.Skip(1), (a, b) => Differs(a, b)).ToList();
    }

    private const int MapWidth = 64;
    private const int MapHeight = 64;

    /// <summary>The picture's brightness on a coarse grid. Coarse on purpose: a compressed still differs from frame to frame in single
    /// pixels, a ball crossing the screen changes a whole square.</summary>
    public static byte[] Brightness(ClipFrame frame)
    {
        var map = new byte[MapWidth * MapHeight];
        if (frame.Width <= 0 || frame.Height <= 0 || frame.Pixels.Length < frame.Width * frame.Height * 4) return map;
        for (var row = 0; row < MapHeight; row++)
        {
            var sy0 = row * frame.Height / MapHeight;
            var sy1 = Math.Max(sy0 + 1, (row + 1) * frame.Height / MapHeight);
            for (var column = 0; column < MapWidth; column++)
            {
                var sx0 = column * frame.Width / MapWidth;
                var sx1 = Math.Max(sx0 + 1, (column + 1) * frame.Width / MapWidth);
                double sum = 0;
                var n = 0;
                for (var sy = sy0; sy < sy1 && sy < frame.Height; sy++)
                {
                    for (var sx = sx0; sx < sx1 && sx < frame.Width; sx++)
                    {
                        var at = (sy * frame.Width + sx) * 4;
                        sum += 0.114 * frame.Pixels[at] + 0.587 * frame.Pixels[at + 1] + 0.299 * frame.Pixels[at + 2];
                        n++;
                    }
                }
                map[row * MapWidth + column] = (byte)Math.Clamp(Math.Round(n == 0 ? 0 : sum / n), 0, 255);
            }
        }
        return map;
    }

    public static bool Differs(byte[] a, byte[] b, int step = 6)
    {
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            if (Math.Abs(a[i] - b[i]) > step) return true;
        }
        return false;
    }

    /// <summary>What <see cref="Changes"/> found, in words.</summary>
    public static string Movement(IReadOnlyList<bool> changes)
    {
        if (changes.Count == 0) return "";
        if (!changes.Contains(true))
            return $"Movement: none. All {changes.Count + 1} frames look the same, so if something should be moving, it isn't.";
        if (!changes.Contains(false)) return "Movement: every frame differs from the one before it.";
        var still = changes.Select((moved, i) => (moved, i)).Where(c => !c.moved).Select(c => $"{c.i + 1}–{c.i + 2}");
        return $"Movement: some. Nothing changed between frames {string.Join(", ", still)}; it did between the others.";
    }
}

/// <summary>A small bitmap font for the captions under a sheet's frames: digits, a space, a point and "s", 5 × 7 dots drawn two
/// pixels a dot, white.</summary>
internal static class PixelFont
{
    private static readonly Dictionary<char, string[]> Glyphs = new()
    {
        ['0'] = ["01110", "10001", "10011", "10101", "11001", "10001", "01110"],
        ['1'] = ["00100", "01100", "00100", "00100", "00100", "00100", "01110"],
        ['2'] = ["01110", "10001", "00001", "00010", "00100", "01000", "11111"],
        ['3'] = ["11110", "00001", "00001", "01110", "00001", "00001", "11110"],
        ['4'] = ["00010", "00110", "01010", "10010", "11111", "00010", "00010"],
        ['5'] = ["11111", "10000", "11110", "00001", "00001", "10001", "01110"],
        ['6'] = ["00110", "01000", "10000", "11110", "10001", "10001", "01110"],
        ['7'] = ["11111", "00001", "00010", "00100", "01000", "01000", "01000"],
        ['8'] = ["01110", "10001", "10001", "01110", "10001", "10001", "01110"],
        ['9'] = ["01110", "10001", "10001", "01111", "00001", "00010", "01100"],
        ['.'] = ["00000", "00000", "00000", "00000", "00000", "01100", "01100"],
        ['s'] = ["00000", "00000", "01111", "10000", "01110", "00001", "11110"],
        [' '] = ["00000", "00000", "00000", "00000", "00000", "00000", "00000"],
    };

    private const int Dot = 2;

    public static void Draw(string text, byte[] pixels, int width, int height, int x, int y)
    {
        foreach (var c in text)
        {
            if (Glyphs.TryGetValue(c, out var rows))
            {
                for (var row = 0; row < rows.Length; row++)
                {
                    for (var column = 0; column < rows[row].Length; column++)
                    {
                        if (rows[row][column] != '1') continue;
                        for (var dy = 0; dy < Dot; dy++)
                        {
                            for (var dx = 0; dx < Dot; dx++)
                            {
                                var px = x + column * Dot + dx;
                                var py = y + row * Dot + dy;
                                if (px < 0 || py < 0 || px >= width || py >= height) continue;
                                var at = (py * width + px) * 4;
                                pixels[at] = pixels[at + 1] = pixels[at + 2] = 255;
                                pixels[at + 3] = 255;
                            }
                        }
                    }
                }
            }
            x += 6 * Dot;
        }
    }
}
