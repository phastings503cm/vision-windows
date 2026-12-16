using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Vision.App.Infrastructure;
using Vision.App.Model;

namespace Vision.App.Views.Chat;

/// <summary>The speaker under a finished reply: reads it aloud, or stops while it is the one being read.</summary>
public sealed class ReadAloudButton : Button
{
    private readonly TextBlock _glyph;
    private readonly TextBlock _label;
    private bool _listening;

    public ReadAloudButton()
    {
        SetResourceReference(StyleProperty, "SubtleButton");
        Padding = new Thickness(6, 1, 6, 1);
        Focusable = false;
        _glyph = new TextBlock { FontSize = 11, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
        _glyph.SetResourceReference(StyleProperty, "Glyph");
        _glyph.FontSize = 11;
        _label = new TextBlock { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { _glyph, _label } };
        // Only rows on screen listen: a recycled or scrolled-away row lets go of the reader.
        Loaded += (_, _) => Listen(true);
        Unloaded += (_, _) => Listen(false);
        DataContextChanged += (_, _) => Refresh();
        Refresh();
    }

    protected override void OnClick()
    {
        base.OnClick();
        if (DataContext is MessageEntryVM reply) SpeechReader.Shared.Toggle(reply);
    }

    private void Listen(bool on)
    {
        if (on == _listening) return;
        _listening = on;
        if (on) SpeechReader.Shared.Changed += Refresh;
        else SpeechReader.Shared.Changed -= Refresh;
        Refresh();
    }

    private void Refresh()
    {
        var speaking = DataContext is MessageEntryVM reply && ReferenceEquals(SpeechReader.Shared.Speaking, reply);
        _glyph.Text = speaking ? Icons.Stop : Icons.Speaker;
        _label.Text = speaking ? "Stop reading" : "Read aloud";
        SetResourceReference(ForegroundProperty, speaking ? "AccentTextFillColorPrimaryBrush" : "TextFillColorTertiaryBrush");
        ToolTip = speaking ? "Stop reading (Ctrl+.)" : "Read this reply aloud";
        AutomationProperties.SetName(this, speaking ? "Stop reading aloud" : "Read aloud");
    }
}
