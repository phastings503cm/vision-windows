using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using Vision.App.Model;

namespace Vision.App.Views.Chat;

// MARK: - A picture copied as HTML
//
// Copying an image out of a browser or a rich-text editor puts an HTML fragment on the clipboard whose <img> tag may
// carry the picture itself as a data: URL. That is the only shape some apps offer, and without this a Ctrl+V there would
// paste nothing at all. Only data: URLs are fetched here — a remote http(s) address is never called from a paste, so
// copying a web page cannot make Vision download something behind the user's back.

internal static partial class HtmlImage
{
    /// <summary>The first &lt;img&gt; source in an HTML fragment, or null when there is none.</summary>
    public static string? Url(string html)
    {
        if (string.IsNullOrEmpty(html)) return null;
        var match = ImgSource().Match(html);
        return match.Success ? Decode(match.Groups[1].Value) : null;
    }

    /// <summary>A data: URL or an absolute picture URL, as PNG bytes for an attachment.</summary>
    public static byte[]? Png(string url)
    {
        // A data: URL carries its own bytes; nothing leaves the machine.
        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = url.IndexOf(',');
            if (comma < 0) return null;
            var header = url[5..comma];
            if (!header.Contains("base64", StringComparison.OrdinalIgnoreCase)) return null;
            try
            {
                var bytes = Convert.FromBase64String(url[(comma + 1)..]);
                return ImageTools.ToAttachmentPng(bytes);
            }
            catch (FormatException)
            {
                return null;
            }
        }
        // A remote address is not fetched from a paste.
        return null;
    }

    [GeneratedRegex("<img[^>]*?\\ssrc\\s*=\\s*[\"']([^\"']+)[\"']", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ImgSource();

    /// <summary>Undo the HTML entities an attribute value may carry.</summary>
    private static string Decode(string value) => value
        .Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase)
        .Replace("&quot;", "\"", StringComparison.OrdinalIgnoreCase)
        .Replace("&#39;", "'", StringComparison.OrdinalIgnoreCase)
        .Replace("&lt;", "<", StringComparison.OrdinalIgnoreCase)
        .Replace("&gt;", ">", StringComparison.OrdinalIgnoreCase);
}
