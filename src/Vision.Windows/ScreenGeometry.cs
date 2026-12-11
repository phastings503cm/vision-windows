using System.Globalization;

namespace Vision.Windows;

// MARK: - Where a screenshot's pixels are on the screen
//
// `mouse` clicks in screen pixels (top-left origin). A screenshot is in pixels, and the tools shrink it before the model
// sees it (1600 px on the long edge, 1280 for screen_watch). A model that reads "the button is at (812, 430)" off the
// picture and clicks there misses — by a factor, and for a window or an area by the region's offset too, none of which
// it can see. That is one of the plainest ways a vision model fails at using the screen: it saw the right thing and
// clicked the wrong place.
//
// So each capture is recorded with the region of the screen it shows and its size in pixels, the tool prints that
// mapping, and `mouse` takes positions in the picture directly — `coordinates: "picture"` (pixels from its top-left
// corner) or `"normalized"` (0–1000 across and down: the convention several vision models ground in, the Qwen-VL
// family among them) — and converts them itself. The same shape and words as Vision for macOS (ScreenGeometry.swift).

/// <summary>The region of the screen a picture shows, and the picture's own size.</summary>
public sealed record CaptureGeometry
{
    /// <summary>How a position given to `mouse` is measured.</summary>
    public enum Space { Screen, Picture, Normalized }

    /// <summary>The space a model named, with the spellings models use for each. Null for one that isn't one of them.</summary>
    public static Space? ParseSpace(string? raw)
    {
        var word = (raw ?? "").Trim().ToLowerInvariant();
        return word switch
        {
            "" or "screen" or "points" or "point" or "screen_points" or "absolute" => Space.Screen,
            "picture" or "image" or "pixels" or "pixel" or "screenshot" or "picture_pixels" => Space.Picture,
            "normalized" or "normalised" or "relative" or "0-1000" or "0–1000" or "per_mille" => Space.Normalized,
            _ => null,
        };
    }

    public static string Word(Space space) => space switch
    {
        Space.Picture => "picture",
        Space.Normalized => "normalized",
        _ => "screen",
    };

    /// <summary>What was captured ("main display", "Godot — Inbox", "region 0,0,800,600").</summary>
    public string Label { get; init; } = "";
    /// <summary>The region shown, in screen pixels.</summary>
    public double X { get; init; }
    public double Y { get; init; }
    public double Width { get; init; }
    public double Height { get; init; }
    /// <summary>The picture's size in pixels, as the model received it.</summary>
    public int PixelWidth { get; init; }
    public int PixelHeight { get; init; }
    /// <summary>The window captured, if it was one: a click maps through where that window is now.</summary>
    public IntPtr WindowHandle { get; init; }

    /// <summary>Screen pixels per picture pixel, across and down.</summary>
    public double PointsPerPixelX => Width / Math.Max(1, PixelWidth);
    public double PointsPerPixelY => Height / Math.Max(1, PixelHeight);

    /// <summary>The screen point for a position measured in <paramref name="space"/>.</summary>
    public (double X, double Y) ScreenPoint(double px, double py, Space space) => space switch
    {
        Space.Picture => (X + px * PointsPerPixelX, Y + py * PointsPerPixelY),
        Space.Normalized => (X + px / 1000 * Width, Y + py / 1000 * Height),
        _ => (px, py),
    };

    /// <summary>Whether a position measured in <paramref name="space"/> lies on the picture (a screen position always counts).</summary>
    public bool Contains(double px, double py, Space space) => space switch
    {
        Space.Picture => px >= 0 && py >= 0 && px <= PixelWidth && py <= PixelHeight,
        Space.Normalized => px >= 0 && py >= 0 && px <= 1000 && py <= 1000,
        _ => true,
    };

    /// <summary>The same picture over the region its window covers now (moved or resized since the capture).</summary>
    public CaptureGeometry Over(double x, double y, double width, double height) =>
        this with { X = x, Y = y, Width = width, Height = height };

    /// <summary>The mapping, as the capture tools print it under the picture.</summary>
    public string Mapping =>
        $"Picture: {PixelWidth}×{PixelHeight} px showing screen x {Number(X)}–{Number(X + Width)}, " +
        $"y {Number(Y)}–{Number(Y + Height)} (1 px = {Number(PointsPerPixelX, 2)} screen px). " +
        "To click something you see in it, give `mouse` its position in this picture with coordinates: \"picture\" " +
        "(pixels from the top-left corner) or \"normalized\" (0–1000 across and down); mouse converts to screen pixels.";

    /// <summary>Where a click lands: (px, py) measured in <paramref name="space"/>, mapped through <paramref name="capture"/>
    /// for picture positions. Returns the message the tool should give when there is no capture to map through, or the
    /// position is off the picture.</summary>
    public static (double X, double Y)? Target(double px, double py, Space space, CaptureGeometry? capture, out string? error)
    {
        error = null;
        if (space == Space.Screen)
        {
            return (px, py);
        }
        if (capture is null)
        {
            error = "Error: coordinates \"" + Word(space) + "\" are measured in the last screenshot, and there is none yet. Take a screenshot first, or give screen pixels (coordinates: \"screen\").";
            return null;
        }
        if (!capture.Contains(px, py, space))
        {
            var bounds = space == Space.Picture ? $"0–{capture.PixelWidth} × 0–{capture.PixelHeight} px" : "0–1000 × 0–1000";
            error = $"Error: ({Number(px)}, {Number(py)}) is off the last screenshot ({capture.Label}, {bounds}). Check the position in the picture, or take a new screenshot.";
            return null;
        }
        return capture.ScreenPoint(px, py, space);
    }

    /// <summary>A number as it reads best: whole numbers without a fraction.</summary>
    internal static string Number(double value, int places = 0)
    {
        if (places == 0 || value == Math.Round(value)) return ((long)Math.Round(value)).ToString(CultureInfo.InvariantCulture);
        return value.ToString("0." + new string('#', places), CultureInfo.InvariantCulture);
    }
}
