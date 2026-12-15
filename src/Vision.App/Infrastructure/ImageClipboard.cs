using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;
using Vision.App.Model;

namespace Vision.App.Infrastructure;

/// <summary>Copy Image: the picture on the clipboard as a bitmap (what Paint and chat apps paste), as a PNG (what browsers and
/// Office paste, transparency kept), and — when it is a file on disk — as that file (what Explorer pastes). Pasting it into
/// the composer attaches it like any picture.</summary>
public static class ImageClipboard
{
    /// <summary>The clipboard data for a picture and, optionally, the file it came from.</summary>
    internal static DataObject Data(BitmapSource image, string? path = null)
    {
        var data = new DataObject();
        data.SetImage(image);
        if (ImageTools.ToPng(image) is { } png) data.SetData("PNG", new MemoryStream(png), autoConvert: false);
        if (path is not null && File.Exists(path)) data.SetFileDropList(new StringCollection { path });
        return data;
    }

    /// <summary>Put the picture on the clipboard; false when another app held it throughout.</summary>
    public static bool Copy(BitmapSource image, string? path = null)
    {
        var data = Data(image, path);
        // The clipboard is shared with every app and is sometimes briefly held by another: try a few times.
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                Clipboard.SetDataObject(data, copy: true);
                return true;
            }
            catch (ExternalException)
            {
                Thread.Sleep(40);
            }
        }
        return false;
    }

    /// <summary>Copy a picture saved on disk (read whole, not its thumbnail).</summary>
    public static bool CopyFile(string path)
    {
        try
        {
            return ImageTools.Load(File.ReadAllBytes(path)) is { } image && Copy(image, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
