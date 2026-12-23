using System.Windows;
using System.Windows.Controls;

namespace Vision.App.Views.Chat;

// MARK: - The chat holds still while the agent works (Vision for macOS 0.23.1)
//
// Nothing at the end of the transcript comes and goes while the agent works, so the chat doesn't jump as it scrolls along: the
// working line stays for the whole run (saying "Writing…" while a reply streams) instead of going and coming back at each switch
// between text and tools, and the thinking preview is three lines tall from its first word instead of growing a line at a time.
// (A reply's time and Read Aloud sit in its top row, hidden rather than collapsed, so pointing at a reply never moves the rows
// below it either.)

public sealed partial class ThinkingFooter
{
    /// <summary>The working line while a reply streams in.</summary>
    public const string WritingLine = "Writing…";
}

/// <summary>The thinking preview's box: <see cref="Lines"/> lines of its text tall from the first word, so it never pushes the end
/// of the chat down as it streams. Text that fits sits at its top; more than fits shows its newest lines, cut at the top (the
/// end is what the model is thinking now).</summary>
public sealed class ThinkingTailBox : Decorator
{
    /// <summary>How many lines the box keeps room for.</summary>
    public const int Lines = 3;

    public ThinkingTailBox() => ClipToBounds = true;

    /// <summary>The height of <see cref="Lines"/> lines of the text inside (48 px when it isn't a TextBlock).</summary>
    internal double ReservedHeight => Child is TextBlock text
        ? Math.Ceiling(Lines * (double.IsNaN(text.LineHeight) ? text.FontFamily.LineSpacing * text.FontSize : text.LineHeight))
        : 48;

    protected override Size MeasureOverride(Size constraint)
    {
        if (Child is not { } child) return new Size(0, ReservedHeight);
        child.Measure(new Size(constraint.Width, double.PositiveInfinity));
        return new Size(child.DesiredSize.Width, ReservedHeight);
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        if (Child is { } child)
        {
            var height = child.DesiredSize.Height;
            // Taller than the box: its last lines at the bottom, the first ones cut off above.
            var top = Math.Min(0, arrangeSize.Height - height);
            child.Arrange(new Rect(0, top, arrangeSize.Width, height));
        }
        return arrangeSize;
    }
}
