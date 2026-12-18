using System.Windows;
using System.Windows.Controls;
using Vision.App.Infrastructure;

namespace Vision.App.Views.Skills;

/// <summary>What the Skills popup and Settings › Skills show while the skill catalog is read off the UI thread for the first
/// time: a spinner and "Reading skills…", rather than a "No skills yet" that isn't true.</summary>
internal static class SkillReading
{
    public const string Text = "Reading skills…";

    public static FrameworkElement Row()
    {
        var spinner = new Spinner { Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        spinner.SetResourceReference(Spinner.ForegroundProperty, "TextFillColorSecondaryBrush");
        var label = Ui.Secondary(Text);
        label.VerticalAlignment = VerticalAlignment.Center;
        var row = Ui.Stack(Orientation.Horizontal, spinner, label);
        row.Margin = new Thickness(24);
        row.HorizontalAlignment = HorizontalAlignment.Center;
        return row;
    }
}
