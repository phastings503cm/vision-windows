using System.Windows;
using System.Windows.Controls;

namespace Vision.App.Views;

/// <summary>Settings rows keep a short label and at most one caption line; the full explanation is the row's tooltip (the
/// Mac's .help), shown for long enough to read.</summary>
public static class UiHelp
{
    /// <summary>How long a settings row's explanation stays up once shown.</summary>
    public const int ShowMilliseconds = 30_000;

    /// <summary>Give <paramref name="element"/> its full explanation as a tooltip.</summary>
    public static T WithHelp<T>(this T element, string help) where T : FrameworkElement
    {
        element.ToolTip = new ToolTip { Content = new TextBlock { Text = help, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 } };
        ToolTipService.SetShowDuration(element, ShowMilliseconds);
        return element;
    }
}
