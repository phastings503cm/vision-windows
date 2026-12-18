using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Vision.App.Views.Chat;

/// <summary>What waits to go out with the next message, above the prompt (Vision for macOS 0.22: ComposerTray): one row of
/// cards as tall as a card, scrolling sideways (the wheel scrolls it) with no scroll bar; when it holds more than fit, the last
/// 28 px fade out at the right, so the cards past the edge are seen to be there. The box grows by one fixed step when the first
/// card arrives, and doesn't move while thumbnails load.</summary>
public sealed class ComposerTray : Grid
{
    /// <summary>How far the fade reaches in from the right edge.</summary>
    public const double Fade = 28;

    /// <summary>The row's height: a card, and room above it for the × that sits over its corner.</summary>
    public const double RowHeight = AttachmentCard.CardHeight + 8;

    private readonly ScrollViewer _scroller;
    private readonly StackPanel _row;
    /// <summary>Each item's card, kept while the item is in the tray (so a thumbnail isn't decoded again).</summary>
    private readonly Dictionary<object, FrameworkElement> _cards = new(ReferenceEqualityComparer.Instance);

    public ComposerTray()
    {
        Height = RowHeight;
        _row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(1, 7, 7, 1), VerticalAlignment = VerticalAlignment.Top };
        _scroller = new ScrollViewer
        {
            Content = _row,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
            CanContentScroll = false,
        };
        Children.Add(_scroller);
        _scroller.ScrollChanged += (_, _) => UpdateFade();
        SizeChanged += (_, _) => UpdateFade();
        // The wheel scrolls the row sideways.
        _scroller.PreviewMouseWheel += (_, e) =>
        {
            if (_scroller.ExtentWidth <= _scroller.ViewportWidth + 1) return;
            _scroller.ScrollToHorizontalOffset(_scroller.HorizontalOffset - e.Delta);
            e.Handled = true;
        };
    }

    /// <summary>The items shown, in order.</summary>
    public IReadOnlyList<object> Items { get; private set; } = [];

    /// <summary>The cards shown, in order (the self-test measures them).</summary>
    public IEnumerable<FrameworkElement> Cards => _row.Children.OfType<FrameworkElement>();

    /// <summary>Show <paramref name="items"/> in this order: a card already made for an item is kept, one for a new item is made
    /// by <paramref name="build"/>, and the cards of items gone are dropped.</summary>
    public void Show(IReadOnlyList<object> items, Func<object, FrameworkElement> build)
    {
        Items = items;
        var keep = new HashSet<object>(items, ReferenceEqualityComparer.Instance);
        foreach (var gone in _cards.Keys.Where(k => !keep.Contains(k)).ToList())
        {
            if (_cards.Remove(gone, out var card)) (card as AttachmentCard)?.Release();
        }
        var focused = _row.IsKeyboardFocusWithin;
        _row.Children.Clear();
        for (var i = 0; i < items.Count; i++)
        {
            if (!_cards.TryGetValue(items[i], out var card)) _cards[items[i]] = card = build(items[i]);
            card.Margin = new Thickness(0, 0, i == items.Count - 1 ? 0 : 8, 0);
            card.VerticalAlignment = VerticalAlignment.Top;
            _row.Children.Add(card);
        }
        Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        // A card taken off with the keyboard hands the focus to its neighbour, not to nowhere.
        if (focused && _row.Children.Count > 0 && !_row.IsKeyboardFocusWithin) Keyboard.Focus(_row.Children[^1] as IInputElement);
        Dispatcher.BeginInvoke(UpdateFade, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>The card shown for <paramref name="item"/>, if it is in the tray.</summary>
    public FrameworkElement? CardOf(object item) => _cards.GetValueOrDefault(item);

    /// <summary>Wider cards than tray fade out at the right edge; scrolled to the end, the last card sits clear of the fade.</summary>
    private void UpdateFade()
    {
        // (The extent without the room this adds at the end, so adding it never flips the answer.)
        var overflows = _scroller.ExtentWidth - (_row.Margin.Right - 7) > _scroller.ViewportWidth + 1;
        var width = Math.Max(1, ActualWidth);
        var margin = new Thickness(1, 7, overflows ? 7 + Fade : 7, 1);
        if (_row.Margin != margin) _row.Margin = margin;
        if (!overflows)
        {
            _scroller.OpacityMask = null;
            return;
        }
        var mask = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        mask.GradientStops.Add(new GradientStop(Colors.Black, 0));
        mask.GradientStops.Add(new GradientStop(Colors.Black, Math.Max(0, 1 - Fade / width)));
        mask.GradientStops.Add(new GradientStop(Colors.Transparent, 1));
        mask.Freeze();
        _scroller.OpacityMask = mask;
    }
}
