using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Settings;

/// <summary>Settings › General › Appearance: light, dark or follow Windows — for a colour theme that follows Windows
/// (Vision). A theme that is always light or always dark has its own, so the choice is greyed out and says so.</summary>
internal static class LightOrDarkRow
{
    public static Border Build(AppConfig config)
    {
        var choice = new ComboBox { MinWidth = 170 };
        ToolTipService.SetShowOnDisabled(choice, true);
        foreach (var (value, label) in new[] { ("system", "Use Windows setting"), ("light", "Light"), ("dark", "Dark") })
            choice.Items.Add(new ComboBoxItem { Content = label, Tag = value, IsSelected = config.Theme == value });
        choice.SelectionChanged += (_, _) =>
        {
            if (choice.SelectedItem is ComboBoxItem { Tag: string value })
            {
                config.Theme = value;
                ThemeService.Instance.Apply(value);
            }
        };

        void Follow()
        {
            var theme = ThemeCatalog.Theme(config.ColorTheme);
            choice.IsEnabled = theme.Appearance == ThemeAppearance.System;
            choice.ToolTip = theme.Appearance switch
            {
                ThemeAppearance.Dark => $"{theme.Name} is always dark",
                ThemeAppearance.Light => $"{theme.Name} is always light",
                _ => null,
            };
        }
        void OnConfig(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(AppConfig.ColorTheme)) Follow();
        }
        Follow();
        choice.Loaded += (_, _) =>
        {
            config.PropertyChanged -= OnConfig;
            config.PropertyChanged += OnConfig;
            Follow();
        };
        choice.Unloaded += (_, _) => config.PropertyChanged -= OnConfig;

        return Ui.Row("Light or dark",
            "For the Vision theme: light, dark, or follow Windows. Other colour themes have their own — Settings › Themes.",
            choice, Icons.Lightbulb);
    }
}
