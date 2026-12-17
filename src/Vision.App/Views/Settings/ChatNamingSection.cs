using System.Windows.Controls;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Settings;

/// <summary>Settings › General › Chats: how the model names chats (Name chats: Off, From the first reply, Keep up with the chat).</summary>
internal static class ChatNamingSection
{
    /// <summary>What the row says about the request (the Mac shows it as the picker's help).</summary>
    public const string Description =
        "The naming request goes to the chat's own model, through the same sensitive-data shield as its turns, after the turn " +
        "has finished. Rename… in the sidebar sets a title that stays; Rename with AI names the chat now and lets it keep up again.";

    public static void AddTo(Panel page, AppConfig config)
    {
        page.Children.Add(Ui.Section("Chats"));
        var picker = new ComboBox { MinWidth = 210 };
        foreach (var mode in ChatNamingModes.All)
            picker.Items.Add(new ComboBoxItem { Content = mode.Label(), Tag = mode, IsSelected = config.ChatNamingMode == mode });
        // The chosen option's own words, under the row.
        var detail = Ui.Secondary(config.ChatNamingMode.Detail());
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedItem is not ComboBoxItem { Tag: ChatNamingMode mode }) return;
            config.ChatNamingMode = mode;
            detail.Text = mode.Detail();
        };
        page.Children.Add(Ui.Row("Name chats", Description, picker, Icons.Rename, below: detail));
    }
}
