using System.Windows.Controls;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Settings;

/// <summary>Settings › General › How the agent answers › Planning: Automatic (the default), Always plan or Just talk — whether a
/// turn shows the Planning → Execution → Validation → Results card (Vision for macOS TurnStyle).</summary>
internal static class TurnStyleSection
{
    /// <summary>What the row says about the setting.</summary>
    public const string Description =
        "Whether a turn shows the Planning → Execution → Validation → Results card, and whether the plan panel opens by itself. " +
        "The phases still time every turn and fill the Prompts timeline.";

    public static void AddTo(Panel page, AppConfig config)
    {
        page.Children.Add(Ui.Section("How the agent answers"));
        var picker = new ComboBox { MinWidth = 210 };
        foreach (var style in TurnStyles.All)
            picker.Items.Add(new ComboBoxItem { Content = style.Label(), Tag = style, IsSelected = config.TurnStyle == style });
        // The chosen option's own words, under the row.
        var detail = Ui.Secondary(config.TurnStyle.Detail());
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedItem is not ComboBoxItem { Tag: TurnStyle style }) return;
            config.TurnStyle = style;
            detail.Text = style.Detail();
        };
        page.Children.Add(Ui.Row("Planning", Description, picker, Icons.CheckList, below: detail));
    }
}
