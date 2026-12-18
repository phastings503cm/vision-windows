using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.App.Model.Voice;

namespace Vision.App.Views.Chat;

/// <summary>The speaker beside a finished reply: reads it aloud, or stops. While its reply is the one being read it shows a
/// pulsing stop in the accent colour. Vision for macOS's ReadAloudButton.</summary>
public sealed class ReadAloudButton : Button
{
    public static readonly DependencyProperty IsReadingProperty = DependencyProperty.Register(
        nameof(IsReading), typeof(bool), typeof(ReadAloudButton), new PropertyMetadata(false));

    /// <summary>True while this button's reply is being read: the row keeps the button in view while it is.</summary>
    public bool IsReading
    {
        get => (bool)GetValue(IsReadingProperty);
        private set => SetValue(IsReadingProperty, value);
    }

    private readonly SpeechReader _reader;
    private readonly TextBlock _glyph;

    public ReadAloudButton() : this(SpeechReader.Shared) { }

    public ReadAloudButton(SpeechReader reader)
    {
        _reader = reader;
        SetResourceReference(StyleProperty, "SubtleButton");
        Padding = new Thickness(6, 1, 6, 1);
        Focusable = false;
        _glyph = new TextBlock { Text = Icons.Volume, VerticalAlignment = VerticalAlignment.Center };
        _glyph.SetResourceReference(StyleProperty, "Glyph");
        _glyph.FontSize = 11;
        Content = _glyph;
        // Weakly: rows are recycled and come and go; the reader lives as long as the app.
        PropertyChangedEventManager.AddHandler(_reader, (_, _) => Update(), nameof(SpeechReader.Speaking));
        DataContextChanged += (_, _) => Update();
        Update();
    }

    private string? Reply => DataContext is MessageEntryVM { IsAssistant: true } message ? message.Text : null;

    protected override void OnClick()
    {
        base.OnClick();
        if (Reply is { } text) _reader.Toggle(text);
    }

    private void Update()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(Update);
            return;
        }
        var reading = Reply is { } text && _reader.Speaking == text;
        if (reading == IsReading && ToolTip is not null) return;
        IsReading = reading;
        _glyph.Text = reading ? Icons.Stop : Icons.Volume;
        _glyph.SetResourceReference(TextBlock.ForegroundProperty, reading ? "AccentTextFillColorPrimaryBrush" : "TextFillColorTertiaryBrush");
        ToolTip = reading ? "Stop reading (Ctrl+.)" : "Read aloud";
        AutomationProperties.SetName(this, reading ? "Stop reading aloud" : "Read aloud");
        if (reading)
            _glyph.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0.4, TimeSpan.FromSeconds(0.7)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
        else
            _glyph.BeginAnimation(OpacityProperty, null);
    }
}

/// <summary>Read Aloud in a finished reply's right-click menu.</summary>
public static class ReadAloudMenu
{
    /// <summary>"Read Aloud" ("Stop Reading" while it is the one being read) for a finished reply; nothing for anything else.</summary>
    public static void AddTo(ContextMenu menu, object? row)
    {
        if (row is not MessageEntryVM { IsAssistant: true, IsStreaming: false } reply || string.IsNullOrWhiteSpace(reply.Text)) return;
        var reader = SpeechReader.Shared;
        var item = new MenuItem { Header = reader.Speaking == reply.Text ? "Stop Reading" : "Read Aloud" };
        item.Click += (_, _) => reader.Toggle(reply.Text);
        menu.Items.Add(new Separator());
        menu.Items.Add(item);
    }
}
