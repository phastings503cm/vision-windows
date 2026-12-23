using System.Globalization;
using Vision.Core;

namespace Vision.App.Views.Chat;

/// <summary>What a permission card shows of a question's detail: a few short lines, and how much more there is (Vision for
/// macOS 0.24's GatePreview). A long script used to be laid out whole, so the card grew past the window and pushed its own
/// buttons out of sight; the whole text is a click away, in a scroll view with a ceiling.</summary>
public sealed record GatePreview
{
    /// <summary>Lines shown before "Show all".</summary>
    public const int MaxLines = 6;
    /// <summary>Characters of one line shown before it is cut.</summary>
    public const int MaxLineLength = 240;
    /// <summary>The tallest the expanded text gets; past it, it scrolls.</summary>
    public const double ExpandedHeight = 260;
    /// <summary>The most of a detail ever laid out, even expanded (a pasted multi-megabyte script would stall the window).</summary>
    public const int MaxFullLength = 60_000;

    /// <summary>The first lines, each cut to <see cref="MaxLineLength"/>.</summary>
    public string Shown { get; }
    /// <summary>The whole detail, up to <see cref="MaxFullLength"/> characters.</summary>
    public string Full { get; }
    /// <summary>Whether <see cref="Shown"/> leaves anything out (more lines, or a line cut short).</summary>
    public bool IsCut { get; }
    public int TotalLines { get; }

    public GatePreview(string detail)
    {
        // A command written on Windows may end its lines with CRLF: the card counts and shows lines, not line endings.
        var text = detail.Replace("\r\n", "\n");
        var lines = text.Split('\n');
        TotalLines = lines.Length;
        var cut = lines.Length > MaxLines;
        var head = lines.Take(MaxLines).Select(line =>
        {
            if (line.Length <= MaxLineLength) return line;
            cut = true;
            return TextUtil.Prefix(line, MaxLineLength) + "…";
        }).ToList();
        Shown = string.Join("\n", head);
        IsCut = cut;
        Full = text.Length > MaxFullLength
            ? TextUtil.Prefix(text, MaxFullLength) + $"\n… {(text.Length - MaxFullLength).ToString("N0", CultureInfo.CurrentCulture)} more characters not shown"
            : text;
    }

    /// <summary>The button under the cut text: "Show all 400 lines", or "Show all" for one long line.</summary>
    public string MoreLabel => TotalLines > MaxLines ? $"Show all {TotalLines.ToString("N0", CultureInfo.CurrentCulture)} lines" : "Show all";
}
