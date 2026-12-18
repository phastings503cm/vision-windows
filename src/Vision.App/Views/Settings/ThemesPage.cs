using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Settings;

/// <summary>Settings › Themes: every colour theme as a small picture of the app in it, grouped from calm to unhinged. A
/// click switches to it (and saves it); Ctrl+Alt+T flips through them from anywhere.</summary>
public sealed class ThemesPage : UserControl
{
    private const double CardMin = 230;
    private const double CardMax = 280;
    private const double Gap = 16;

    private readonly AppConfig _config;
    private readonly StackPanel _page = new() { MaxWidth = 760 };
    private readonly List<WrapPanel> _grids = [];
    private double _cardWidth = CardMax;
    /// <summary>Whether Vision's card was drawn dark (Settings › General's light or dark, or Windows').</summary>
    private bool _builtDark;
    private bool _rebuildPending;

    public ThemesPage(AppModel model) : this(model.Config)
    {
    }

    /// <summary>The page over <paramref name="config"/> alone (the tests make one without an app).</summary>
    internal ThemesPage(AppConfig config)
    {
        _config = config;
        Build();
        Content = Ui.Scroll(_page);
        Loaded += (_, _) =>
        {
            _config.PropertyChanged -= OnConfigChanged;
            _config.PropertyChanged += OnConfigChanged;
            ThemeService.Instance.Changed -= OnThemeChanged;
            ThemeService.Instance.Changed += OnThemeChanged;
        };
        Unloaded += (_, _) =>
        {
            _config.PropertyChanged -= OnConfigChanged;
            ThemeService.Instance.Changed -= OnThemeChanged;
        };
    }

    /// <summary>The theme cards on the page, in catalog order (for the tests).</summary>
    internal IReadOnlyList<RadioButton> Cards => _grids.SelectMany(g => g.Children.OfType<RadioButton>()).ToList();

    private void OnConfigChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(AppConfig.ColorTheme) or nameof(AppConfig.Theme))) return;
        Rebuild();
    }

    /// <summary>Windows went light or dark while the page is open: Vision's card shows the side it now takes.</summary>
    private void OnThemeChanged()
    {
        if (ThemeService.Instance.SystemIsDark != _builtDark) Rebuild();
    }

    private void Rebuild()
    {
        if (_rebuildPending) return; // a light/dark choice changes the setting and the theme: one redraw
        _rebuildPending = true;
        // After the click that chose it has finished; the chosen card keeps the keyboard focus.
        Dispatcher.BeginInvoke(() =>
        {
            _rebuildPending = false;
            var focused = IsKeyboardFocusWithin;
            Build();
            if (focused) Cards.FirstOrDefault(c => c.IsChecked == true)?.Focus();
        });
    }

    /// <summary>(Re)draw the page for the theme chosen now.</summary>
    private void Build()
    {
        _page.Children.Clear();
        _grids.Clear();
        var config = _config;
        var current = ThemeCatalog.Theme(config.ColorTheme);

        // Header: what's chosen, how to flip through them, and the way back to the default.
        var header = new DockPanel { LastChildFill = true };
        if (current.Id != ThemeCatalog.DefaultId)
        {
            var reset = Ui.Button("Reset to Vision", () => config.ColorTheme = ThemeCatalog.DefaultId);
            reset.VerticalAlignment = VerticalAlignment.Top;
            reset.Margin = new Thickness(12, 4, 0, 0);
            DockPanel.SetDock(reset, Dock.Right);
            header.Children.Add(reset);
        }
        var intro = Ui.Secondary($"Now: {current.Name}. Fifteen themes, from calm to unhinged. Press Ctrl+Alt+T anywhere to flip " +
                                 "through them with the arrow keys, like VS Code's theme picker.", 13);
        intro.Margin = new Thickness(0, 4, 0, 0);
        header.Children.Add(Ui.Stack(Ui.Title("Color Theme"), intro));
        _page.Children.Add(header);

        var systemDark = _builtDark = ThemeService.Instance.SystemIsDark;
        foreach (var level in ThemeWildnessText.All)
        {
            var heading = new WrapPanel { Margin = new Thickness(0, 22, 0, 10) };
            var label = Ui.Subtitle(level.Label());
            label.VerticalAlignment = VerticalAlignment.Center;
            label.Margin = new Thickness(0, 0, 8, 0);
            heading.Children.Add(label);
            var meter = ThemeVisuals.WildnessMeter(level);
            meter.Margin = new Thickness(0, 1, 8, 0);
            heading.Children.Add(meter);
            var blurb = Ui.Secondary(level.Blurb(), 13);
            blurb.VerticalAlignment = VerticalAlignment.Center;
            heading.Children.Add(blurb);
            _page.Children.Add(heading);

            var grid = new WrapPanel { Margin = new Thickness(0, 0, -Gap, 0) };
            foreach (var theme in ThemeCatalog.Themes(level))
                grid.Children.Add(Card(theme, theme.IsDark(systemDark), theme.Id == current.Id));
            grid.SizeChanged += (_, e) => { if (e.WidthChanged) Fit(e.NewSize.Width); };
            _grids.Add(grid);
            _page.Children.Add(grid);
        }
        foreach (var grid in _grids) foreach (FrameworkElement card in grid.Children) card.Width = _cardWidth;
    }

    /// <summary>As many cards across as fit at 230 or more, each at most 280 wide.</summary>
    private void Fit(double width)
    {
        if (width <= 0) return;
        var columns = Math.Max(1, (int)Math.Floor(width / (CardMin + Gap)));
        var card = Math.Floor(Math.Min(CardMax, width / columns - Gap));
        if (Math.Abs(card - _cardWidth) < 0.5) return;
        _cardWidth = card;
        foreach (var grid in _grids) foreach (FrameworkElement child in grid.Children) child.Width = card;
    }

    /// <summary>One theme: its picture, its name in its own typeface, light or dark, and a line about it. A radio button, so
    /// a screen reader says which is chosen and the arrow keys move between them.</summary>
    private RadioButton Card(AppTheme theme, bool dark, bool selected)
    {
        var accent = ThemeService.Solid(theme.Accent.Value(dark));

        var picture = ThemeVisuals.Preview(theme, dark);
        var shadow = new DropShadowEffect { Color = Colors.Black, Opacity = 0.08, BlurRadius = 3, ShadowDepth = 2, Direction = 270 };
        var framed = new Grid { Effect = shadow };
        framed.Children.Add(picture);
        var outline = new Border
        {
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(selected ? 2.5 : 1),
            IsHitTestVisible = false,
        };
        if (selected) outline.BorderBrush = accent;
        else outline.SetResourceReference(Border.BorderBrushProperty, "DividerStrokeColorDefaultBrush");
        framed.Children.Add(outline);

        var name = new TextBlock
        {
            Text = theme.Name, FontSize = 13, FontWeight = FontWeights.SemiBold, FontFamily = ThemeService.FontFor(theme.Typeface),
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
        };
        name.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        var tag = Ui.Text(ThemeVisuals.AppearanceTag(theme), 11, brushKey: "TextFillColorTertiaryBrush", wrap: false);
        tag.VerticalAlignment = VerticalAlignment.Center;
        tag.Margin = new Thickness(6, 0, 0, 0);
        var nameRow = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(tag, Dock.Right);
        nameRow.Children.Add(tag);
        var title = new StackPanel { Orientation = Orientation.Horizontal };
        title.Children.Add(name);
        if (selected)
        {
            var check = Ui.Glyph(Icons.Completed, 13, "AccentTextFillColorPrimaryBrush");
            check.Margin = new Thickness(6, 0, 0, 0);
            title.Children.Add(check);
        }
        nameRow.Children.Add(title);

        var blurb = Ui.Secondary(theme.Blurb);
        blurb.LineHeight = 16;
        blurb.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        blurb.Height = 32; // two lines, kept even for a one-line blurb, so the cards line up
        blurb.TextTrimming = TextTrimming.WordEllipsis;
        blurb.Margin = new Thickness(0, 4, 0, 0);

        var body = new StackPanel();
        body.Children.Add(framed);
        body.Children.Add(nameRow);
        body.Children.Add(blurb);

        var card = new RadioButton
        {
            GroupName = "ColorTheme",
            IsChecked = selected,
            Content = body,
            Tag = theme.Id,
            Margin = new Thickness(0, 0, Gap, Gap),
            Cursor = Cursors.Hand,
            Template = PlainTemplate,
            Width = _cardWidth,
            ToolTip = $"{theme.Name} — {ThemeVisuals.AppearanceTag(theme)}",
        };
        AutomationProperties.SetName(card, $"{theme.Name}, {theme.Wildness.Label()}: {theme.Blurb}");
        card.MouseEnter += (_, _) => { shadow.Opacity = 0.22; shadow.BlurRadius = 8; };
        card.MouseLeave += (_, _) => { shadow.Opacity = 0.08; shadow.BlurRadius = 3; };
        card.Checked += (_, _) => Choose(theme);
        return card;
    }

    /// <summary>Make <paramref name="theme"/> the app's (saved; ThemeService follows the setting).</summary>
    internal void Choose(AppTheme theme)
    {
        if (_config.ColorTheme == theme.Id) return;
        _config.ColorTheme = theme.Id;
    }

    /// <summary>A radio button that is only its content (the card draws its own selection).</summary>
    private static readonly ControlTemplate PlainTemplate = MakePlainTemplate();

    private static ControlTemplate MakePlainTemplate()
    {
        var template = new ControlTemplate(typeof(RadioButton))
        {
            VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)),
        };
        template.Seal();
        return template;
    }
}
