using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Vision.App.Infrastructure;
using Vision.App.Model.Voice;
using Vision.Core;

namespace Vision.App.Views.Chat;

/// <summary>Above the prompt while voice input listens: a pulsing microphone, the level, how long it has listened, and Stop.
/// When listening couldn't start, the reason, with a way into the Windows Settings page that fixes it. Nothing otherwise. It
/// reads the controller itself, so the meter's updates redraw this bar alone, not the chat. Vision for macOS's DictationBar.</summary>
public sealed class DictationBar : UserControl
{
    private readonly DictationController _dictation;

    // Listening.
    private readonly Border _listening = new() { CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 0, 6) };
    private readonly Ellipse _dot = new() { Width = 20, Height = 20 };
    private readonly Grid _mic = new() { Width = 20, Height = 20, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly Rectangle[] _bars = new Rectangle[5];
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
    private readonly TextBlock _clock = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
    private readonly TextBlock _hint = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Button _stop = new() { Padding = new Thickness(8, 2, 8, 2), VerticalAlignment = VerticalAlignment.Center };
    private readonly DispatcherTimer _clockTimer;
    private bool _pulsing;

    // A problem.
    private readonly Border _problem = new() { CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 0, 6) };
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _settings = new() { Content = "Open Windows Settings", Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };

    public DictationBar() : this(DictationController.Shared) { }

    public DictationBar(DictationController dictation)
    {
        _dictation = dictation;
        _clockTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => ShowClock(), Dispatcher);
        _clockTimer.Stop();
        BuildListening();
        BuildProblem();
        var root = new Grid();
        root.Children.Add(_listening);
        root.Children.Add(_problem);
        Content = root;
        PropertyChangedEventManager.AddHandler(_dictation, OnChanged, "");
        Unloaded += (_, _) => _clockTimer.Stop();
        Loaded += (_, _) => Update();
        Update();
    }

    private void BuildListening()
    {
        // The look every bar above the composer shares, tinted: it is listening.
        StatusStrip.Apply(_listening, "SystemFillColorCriticalBackgroundBrush");
        AutomationProperties.SetName(_listening, "Listening");
        var dock = new DockPanel { LastChildFill = true };

        // Right: the hint, then Stop.
        var stopLabel = new StackPanel { Orientation = Orientation.Horizontal };
        var stopGlyph = Ui.Glyph(Icons.Stop, 10, "SystemFillColorCriticalBrush");
        stopGlyph.Margin = new Thickness(0, 0, 5, 0);
        stopLabel.Children.Add(stopGlyph);
        stopLabel.Children.Add(new TextBlock { Text = "Stop", FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center });
        _stop.Content = stopLabel;
        _stop.ToolTip = "Stop listening (Ctrl+Shift+Space or Esc)";
        AutomationProperties.SetName(_stop, "Stop listening");
        _stop.Click += (_, _) => _dictation.Stop();
        DockPanel.SetDock(_stop, Dock.Right);
        dock.Children.Add(_stop);
        _hint.SetResourceReference(StyleProperty, "MetaText");
        _hint.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorTertiaryBrush");
        DockPanel.SetDock(_hint, Dock.Right);
        dock.Children.Add(_hint);

        // Left: the microphone in its circle, the meter, what it's doing, the time.
        var glyph = Ui.Glyph(Icons.Microphone, 11, "TextOnAccentFillColorPrimaryBrush");
        glyph.Foreground = Brushes.White;
        glyph.HorizontalAlignment = HorizontalAlignment.Center;
        _mic.Children.Add(_dot);
        _mic.Children.Add(glyph);
        AutomationProperties.SetName(_mic, "Microphone");
        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(_mic);
        var meter = new StackPanel { Orientation = Orientation.Horizontal, Height = 14, VerticalAlignment = VerticalAlignment.Center };
        for (var i = 0; i < _bars.Length; i++)
        {
            var bar = new Rectangle
            {
                Width = 3, Height = 3, RadiusX = 1.5, RadiusY = 1.5, Opacity = 0.85,
                Margin = new Thickness(i == 0 ? 0 : 2, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            };
            bar.SetResourceReference(Shape.FillProperty, "SystemFillColorCriticalBrush");
            _bars[i] = bar;
            meter.Children.Add(bar);
        }
        left.Children.Add(meter);
        _status.SetResourceReference(StyleProperty, "MetaText");
        left.Children.Add(_status);
        _clock.SetResourceReference(StyleProperty, "MetaText");
        System.Windows.Documents.Typography.SetNumeralAlignment(_clock, FontNumeralAlignment.Tabular);
        left.Children.Add(_clock);
        dock.Children.Add(left);
        _listening.Child = dock;
    }

    private void BuildProblem()
    {
        StatusStrip.Apply(_problem, StatusStrip.Surface);
        var dock = new DockPanel { LastChildFill = true };
        var dismiss = new Button { Content = Icons.Close, FontSize = 8, MinWidth = 20, MinHeight = 20, Padding = new Thickness(3), Margin = new Thickness(6, 0, 0, 0),
                                   VerticalAlignment = VerticalAlignment.Center, ToolTip = "Dismiss" };
        dismiss.SetResourceReference(StyleProperty, "IconButton");
        AutomationProperties.SetName(dismiss, "Dismiss");
        dismiss.Click += (_, _) => _dictation.Dismiss();
        DockPanel.SetDock(dismiss, Dock.Right);
        dock.Children.Add(dismiss);
        _settings.Click += (_, _) =>
        {
            if (_dictation.ErrorSettingsUri is { } uri) ShellIntegration.Open(uri);
        };
        DockPanel.SetDock(_settings, Dock.Right);
        dock.Children.Add(_settings);
        var glyph = Ui.Glyph(Icons.MicrophoneOff, 13, "SystemFillColorCriticalBrush");
        glyph.Margin = new Thickness(0, 0, 8, 0);
        glyph.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(glyph, Dock.Left);
        dock.Children.Add(glyph);
        _message.FontSize = 12;
        dock.Children.Add(_message);
        _problem.Child = dock;
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnChanged(sender, e));
            return;
        }
        if (e.PropertyName == nameof(DictationController.Level)) ShowLevel();
        else Update();
    }

    private void Update()
    {
        var dictation = _dictation;
        if (dictation.IsActive)
        {
            Visibility = Visibility.Visible;
            _listening.Visibility = Visibility.Visible;
            _problem.Visibility = Visibility.Collapsed;
            var listening = dictation.Phase == DictationPhase.Listening;
            _dot.SetResourceReference(Shape.FillProperty, dictation.Phase == DictationPhase.Finishing ? "TextFillColorSecondaryBrush" : "SystemFillColorCriticalBrush");
            Pulse(listening);
            _status.Text = dictation.Phase switch
            {
                DictationPhase.Starting => "Starting…",
                DictationPhase.Finishing => "Finishing…",
                _ => dictation.IsOnDevice ? "Listening" : "Listening (Microsoft's servers)",
            };
            _hint.Text = dictation.SendsByItself ? "sends when you stop · Esc to stop" : "Esc or Ctrl+Shift+Space to stop";
            _stop.IsEnabled = dictation.Phase != DictationPhase.Finishing;
            ShowClock();
            if (dictation.StartedAt is not null) _clockTimer.Start();
            else _clockTimer.Stop();
            ShowLevel();
            return;
        }
        _clockTimer.Stop();
        Pulse(false);
        _listening.Visibility = Visibility.Collapsed;
        if (dictation.ErrorMessage is { } message)
        {
            Visibility = Visibility.Visible;
            _problem.Visibility = Visibility.Visible;
            _message.Text = message;
            _settings.Visibility = dictation.ErrorSettingsUri is null ? Visibility.Collapsed : Visibility.Visible;
            return;
        }
        _problem.Visibility = Visibility.Collapsed;
        Visibility = Visibility.Collapsed;
    }

    /// <summary>The microphone pulses while it listens.</summary>
    private void Pulse(bool on)
    {
        if (on == _pulsing) return;
        _pulsing = on;
        if (on)
        {
            var pulse = new DoubleAnimation(1, 0.45, TimeSpan.FromSeconds(0.6)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
            _mic.BeginAnimation(OpacityProperty, pulse);
        }
        else
        {
            _mic.BeginAnimation(OpacityProperty, null);
            _mic.Opacity = 1;
        }
    }

    /// <summary>Five bars that rise with the voice (the middle ones highest).</summary>
    private void ShowLevel()
    {
        var level = _dictation.Phase == DictationPhase.Listening ? _dictation.Level : 0;
        for (var i = 0; i < _bars.Length; i++)
        {
            var height = DictationMeter.BarHeight(level, i);
            var grow = new DoubleAnimation(height, TimeSpan.FromMilliseconds(80)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } };
            _bars[i].BeginAnimation(HeightProperty, grow);
        }
    }

    private void ShowClock()
    {
        _clock.Text = _dictation.StartedAt is { } started ? DictationClock.Elapsed((DateTimeOffset.UtcNow - started).TotalSeconds) : "";
        _clock.Visibility = _dictation.StartedAt is null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>For the self-test: what the bar says.</summary>
    internal string SelfTestText => _listening.Visibility == Visibility.Visible ? $"{_status.Text} {_clock.Text} · {_hint.Text}" : _message.Text;
}
