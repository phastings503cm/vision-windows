using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace Vision.App.Infrastructure;

/// <summary>
/// The look every bar above the composer shares (Vision for macOS 0.23 StatusStripStyle): a model switching, the worktree, a goal,
/// a goal to resume, background agents, voice input, the prompt being recalled, a correction — one fill, one corner, one hairline,
/// one padding, one font size. A bar that wants attention takes a faint tint of its own instead of the plain fill. Spinners sit
/// in a fixed 14 px square (<see cref="Slot"/>), the same square a finished row's mark takes, so a row keeps its height when its
/// work ends.
/// </summary>
/// <example><c>&lt;Border infra:StatusStrip.Look="Surface"&gt;</c>, or <c>infra:StatusStrip.Look="SystemFillColorCautionBackgroundBrush"</c>
/// for a tinted one; in code, <see cref="Apply"/>.</example>
public static class StatusStrip
{
    /// <summary>The plain look: the card surface.</summary>
    public const string Surface = "Surface";
    /// <summary>The square a spinner or a row's mark sits in.</summary>
    public const double SlotSize = 14;
    public const double FontSize = 12;
    public static readonly Thickness Padding = new(10, 6, 10, 6);
    public static readonly CornerRadius Corner = new(8);

    /// <summary><see cref="Surface"/>, or the brush key of the faint tint of a bar that wants attention.</summary>
    public static readonly DependencyProperty LookProperty = DependencyProperty.RegisterAttached(
        "Look", typeof(string), typeof(StatusStrip), new PropertyMetadata(null, (d, e) =>
        {
            if (d is Border border && e.NewValue is string look) Apply(border, look);
        }));

    public static string? GetLook(DependencyObject element) => (string?)element.GetValue(LookProperty);
    public static void SetLook(DependencyObject element, string? value) => element.SetValue(LookProperty, value);

    /// <summary>Give <paramref name="border"/> the strip's look: <see cref="Surface"/> or a tint's brush key.</summary>
    public static void Apply(Border border, string look = Surface)
    {
        border.CornerRadius = Corner;
        border.Padding = Padding;
        border.BorderThickness = new Thickness(1);
        border.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        border.SetResourceReference(Border.BackgroundProperty, look == Surface ? "CardBackgroundFillColorDefaultBrush" : look);
        TextElement.SetFontSize(border, FontSize);
    }

    /// <summary>Change only the fill (a bar that comes to want attention, or stops).</summary>
    public static void Tint(Border border, string look) =>
        border.SetResourceReference(Border.BackgroundProperty, look == Surface ? "CardBackgroundFillColorDefaultBrush" : look);

    /// <summary><paramref name="content"/> (a spinner, a mark) centred in the fixed square a row's status takes.</summary>
    public static Grid Slot(FrameworkElement content, Thickness? margin = null)
    {
        content.HorizontalAlignment = HorizontalAlignment.Center;
        content.VerticalAlignment = VerticalAlignment.Center;
        var slot = new Grid { Width = SlotSize, Height = SlotSize, VerticalAlignment = VerticalAlignment.Center, Margin = margin ?? new Thickness(0, 0, 8, 0) };
        slot.Children.Add(content);
        return slot;
    }
}
