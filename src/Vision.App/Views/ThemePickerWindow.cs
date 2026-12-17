using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views;

/// <summary>The Color Theme quick picker (Ctrl+Alt+T, View › Color Theme…), like VS Code's "Preferences: Color Theme": type
/// to filter, Up and Down preview each theme on the whole app, Enter keeps it, Esc goes back to the one you had. A click on
/// a theme keeps it too; clicking away is the same as Esc.</summary>
public sealed class ThemePickerWindow : Window
{
    private readonly AppConfig _config;
    private readonly ThemeService _themes;
    private readonly TextBox _query = new()
    {
        FontSize = 14,
        BorderThickness = new Thickness(0),
        Background = Brushes.Transparent,
        Padding = new Thickness(2, 4, 2, 4),
        VerticalContentAlignment = VerticalAlignment.Center,
    };
    private readonly StackPanel _list = new() { Margin = new Thickness(0, 0, 0, 8) };
    private readonly ScrollViewer _scroller = new()
    {
        Height = 400,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        Focusable = false,
    };
    /// <summary>The rows on screen, by theme id, with their highlight layer.</summary>
    private readonly Dictionary<string, (FrameworkElement Row, Border Highlight)> _rows = new(StringComparer.Ordinal);
    private readonly List<string> _order = [];
    private string? _highlighted;
    private bool _done;

    public ThemePickerWindow(AppConfig config) : this(config, ThemeService.Instance)
    {
    }

    /// <summary>A picker over <paramref name="themes"/> (the tests give their own).</summary>
    internal ThemePickerWindow(AppConfig config, ThemeService themes)
    {
        _config = config;
        _themes = themes;
        Title = "Color Theme";
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;

        // The search field, with the palette before it.
        var palette = Ui.Glyph(Icons.Palette, 15);
        palette.Margin = new Thickness(0, 0, 8, 0);
        Placeholder.SetText(_query, "Select Color Theme (Up/Down Keys to Preview)");
        // The card's colour shows through the field while it's typed in (Fluent's text box paints its own fill then).
        _query.Resources["TextControlBackgroundFocused"] = Brushes.Transparent;
        _query.Resources["TextControlBackgroundPointerOver"] = Brushes.Transparent;
        AutomationProperties.SetName(_query, "Select Color Theme");
        var search = new DockPanel { Margin = new Thickness(12, 8, 12, 8) };
        DockPanel.SetDock(palette, Dock.Left);
        search.Children.Add(palette);
        search.Children.Add(_query);
        _query.TextChanged += (_, _) => QueryChanged();
        _query.PreviewKeyDown += OnKey;

        _scroller.Content = _list;

        // The footer: the keys, Cancel and Keep.
        var keys = new TextBlock { Text = "↑↓ preview · Enter keep · Esc cancel", VerticalAlignment = VerticalAlignment.Center };
        keys.SetResourceReference(StyleProperty, "MetaText");
        var cancel = Ui.Button("Cancel", Cancel);
        var keep = Ui.Button("Keep", Commit, accent: true);
        keep.IsDefault = true;
        var buttons = Ui.Buttons(cancel, keep);
        var footer = new DockPanel { Margin = new Thickness(12, 10, 10, 10) };
        DockPanel.SetDock(buttons, Dock.Right);
        footer.Children.Add(buttons);
        footer.Children.Add(keys);

        var layout = new DockPanel();
        DockPanel.SetDock(search, Dock.Top);
        layout.Children.Add(search);
        var top = Ui.Divider();
        DockPanel.SetDock(top, Dock.Top);
        layout.Children.Add(top);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        var bottom = Ui.Divider();
        DockPanel.SetDock(bottom, Dock.Bottom);
        layout.Children.Add(bottom);
        layout.Children.Add(_scroller);

        var card = new Border
        {
            Child = layout,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(12), // room for the shadow
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 18, ShadowDepth = 4, Direction = 270, Opacity = 0.28 },
        };
        card.SetResourceReference(Border.BackgroundProperty, "ComposerBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        Content = card;
        Width = 540 + 24; // the card is 540 wide

        _highlighted = config.ColorTheme;
        Render();

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            Cancel();
            e.Handled = true;
        };
        Loaded += (_, _) =>
        {
            _query.Focus();
            Keyboard.Focus(_query);
            ScrollToHighlight();
        };
        // Clicking away is Esc: the app goes back to the theme you had.
        Deactivated += (_, _) =>
        {
            if (!_done) Dispatcher.BeginInvoke(Cancel);
        };
        Closed += (_, _) =>
        {
            if (_done) return;
            _done = true;
            _themes.Preview(null);
        };
    }

    /// <summary>The theme the list is on (Enter keeps it).</summary>
    internal string? Highlighted => _highlighted;

    /// <summary>What's typed in the search field.</summary>
    internal string Query
    {
        get => _query.Text;
        set => _query.Text = value;
    }

    /// <summary>The themes the list shows now, top to bottom.</summary>
    internal IReadOnlyList<string> Shown => _order;

    /// <summary>Whether the list says nothing matches.</summary>
    internal bool ShowsNothing { get; private set; }

    /// <summary>Show it over <paramref name="owner"/>: centred across it, a little below its top.</summary>
    public void ShowOver(Window owner)
    {
        Owner = owner;
        var origin = new Point(owner.Left, owner.Top);
        var width = owner.ActualWidth;
        if (PresentationSource.FromVisual(owner) is { CompositionTarget: { } target })
        {
            // The client area's top left in device-independent pixels (Left and Top are the restored spot when maximised).
            origin = target.TransformFromDevice.Transform(owner.PointToScreen(new Point(0, 0)));
            if (owner.Content is FrameworkElement content && content.ActualWidth > 0) width = content.ActualWidth;
        }
        Left = origin.X + Math.Max(0, (width - Width) / 2);
        Top = origin.Y + 36;
        Show();
        Activate();
    }

    // MARK: - Keys

    private void OnKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Up:
                Move(-1);
                e.Handled = true;
                break;
            case Key.Down:
                Move(1);
                e.Handled = true;
                break;
            case Key.Enter:
                Commit();
                e.Handled = true;
                break;
            case Key.Escape:
                Cancel();
                e.Handled = true;
                break;
        }
    }

    /// <summary>The next (1) or previous (-1) theme in the list, wrapping round, shown on the app at once.</summary>
    internal void Move(int step)
    {
        var list = ThemeCatalog.Search(_query.Text);
        if (list.Count == 0) return;
        var index = -1;
        for (var i = 0; i < list.Count; i++)
            if (list[i].Id == _highlighted) index = i;
        if (index < 0) index = step > 0 ? -1 : list.Count;
        Preview(list[((index + step) % list.Count + list.Count) % list.Count].Id);
    }

    /// <summary>Show <paramref name="id"/> on the app (nothing to preview when it's the saved one) and highlight it.</summary>
    private void Preview(string id)
    {
        _highlighted = id;
        _themes.Preview(id == _config.ColorTheme ? null : ThemeCatalog.Theme(id));
        UpdateHighlight();
        ScrollToHighlight();
    }

    /// <summary>Keep the highlighted theme (saved), and close.</summary>
    internal void Commit()
    {
        if (_done) return;
        _done = true;
        if (_highlighted is { } id && ThemeCatalog.All.Any(t => t.Id == id)) _config.ColorTheme = id;
        _themes.Preview(null);
        CloseQuietly();
    }

    /// <summary>Go back to the theme you had, and close.</summary>
    internal void Cancel()
    {
        if (_done) return;
        _done = true;
        _themes.Preview(null);
        CloseQuietly();
    }

    private void CloseQuietly()
    {
        try
        {
            Close();
        }
        catch (InvalidOperationException)
        {
            // Already closing.
        }
    }

    // MARK: - The list

    private void QueryChanged()
    {
        Render();
        // The first match is the one Enter keeps, and it shows at once.
        var results = ThemeCatalog.Search(_query.Text);
        if (results.Count > 0 && results.All(t => t.Id != _highlighted)) Preview(results[0].Id);
        else ScrollToHighlight();
    }

    /// <summary>The matching themes, grouped by level, calm first.</summary>
    private void Render()
    {
        _list.Children.Clear();
        _rows.Clear();
        _order.Clear();
        var results = ThemeCatalog.Search(_query.Text);
        var dark = _themes.SystemIsDark;
        foreach (var level in ThemeWildnessText.All)
        {
            var themes = results.Where(t => t.Wildness == level).ToList();
            if (themes.Count == 0) continue;
            var label = Ui.Text(level.Label().ToUpperInvariant(), 10, FontWeights.SemiBold, "TextFillColorSecondaryBrush", wrap: false);
            label.VerticalAlignment = VerticalAlignment.Center;
            label.Margin = new Thickness(0, 0, 6, 0);
            var header = Ui.Stack(Orientation.Horizontal, label, ThemeVisuals.WildnessMeter(level));
            header.Margin = new Thickness(12, 10, 12, 4);
            _list.Children.Add(header);
            foreach (var theme in themes) _list.Children.Add(Row(theme, theme.IsDark(dark)));
        }
        ShowsNothing = results.Count == 0;
        if (ShowsNothing)
        {
            var nothing = Ui.Secondary($"No theme matches “{_query.Text}”", 13);
            nothing.Margin = new Thickness(16);
            _list.Children.Add(nothing);
        }
        UpdateHighlight();
    }

    private FrameworkElement Row(AppTheme theme, bool dark)
    {
        var name = new TextBlock
        {
            Text = theme.Name, FontSize = 13, FontWeight = FontWeights.Medium, FontFamily = ThemeService.FontFor(theme.Typeface),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 10, 0),
        };
        name.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        var blurb = Ui.Text(theme.Blurb, 11, brushKey: "TextFillColorSecondaryBrush", wrap: false);
        blurb.VerticalAlignment = VerticalAlignment.Center;
        var line = new Grid();
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var dots = ThemeVisuals.SwatchDots(theme, dark);
        line.Children.Add(dots);
        Grid.SetColumn(name, 1);
        line.Children.Add(name);
        Grid.SetColumn(blurb, 2);
        line.Children.Add(blurb);
        if (theme.Id == _config.ColorTheme)
        {
            var current = Ui.Text("current", 11, brushKey: "TextFillColorTertiaryBrush", wrap: false);
            current.VerticalAlignment = VerticalAlignment.Center;
            current.Margin = new Thickness(6, 0, 0, 0);
            Grid.SetColumn(current, 3);
            line.Children.Add(current);
        }

        // The highlight: the accent at 18 %, under the row's text.
        var highlight = new Border { Opacity = 0.18, Visibility = Visibility.Hidden };
        highlight.SetResourceReference(Border.BackgroundProperty, "AccentFillColorDefaultBrush");
        var cell = new Grid { Background = Brushes.Transparent, Cursor = Cursors.Hand };
        cell.Children.Add(highlight);
        cell.Children.Add(new Border { Padding = new Thickness(12, 6, 12, 6), Child = line });
        AutomationProperties.SetName(cell, $"{theme.Name}: {theme.Blurb}");
        cell.MouseLeftButtonUp += (_, e) =>
        {
            Preview(theme.Id);
            Commit();
            e.Handled = true;
        };
        _rows[theme.Id] = (cell, highlight);
        _order.Add(theme.Id);
        return cell;
    }

    private void UpdateHighlight()
    {
        foreach (var (id, (_, highlight)) in _rows)
            highlight.Visibility = id == _highlighted ? Visibility.Visible : Visibility.Hidden;
    }

    /// <summary>The highlighted theme in the middle of the list.</summary>
    private void ScrollToHighlight()
    {
        if (_highlighted is null || !_rows.TryGetValue(_highlighted, out var row)) return;
        void Centre()
        {
            if (row.Row.ActualHeight <= 0 || !_list.IsAncestorOf(row.Row)) return;
            var y = row.Row.TransformToAncestor(_list).Transform(new Point(0, 0)).Y;
            var offset = y + row.Row.ActualHeight / 2 - _scroller.ViewportHeight / 2;
            _scroller.ScrollToVerticalOffset(Math.Clamp(offset, 0, Math.Max(0, _scroller.ExtentHeight - _scroller.ViewportHeight)));
        }
        if (row.Row.ActualHeight > 0) Centre();
        else Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, Centre);
    }
}
