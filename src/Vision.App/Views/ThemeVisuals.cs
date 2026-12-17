using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Vision.App.Infrastructure;
using Vision.Core;

namespace Vision.App.Views;

/// <summary>Pictures of the colour themes, shared by Settings › Themes and the quick picker (Ctrl+Alt+T): a small picture of
/// the app in a theme, its colours as dots, and how wild a level gets as flames.</summary>
public static class ThemeVisuals
{
    /// <summary>The flames' orange (the Mac's system orange).</summary>
    private static readonly SolidColorBrush FlameOrange = ThemeService.Solid(0xFF9500);

    /// <summary>A flame, 10 wide and 12 high.</summary>
    private static readonly Geometry Flame = Freeze(Geometry.Parse(
        "M 5,0 C 5.6,2.6 9,4.4 9,8 C 9,10.4 7.2,12 5,12 C 2.8,12 1,10.4 1,8 C 1,6.2 2,5 3,4.2 C 3,5.6 3.6,6.6 4.4,6.9 C 4.1,4.4 4.6,2 5,0 Z"));

    private static Geometry Freeze(Geometry geometry)
    {
        geometry.Freeze();
        return geometry;
    }

    /// <summary>One to five flames: how wild a level of themes gets (filled up to the level, outlined after).</summary>
    public static FrameworkElement WildnessMeter(ThemeWildness level)
    {
        var meter = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var n = (int)level;
        for (var i = 1; i <= 5; i++)
        {
            var flame = new Path { Data = Flame, Stretch = Stretch.Uniform, Height = 10, Margin = new Thickness(0, 0, 1, 0), SnapsToDevicePixels = true };
            if (i <= n)
            {
                flame.Fill = FlameOrange;
            }
            else
            {
                flame.StrokeThickness = 1;
                flame.SetResourceReference(Shape.StrokeProperty, "TextFillColorTertiaryBrush");
                flame.Opacity = 0.6;
            }
            meter.Children.Add(flame);
        }
        meter.ToolTip = $"{level.Label()}: {n} of 5";
        AutomationProperties.SetName(meter, $"{level.Label()}, wildness {n} of 5");
        return meter;
    }

    /// <summary>"Light & dark", "Dark" or "Light": what a theme does with Windows' light or dark.</summary>
    public static string AppearanceTag(AppTheme theme) => theme.Appearance switch
    {
        ThemeAppearance.System => "Light & dark",
        ThemeAppearance.Dark => "Dark",
        _ => "Light",
    };

    /// <summary>A theme's canvas, accent and text (or composer) as three dots, as the quick picker lists it.</summary>
    public static FrameworkElement SwatchDots(AppTheme theme, bool dark)
    {
        var dots = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var swatch in new[] { theme.Canvas, theme.Accent, theme.Text ?? theme.Raised })
        {
            var dot = new Ellipse { Width = 11, Height = 11, Margin = new Thickness(0, 0, 3, 0), StrokeThickness = 0.5, Fill = ThemeService.Solid(swatch.Value(dark)) };
            dot.SetResourceReference(Shape.StrokeProperty, "ControlStrongStrokeColorDefaultBrush");
            dots.Children.Add(dot);
        }
        return dots;
    }

    /// <summary>A small picture of the app in a theme — the sidebar, a message of yours, a reply, a tool line and the
    /// composer — drawn from the theme's own colours, so every card shows its theme whatever theme the app is in.</summary>
    public static FrameworkElement Preview(AppTheme theme, bool dark, double height = 118)
    {
        SolidColorBrush Of(ThemeSwatch swatch, byte alpha = 0xFF) => ThemeService.Solid(swatch.Value(dark), alpha);
        var textColor = theme.Text?.Value(dark) ?? (dark ? 0xFFFFFFu : 0x000000u);
        var textAlpha = theme.Text is not null ? (byte)0xFF : dark ? (byte)0xE6 : (byte)0xD9;
        SolidColorBrush Text(double opacity) => ThemeService.Solid(textColor, (byte)Math.Round(textAlpha * opacity));
        var font = ThemeService.FontFor(theme.Typeface);

        // The sidebar: the New Chat button in the accent, then the chat list (one row in the accent).
        var list = new StackPanel();
        var newChat = new Border { Height = 11, CornerRadius = new CornerRadius(3), Background = Of(theme.Accent) };
        newChat.Child = new Border
        {
            Width = 22, Height = 3, CornerRadius = new CornerRadius(1.5), Background = Of(theme.OnAccent, 0xD9),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        list.Children.Add(newChat);
        double[] widths = [40, 32, 46, 28, 36];
        for (var i = 0; i < widths.Length; i++)
        {
            list.Children.Add(new Border
            {
                Width = widths[i], Height = 4, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 6, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = i == 1 ? Of(theme.Accent, 0x8C) : Text(0.22),
            });
        }
        var sidebar = new Border
        {
            Width = 64, Padding = new Thickness(7), Child = list, CornerRadius = new CornerRadius(9, 0, 0, 9),
            Background = theme.Sidebar is { } fill ? Of(fill) : ThemeService.Solid(dark ? 0x2B2B2Bu : 0xEBEBEBu),
        };

        // The chat: your message, the reply, a folded tool line, a line of text; the composer at the bottom.
        TextBlock Line(string text, double size, double opacity) => new()
        {
            Text = text, FontSize = size, FontFamily = font, Foreground = Text(opacity),
            TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var chat = new StackPanel();
        chat.Children.Add(new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right, CornerRadius = new CornerRadius(7), Padding = new Thickness(7, 4, 7, 4),
            Background = Of(theme.UserBubble), Child = Line("Fix the build?", 8.5, 1),
        });
        var reply = Line("Found it — the cache key ignores the locale.", 8.5, 1);
        reply.Margin = new Thickness(0, 6, 0, 0);
        chat.Children.Add(reply);
        var tools = Line("Ran 2 commands, edited a file ›", 7.5, 0.5);
        tools.Margin = new Thickness(0, 6, 0, 0);
        chat.Children.Add(tools);
        chat.Children.Add(new Border
        {
            Width = 90, Height = 4, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 6, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left, Background = Text(0.18),
        });

        var send = new Grid { Width = 13, Height = 13, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 4, 0) };
        send.Children.Add(new Ellipse { Fill = Of(theme.Accent) });
        var arrow = new TextBlock
        {
            Text = Icons.Up, FontSize = 6.5, FontWeight = FontWeights.Bold, Foreground = Of(theme.OnAccent),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        arrow.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
        send.Children.Add(arrow);
        var composer = new Border
        {
            Height = 20, CornerRadius = new CornerRadius(8), Background = Of(theme.Raised), BorderThickness = new Thickness(1),
            BorderBrush = Text(0.08), Child = send,
        };
        DockPanel.SetDock(composer, Dock.Bottom);
        var canvasPanel = new DockPanel { LastChildFill = true };
        canvasPanel.Children.Add(composer);
        canvasPanel.Children.Add(chat);
        var canvas = new Border
        {
            Padding = new Thickness(9), Child = canvasPanel, CornerRadius = new CornerRadius(0, 9, 9, 0), Background = Of(theme.Canvas),
        };

        var picture = new Grid { Height = height };
        picture.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        picture.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(canvas, 1);
        picture.Children.Add(sidebar);
        picture.Children.Add(canvas);
        return picture;
    }
}
