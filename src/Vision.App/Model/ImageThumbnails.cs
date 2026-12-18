using System.IO;
using System.Windows.Media.Imaging;
using Vision.Core;

namespace Vision.App.Model;

/// <summary>Small previews of attached pictures, for the composer's chips and the messages they went with. Each is decoded
/// off the UI thread at the size it is shown (DecodePixelWidth, never the whole picture) and frozen, so a long chat with
/// many pictures stays fast and light. Previews of saved files are kept for a while, so scrolling back doesn't decode them
/// again.</summary>
public static class ImageThumbnails
{
    /// <summary>The longer side a composer chip's preview is decoded at (it shows at 32 px; room for high-DPI screens).</summary>
    public const int ChipEdge = 128;

    /// <summary>The longer side a sent message's preview is decoded at (it shows at most 240 × 120 px).</summary>
    public const int MessageEdge = 480;

    /// <summary>How many previews of saved files are kept decoded.</summary>
    private const int CacheSize = 64;

    private static readonly Lock CacheLock = new();
    private static readonly Dictionary<(string Path, int Edge), LinkedListNode<((string Path, int Edge) Key, BitmapSource Image)>> Cache = new();
    private static readonly LinkedList<((string Path, int Edge) Key, BitmapSource Image)> Recent = new();

    /// <summary>Forget every decoded preview (memory is tight; one on screen keeps its picture, and is decoded again when it is
    /// next drawn). Returns how many went.</summary>
    public static int Clear()
    {
        lock (CacheLock)
        {
            var count = Cache.Count;
            Cache.Clear();
            Recent.Clear();
            return count;
        }
    }

    /// <summary>A frozen preview of an encoded picture, its longer side at most <paramref name="maxEdge"/>; null when it
    /// isn't a picture.</summary>
    public static BitmapSource? Decode(byte[] data, int maxEdge)
    {
        try
        {
            // The header alone says how big it is; the pixels are then decoded once, already small.
            int width, height;
            using (var probe = new MemoryStream(data, writable: false))
            {
                var frame = BitmapDecoder.Create(probe, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
                (width, height) = (frame.PixelWidth, frame.PixelHeight);
            }
            var size = ThumbnailSize.Fit(width, height, maxEdge);
            using var stream = new MemoryStream(data, writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = size.Width;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary><see cref="Decode(byte[], int)"/> off the UI thread.</summary>
    public static Task<BitmapSource?> DecodeAsync(byte[] data, int maxEdge) => Task.Run(() => Decode(data, maxEdge));

    /// <summary>A preview of a picture saved on disk, read and decoded off the UI thread (or from the recent ones).</summary>
    public static async Task<BitmapSource?> LoadAsync(string path, int maxEdge)
    {
        var key = (path, maxEdge);
        lock (CacheLock)
        {
            if (Cache.TryGetValue(key, out var hit))
            {
                Recent.Remove(hit);
                Recent.AddFirst(hit);
                return hit.Value.Image;
            }
        }
        var image = await Task.Run(() =>
        {
            try
            {
                return Decode(File.ReadAllBytes(path), maxEdge);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }
        });
        if (image is null) return null;
        lock (CacheLock)
        {
            if (!Cache.ContainsKey(key))
            {
                Cache[key] = Recent.AddFirst((key, image));
                while (Recent.Count > CacheSize && Recent.Last is { } oldest)
                {
                    Recent.RemoveLast();
                    Cache.Remove(oldest.Value.Key);
                }
            }
        }
        return image;
    }
}
