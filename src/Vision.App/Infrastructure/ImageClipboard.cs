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

    /// <summary>Save Image…: a Save dialog suggesting the picture's own name, then the picture written there off the UI thread —
    /// a file on disk copied as it is (the same bytes) when its type is kept, <paramref name="data"/> (a picture waiting in the
    /// composer) written as it is, anything else re-encoded as PNG. A picture that can't be written says why.</summary>
    public static async Task SaveAsync(Window? owner, string suggestedName, string? path = null, byte[]? data = null, BitmapSource? image = null)
    {
        var kind = PictureExtension(path ?? suggestedName);
        var name = Path.GetFileName(suggestedName.Trim());
        if (name.Length == 0) name = "image" + kind;
        if (!string.Equals(Path.GetExtension(name), kind, StringComparison.OrdinalIgnoreCase)) name = Path.ChangeExtension(name, kind);
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = (kind == ".png" ? "PNG image|*.png" : $"{kind.TrimStart('.').ToUpperInvariant()} image|*{kind}") + "|All files|*.*",
            FileName = name,
            DefaultExt = kind,
        };
        if (dialog.ShowDialog(owner) != true) return;
        var target = dialog.FileName;
        var asItIs = string.Equals(Path.GetExtension(target), kind, StringComparison.OrdinalIgnoreCase);
        var problem = await Task.Run(() =>
        {
            try
            {
                if (asItIs && path is not null && File.Exists(path)) File.Copy(path, target, overwrite: true);
                else if (asItIs && data is not null) File.WriteAllBytes(target, data);
                else
                {
                    var picture = image ?? (path is not null ? ImageTools.Load(File.ReadAllBytes(path)) : data is not null ? ImageTools.Load(data) : null);
                    if (picture is null || ImageTools.ToPng(picture) is not { } png) return "The picture couldn't be read.";
                    File.WriteAllBytes(target, png);
                }
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return ex.Message;
            }
        });
        if (problem is not null) Views.Dialogs.Dialog.Info("Couldn't save the picture", problem);
    }

    /// <summary>The extension a picture keeps when saved: its own when it is a picture type, else ".png".</summary>
    internal static string PictureExtension(string name)
    {
        var ext = Path.GetExtension(name).ToLowerInvariant();
        return ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".tif" or ".tiff" or ".webp" ? ext : ".png";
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
