namespace Vision.Core;

// MARK: - What a paste into the composer is (Vision for macOS 0.22: ComposerPaste)
//
// Ctrl+V, Shift+Insert, the right-click Paste and a drop into the prompt bring files (Explorer's Copy), a picture (a
// screenshot, an app's Copy Image, a browser's Copy Image) or text. Decided from the clipboard's format names and its plain
// text, so the rule is the same whichever way the paste came, and can be tested.

/// <summary>What a paste brings into the composer.</summary>
public enum PasteKind
{
    Files,
    Image,
    Text,
}

public static class ComposerPaste
{
    /// <summary>The clipboard formats that mean files on disk.</summary>
    public static readonly IReadOnlySet<string> FileFormats = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "FileDrop", "FileNameW", "FileName",
    };

    /// <summary>The clipboard formats that mean picture data.</summary>
    public static readonly IReadOnlySet<string> ImageFormats = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Bitmap", "DeviceIndependentBitmap", "Format17", "PNG", "image/png", "JFIF", "JPEG", "image/jpeg", "GIF", "image/gif",
        "TIFF", "image/tiff", "image/webp", "System.Drawing.Bitmap", "System.Windows.Media.Imaging.BitmapSource",
    };

    /// <summary>Files win (Explorer puts the file's name beside them as text, which isn't what was meant). A picture wins over
    /// text only when the text is nothing more than one address — a browser's Copy Image puts the picture's address beside
    /// it — because a spreadsheet or a word processor puts a picture of the cells beside the words, and the words are what was
    /// meant.</summary>
    public static PasteKind Choice(IReadOnlyCollection<string> formats, string? text)
    {
        if (formats.Any(FileFormats.Contains)) return PasteKind.Files;
        if (!formats.Any(ImageFormats.Contains)) return PasteKind.Text;
        var words = (text ?? "").Trim();
        return words.Length == 0 || IsAddress(words) ? PasteKind.Image : PasteKind.Text;
    }

    /// <summary>One web, file or data address and nothing else.</summary>
    public static bool IsAddress(string text) =>
        !text.Any(char.IsWhiteSpace)
        // A picture's data address is often longer than Uri takes (about 65,000 characters): its scheme says what it is.
        && (text.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || (Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme.ToLowerInvariant() is "http" or "https" or "file"));
}
