using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Vision.App.Infrastructure;
using Vision.Core;

namespace Vision.App.Views.Chat;

// MARK: - Attachment cards (Vision for macOS 0.22: ImageCard, FileCard, CardChrome)
//
// What waits in the composer, and what a sent message carried, shows as cards: a picture as a square thumbnail (click to
// enlarge), a folder or file as a card with a document tile showing its type, its name and — on a second line — its size,
// "Folder", or how it will be sent. × shows over a card's corner while it is pointed at (or has the keyboard focus), Delete
// takes a focused card off too, and right-click has the rest. A picture or file the prompt's text names by a line has a dashed
// outline. Each card is one element for screen readers, named for what it is.

/// <summary>What a card does: a click (or Enter), ×, the pencil of a pasted text, and its right-click menu ("-" is a line).</summary>
public sealed class CardActions
{
    public Action? Open { get; init; }
    public Action? Remove { get; init; }
    public Action? Edit { get; init; }
    public IReadOnlyList<(string Header, Action? Run)> Menu { get; init; } = [];
}

/// <summary>The chrome every card shares: the outline (a hairline, or dashed for one named by a line), × on hover, focus and
/// the keyboard, the right-click menu, and one name for screen readers.</summary>
public abstract class AttachmentCard : Grid
{
    /// <summary>A card's height in the composer: a picture is a square of it, a file or folder card a row this tall.</summary>
    public const double CardHeight = 64;
    /// <summary>Under a sent message a file card is a little smaller; pictures stay square.</summary>
    public const double CompactHeight = 50;
    public const double Corner = 12;
    /// <summary>The widest a card's name runs before it is cut in the middle.</summary>
    public const double NameWidth = 220;

    private readonly Button? _remove;
    private readonly Rectangle _outline;
    private bool _dashed;
    protected readonly CardActions Actions;

    protected AttachmentCard(CardActions actions, bool dashed)
    {
        Actions = actions;
        Focusable = true;
        FocusVisualStyle = null;
        Cursor = Cursors.Hand;
        Background = Brushes.Transparent;
        _outline = new Rectangle { RadiusX = Corner, RadiusY = Corner, StrokeThickness = 1, IsHitTestVisible = false };
        SetDashed(dashed);
        if (actions.Menu.Count > 0) ContextMenu = Menu(actions.Menu);
        if (actions.Remove is { } remove)
        {
            _remove = RemoveButton(remove);
            KeyboardNavigation.SetIsTabStop(_remove, false);
        }
        MouseLeftButtonUp += (_, e) =>
        {
            if (e.Handled) return;
            Actions.Open?.Invoke();
            e.Handled = true;
        };
        KeyDown += (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Space)
            {
                Actions.Open?.Invoke();
                e.Handled = true;
            }
            else if (e.Key is Key.Delete or Key.Back && Actions.Remove is { } take)
            {
                take();
                e.Handled = true;
            }
        };
        MouseEnter += (_, _) => ShowRemove();
        MouseLeave += (_, _) => ShowRemove();
        IsKeyboardFocusWithinChanged += (_, _) =>
        {
            ShowRemove();
            DrawOutline();
        };
    }

    /// <summary>Run when the card leaves for good (its item left the tray): what it listens to lets go of it.</summary>
    public Action? Released { get; set; }

    /// <summary>The card is gone for good: <see cref="Released"/>, once.</summary>
    public void Release()
    {
        var released = Released;
        Released = null;
        released?.Invoke();
    }

    /// <summary>Put the outline and × over the content (call once the content is in).</summary>
    protected void FinishChrome()
    {
        Children.Add(_outline);
        if (_remove is not null) Children.Add(_remove);
    }

    /// <summary>A hairline, or dashed for a picture or file the prompt names by a line.</summary>
    protected void SetDashed(bool dashed)
    {
        _dashed = dashed;
        DrawOutline();
    }

    /// <summary>The outline as it is now: the accent, thicker, while the card has the keyboard focus.</summary>
    private void DrawOutline()
    {
        var focused = IsKeyboardFocused;
        _outline.StrokeThickness = focused ? 2 : 1;
        _outline.StrokeDashArray = _dashed && !focused ? new DoubleCollection([4, 3]) : null;
        _outline.SetResourceReference(Shape.StrokeProperty, focused ? "AccentFillColorDefaultBrush" : _dashed ? "TextFillColorTertiaryBrush" : "CardStrokeColorDefaultBrush");
    }

    /// <summary>What a screen reader calls the card (Remove is its own action: the × button, and Delete).</summary>
    protected void SetLabel(string label)
    {
        AutomationProperties.SetName(this, label);
        if (_remove is not null) AutomationProperties.SetName(_remove, "Remove " + label);
    }

    private void ShowRemove()
    {
        if (_remove is null) return;
        _remove.Visibility = IsMouseOver || IsKeyboardFocusWithin ? Visibility.Visible : Visibility.Hidden;
    }

    /// <summary>× over the card's top right corner: a white cross on a dark circle.</summary>
    private static Button RemoveButton(Action remove)
    {
        var circle = new Grid { Width = 17, Height = 17 };
        var disc = new Ellipse { Fill = new SolidColorBrush(Color.FromArgb(0xB3, 0, 0, 0)), StrokeThickness = 1.5 };
        disc.SetResourceReference(Shape.StrokeProperty, "SolidBackgroundFillColorBaseBrush");
        circle.Children.Add(disc);
        var cross = new TextBlock
        {
            Text = Icons.Close, FontSize = 7, Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        cross.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
        circle.Children.Add(cross);
        var button = new Button
        {
            Content = circle, Padding = new Thickness(0), MinWidth = 0, MinHeight = 0, Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, -7, -7, 0), Visibility = Visibility.Hidden, ToolTip = "Remove", Cursor = Cursors.Arrow,
        };
        button.SetResourceReference(StyleProperty, "SubtleButton");
        button.Click += (_, e) =>
        {
            remove();
            e.Handled = true;
        };
        return button;
    }

    /// <summary>A right-click menu: each entry runs its action; "-" is a separator, an entry without one is greyed out.</summary>
    internal static ContextMenu Menu(IEnumerable<(string Header, Action? Run)> entries)
    {
        var menu = new ContextMenu();
        foreach (var (header, run) in entries)
        {
            if (header == "-")
            {
                if (menu.Items.Count > 0 && menu.Items[^1] is not Separator) menu.Items.Add(new Separator());
                continue;
            }
            var item = new MenuItem { Header = header.Replace("_", "__"), IsEnabled = run is not null };
            if (run is not null) item.Click += (_, _) => run();
            menu.Items.Add(item);
        }
        while (menu.Items.Count > 0 && menu.Items[^1] is Separator) menu.Items.RemoveAt(menu.Items.Count - 1);
        return menu;
    }

    protected static TextBlock Glyph(string glyph, double size, string brushKey)
    {
        var block = new TextBlock { Text = glyph, FontSize = size, HorizontalAlignment = HorizontalAlignment.Center };
        block.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
        block.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        return block;
    }

    /// <summary><paramref name="text"/> cut in the middle ("quarterly-rep…-final.pdf") to fit <paramref name="width"/>.</summary>
    internal static string Middle(string text, double width, double fontSize)
    {
        var typeface = new Typeface(SystemFonts.MessageFontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        double Measure(string s) => new FormattedText(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, fontSize,
            Brushes.Black, 1.0).WidthIncludingTrailingWhitespace;
        if (text.Length < 4 || Measure(text) <= width) return text;
        // The most characters kept, half from each end, that fit with the ellipsis.
        int low = 2, high = text.Length - 1;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (Measure(Cut(text, mid)) <= width) low = mid;
            else high = mid - 1;
        }
        return Cut(text, low);
    }

    private static string Cut(string text, int keep)
    {
        var head = (keep + 1) / 2;
        return text[..head] + "…" + text[^(keep - head)..];
    }
}

/// <summary>A picture as a square card: its thumbnail (or why there is none, "Missing" when the file isn't there), a small link badge when the
/// prompt names it by a line, and a spinner while it is being read.</summary>
public sealed class PictureCard : AttachmentCard
{
    private readonly Border _picture;
    private readonly FrameworkElement _placeholder;
    private readonly StackPanel _missing;
    private readonly TextBlock _missingText;
    private readonly Border _badge;
    private readonly Border _reading;
    private readonly bool _named;
    private BitmapSource? _shown;

    public PictureCard(string name, double side, CardActions actions, bool namedByLine, string? path = null) : base(actions, namedByLine)
    {
        _named = namedByLine;
        Width = side;
        Height = side;
        _picture = new Border { CornerRadius = new CornerRadius(Corner) };
        _picture.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
        Children.Add(_picture);
        _placeholder = Glyph(Icons.Picture, 16, "TextFillColorTertiaryBrush");
        _placeholder.VerticalAlignment = VerticalAlignment.Center;
        Children.Add(_placeholder);
        _missing = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        _missing.Children.Add(Glyph(Icons.Picture, 17, "TextFillColorSecondaryBrush"));
        _missingText = new TextBlock { FontSize = 9.5, FontWeight = FontWeights.Medium, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 3, 0, 0) };
        _missingText.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        _missing.Children.Add(_missingText);
        Children.Add(_missing);
        // The link badge at the bottom left: this picture is named by a line in the prompt.
        var link = new TextBlock { Text = Icons.Link, FontSize = 8.5, FontWeight = FontWeights.Bold, Foreground = Brushes.White };
        link.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
        _badge = new Border
        {
            Child = link, Padding = new Thickness(3.5), CornerRadius = new CornerRadius(8), Background = new SolidColorBrush(Color.FromArgb(0x8C, 0, 0, 0)),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(4),
            Visibility = Visibility.Collapsed, IsHitTestVisible = false,
        };
        Children.Add(_badge);
        var spinner = new Spinner { Width = 13, Height = 13, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _reading = new Border { CornerRadius = new CornerRadius(Corner), Background = new SolidColorBrush(Color.FromArgb(0x80, 0, 0, 0)), Child = spinner, Visibility = Visibility.Collapsed };
        Children.Add(_reading);
        FinishChrome();
        PictureName = name;
        FilePath = path;
        SetLabel((namedByLine ? "Picture named in the prompt, " : "Picture ") + name);
        Update(null, null);
    }

    /// <summary>The picture's name (a file's, or a pasted picture's).</summary>
    public string PictureName { get; }

    /// <summary>The file it is, when it is one (a picture named by a line, a sent picture kept with the chat).</summary>
    public string? FilePath { get; }

    /// <summary>Show the thumbnail, or why the picture can't be shown (<paramref name="problem"/>).</summary>
    public void Update(BitmapSource? thumbnail, NamedProblem? problem)
    {
        if (!ReferenceEquals(thumbnail, _shown))
        {
            _shown = thumbnail;
            if (thumbnail is not null)
            {
                var brush = new ImageBrush(thumbnail) { Stretch = Stretch.UniformToFill };
                brush.Freeze();
                _picture.Background = brush;
            }
            else _picture.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
        }
        _placeholder.Visibility = thumbnail is null && problem is null ? Visibility.Visible : Visibility.Collapsed;
        _missing.Visibility = thumbnail is null && problem is not null ? Visibility.Visible : Visibility.Collapsed;
        _missingText.Text = problem switch { NamedProblem.NotFound => "Missing", NamedProblem.TooLarge => "Too large", _ => "Can't show" };
        _badge.Visibility = _named && thumbnail is not null ? Visibility.Visible : Visibility.Collapsed;
        ToolTip = problem is { } why && FilePath is not null ? $"{why.Label()}: {FilePath}"
            : _named ? $"{FilePath}\nNamed in the prompt — sent as a picture with it. Click to enlarge."
            : $"{PictureName} — click to enlarge, right-click to copy or save";
    }

    /// <summary>The spinner over the picture while it is read (text found in it).</summary>
    public void SetReading(bool reading) => _reading.Visibility = reading ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>A folder or file as a card: a document tile with its type (or a folder), the name cut in the middle past 220 px, and
/// under it the size, "Folder", "Not found", or how it will be sent — with a spinner and "Reading…" while it is read.</summary>
public sealed class FileCard : AttachmentCard
{
    private readonly DocumentTile _tile;
    private readonly TextBlock _name;
    private readonly TextBlock _secondary;
    private readonly TextBlock _linkGlyph;
    private readonly Spinner _spinner;
    private readonly double _nameSize;
    private string _tip = "";
    private string? _fullName;

    public FileCard(string name, bool compact, CardActions actions, bool namedByLine) : base(actions, namedByLine)
    {
        var height = compact ? CompactHeight : CardHeight;
        Height = height;
        var surface = new Border { CornerRadius = new CornerRadius(Corner), Padding = compact ? new Thickness(6, 0, 12, 0) : new Thickness(8, 0, 14, 0) };
        surface.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        _tile = new DocumentTile(height - (compact ? 12 : 16)) { VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(_tile);
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(compact ? 8 : 10, 0, 0, 0), MaxWidth = NameWidth };
        _nameSize = compact ? 12 : 13;
        _name = new TextBlock { FontSize = _nameSize, TextTrimming = TextTrimming.CharacterEllipsis };
        _name.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        words.Children.Add(_name);
        var second = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, compact ? 1 : 2, 0, 0) };
        _linkGlyph = new TextBlock { Text = Icons.Link, FontSize = 8.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 3, 0), VerticalAlignment = VerticalAlignment.Center };
        _linkGlyph.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
        _linkGlyph.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        _linkGlyph.Visibility = namedByLine ? Visibility.Visible : Visibility.Collapsed;
        second.Children.Add(_linkGlyph);
        _spinner = new Spinner { Width = 10, Height = 10, Margin = new Thickness(0, 0, 5, 0), Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
        _spinner.SetResourceReference(Spinner.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
        second.Children.Add(_spinner);
        _secondary = new TextBlock { FontSize = compact ? 10.5 : 11, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = NameWidth - 14 };
        second.Children.Add(_secondary);
        words.Children.Add(second);
        row.Children.Add(words);
        if (actions.Edit is { } edit)
        {
            var pencil = new Button
            {
                Content = Icons.Edit, FontSize = 10, MinWidth = 20, MinHeight = 20, Padding = new Thickness(3), Margin = new Thickness(8, 0, -6, 0),
                VerticalAlignment = VerticalAlignment.Center, ToolTip = "View or edit the pasted text",
            };
            pencil.SetResourceReference(StyleProperty, "IconButton");
            AutomationProperties.SetName(pencil, "View or edit the pasted text");
            pencil.Click += (_, e) =>
            {
                edit();
                e.Handled = true;
            };
            row.Children.Add(pencil);
        }
        surface.Child = row;
        Children.Add(surface);
        FinishChrome();
        SetName(name);
    }

    /// <summary>The name, cut in the middle when it is wider than the card allows; the tile shows its type.</summary>
    public void SetName(string name, string? tileLabel = null)
    {
        if (name != _fullName)
        {
            _fullName = name;
            _name.Text = Middle(name, NameWidth, _nameSize);
        }
        var label = tileLabel ?? DocumentTile.LabelFor(name);
        if (_tile.Label != label) _tile.Label = label;
    }

    /// <summary>The second line: the size, "Folder", "Not found" (in the error colour), or how it goes; with a spinner while
    /// it is read.</summary>
    public void SetSecondary(string text, bool missing = false, bool reading = false)
    {
        _secondary.Text = text;
        _secondary.SetResourceReference(TextBlock.ForegroundProperty, missing ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush");
        _name.SetResourceReference(TextBlock.ForegroundProperty, missing ? "TextFillColorSecondaryBrush" : "TextFillColorPrimaryBrush");
        _spinner.Visibility = reading ? Visibility.Visible : Visibility.Collapsed;
        _tile.IsMissing = missing;
    }

    public void SetFolder(bool folder) => _tile.IsFolder = folder;

    /// <summary>The tooltip and what a screen reader calls it.</summary>
    public void Describe(string tooltip, string label)
    {
        if (_tip != tooltip) ToolTip = _tip = tooltip;
        SetLabel(label);
    }
}
