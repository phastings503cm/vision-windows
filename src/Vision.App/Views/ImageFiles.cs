using System.IO;
using System.Windows;
using Microsoft.Win32;
using Vision.App.Views.Dialogs;

namespace Vision.App.Views;

/// <summary>Save Image As… on a picture in the composer or the transcript: the picture's own bytes, under a name the person
/// picks (its own name to start with), so nothing is re-encoded on the way out.</summary>
public static class ImageFiles
{
    /// <summary>Save <paramref name="data"/>, a picture called <paramref name="name"/>.</summary>
    public static void Save(Window? owner, string name, byte[] data)
    {
        var ext = Path.GetExtension(name);
        var type = ext.Length > 1 ? ext[1..].ToUpperInvariant() : "PNG";
        var dialog = new SaveFileDialog
        {
            Title = "Save Image As",
            FileName = name,
            DefaultExt = ext.Length > 0 ? ext : ".png",
            Filter = $"{type} image|*{(ext.Length > 0 ? ext : ".png")}|All files|*.*",
        };
        if (dialog.ShowDialog(owner) != true) return;
        try
        {
            File.WriteAllBytes(dialog.FileName, data);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Dialog.Info("Couldn't save the picture", ex.Message);
        }
    }

    /// <summary>Save a copy of a picture kept on disk.</summary>
    public static void SaveCopy(Window? owner, string path)
    {
        byte[] data;
        try
        {
            data = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Dialog.Info("Couldn't read the picture", ex.Message);
            return;
        }
        Save(owner, Path.GetFileName(path), data);
    }
}
