using System.IO;
using System.Windows.Media.Imaging;

namespace Vision.App.Model;

// MARK: - Clips and playing pictures, as files (Vision for macOS 0.26: ClipFile, ImageThumbnails.isAnimated)

public static class ClipFiles
{
    public const string Gone = "This video is no longer on this PC.";
    public const string Unreadable = "This video can't be played.";

    /// <summary>Whether a file is a GIF with more than one picture in it (it plays in the popup). Reads the disk.</summary>
    public static bool IsAnimatedGif(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> head = stackalloc byte[4];
            if (stream.Read(head) < 4 || head[0] != (byte)'G' || head[1] != (byte)'I' || head[2] != (byte)'F' || head[3] != (byte)'8') return false;
            stream.Position = 0;
            var decoder = new GifBitmapDecoder(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            return decoder.Frames.Count > 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException
                                       or FileFormatException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return false;
        }
    }

    /// <summary>Copy <paramref name="file"/> to <paramref name="target"/>, in place of what is there. (By way of a neighbour, so a copy that
    /// fails half way leaves what was there.) Reads and writes the disk.</summary>
    public static bool Copy(string file, string target)
    {
        var folder = Path.GetDirectoryName(target) ?? ".";
        var partial = Path.Combine(folder, $".{Guid.NewGuid():N}-{Path.GetFileName(target)}");
        try
        {
            File.Copy(file, partial);
            File.Move(partial, target, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            try
            {
                if (File.Exists(partial)) File.Delete(partial);
            }
            catch (Exception inner) when (inner is IOException or UnauthorizedAccessException) { }
            return false;
        }
    }
}
