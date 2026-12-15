namespace Vision.Core;

/// <summary>The size a picture is decoded at for a thumbnail: its longer side at most the edge asked for, its shape kept, and
/// never larger than it is. Decoding at this size (rather than decoding the whole picture and scaling it on screen) keeps a
/// long chat full of screenshots light.</summary>
public static class ThumbnailSize
{
    public static (int Width, int Height) Fit(int width, int height, int maxEdge)
    {
        if (width <= 0 || height <= 0) return (Math.Max(0, width), Math.Max(0, height));
        maxEdge = Math.Max(1, maxEdge);
        var longer = Math.Max(width, height);
        if (longer <= maxEdge) return (width, height);
        var scale = maxEdge / (double)longer;
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }
}
