using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Vision.App.Views.Skills;

namespace Vision.App.Views.Wizard;

// MARK: - The model step's list: built as it scrolls, tool-capable worked out once, a filter for long lists
//
// A server that reports hundreds of models (OpenRouter, a big LM Studio library) made the step build a row for every one, and
// work out each row's "tools" badge on every redraw. The list is virtualized now, the badges are worked out once when the list
// arrives, and above 30 models a filter narrows it: every word typed must be in the id, in any case. (Vision for macOS 0.22,
// SetupWizard.)

public sealed partial class SetupWizardWindow
{
    /// <summary>Above this many models the step offers a filter.</summary>
    public const int FilterAbove = 30;

    /// <summary>One row: the id, and whether its family reliably calls tools.</summary>
    internal sealed record ModelChoice(string Id, bool Tools);

    /// <summary>The list the badges were worked out for, and its rows.</summary>
    private List<string>? _choicesFor;
    private List<ModelChoice> _choices = [];
    private string _modelFilter = "";

    /// <summary>The rows for <see cref="_discovered"/>, worked out once per list (a new list starts unfiltered).</summary>
    private List<ModelChoice> Choices()
    {
        if (!ReferenceEquals(_choicesFor, _discovered))
        {
            _choicesFor = _discovered;
            _choices = _discovered.Select(id => new ModelChoice(id, LooksToolCapable(id))).ToList();
            _modelFilter = "";
        }
        return _choices;
    }

    /// <summary>The ids every word of <paramref name="filter"/> is in, in any case (all of them for an empty filter).</summary>
    internal static IReadOnlyList<string> FilterModels(IReadOnlyList<string> ids, string filter)
    {
        var words = filter.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 0 ? ids : ids.Where(id => words.All(w => id.ToLowerInvariant().Contains(w, StringComparison.Ordinal))).ToList();
    }

    /// <summary>The filter (for a long list) and the list itself; picking a row fills <paramref name="typed"/>.</summary>
    private IEnumerable<UIElement> ModelList(TextBox typed)
    {
        var all = Choices();
        var list = new ListBox
        {
            MaxHeight = 240,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            ItemTemplate = RowTemplate(),
        };
        VirtualizingPanel.SetIsVirtualizing(list, true);
        VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        System.Windows.Automation.AutomationProperties.SetName(list, "Models");

        void Show()
        {
            var ids = FilterModels(all.Select(c => c.Id).ToList(), _modelFilter).ToHashSet(StringComparer.Ordinal);
            var shown = all.Where(c => ids.Contains(c.Id)).ToList();
            list.ItemsSource = shown;
            list.SelectedItem = shown.FirstOrDefault(c => c.Id == _modelId);
        }
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedItem is not ModelChoice choice || choice.Id == _modelId) return;
            _modelId = choice.Id;
            typed.Text = choice.Id;
        };
        Show();

        if (all.Count > FilterAbove)
        {
            var filter = Ui.Field(_modelFilter, $"Filter {all.Count} models");
            filter.Margin = new Thickness(0, 0, 0, 6);
            filter.TextChanged += (_, _) =>
            {
                _modelFilter = filter.Text;
                Show(); // only the list, not the whole step
            };
            yield return filter;
        }
        yield return Ui.Card(list);
    }

    /// <summary>A row: a radio-style mark, the id in the mono font, and a "tools" badge where it applies.</summary>
    private static DataTemplate RowTemplate()
    {
        var template = new DataTemplate(typeof(ModelChoice));
        var row = new FrameworkElementFactory(typeof(StackPanel));
        row.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        row.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 2, 0, 2));

        var mark = new FrameworkElementFactory(typeof(RadioButton));
        mark.SetValue(UIElement.IsHitTestVisibleProperty, false);
        mark.SetValue(UIElement.FocusableProperty, false);
        mark.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
            new System.Windows.Data.Binding(nameof(ListBoxItem.IsSelected))
            {
                RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(ListBoxItem), 1),
                Mode = System.Windows.Data.BindingMode.OneWay,
            });
        row.AppendChild(mark);

        var name = new FrameworkElementFactory(typeof(TextBlock));
        name.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(ModelChoice.Id)));
        name.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
        name.SetValue(TextBlock.FontSizeProperty, 12.5);
        name.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        name.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        row.AppendChild(name);

        var badge = new FrameworkElementFactory(typeof(ContentControl));
        badge.SetValue(FrameworkElement.MarginProperty, new Thickness(8, 0, 0, 0));
        badge.SetValue(UIElement.FocusableProperty, false);
        badge.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        badge.SetBinding(ContentControl.ContentProperty, new System.Windows.Data.Binding(nameof(ModelChoice.Tools))
        {
            Converter = new ToolsBadge(),
        });
        row.AppendChild(badge);

        template.VisualTree = row;
        return template;
    }

    /// <summary>The "tools" badge for a row that gets one (made per realized row, never for the rows scrolled out of view).</summary>
    private sealed class ToolsBadge : System.Windows.Data.IValueConverter
    {
        public object? Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            value is true ? SkillVisuals.Badge("tools", Color.FromRgb(0x10, 0x7C, 0x10)) : null;

        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
