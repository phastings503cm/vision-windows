using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Vision.App.Infrastructure;

namespace Vision.App.Views;

// MARK: - A calmer top bar (Vision for macOS 0.22, 41bd79e)
//
// The Stop button that came and went with every turn is gone: Ctrl+., Session › Stop Turn, the composer's Stop, the sidebar's
// row and Active Agents still stop a turn. Prompts, Changed files, Plan and the task list show whether their panel is open (a
// filled background and an accent glyph). The credentials vault moved into a "More" menu with the other windows.

public partial class MainWindow
{
    private bool _panelButtonsHooked;

    /// <summary>Each panel button shows whether its panel is open.</summary>
    private void UpdatePanelButtons()
    {
        if (!_panelButtonsHooked)
        {
            _panelButtonsHooked = true;
            _runPanel.TabChanged += UpdatePanelButtons;
            var visibility = DependencyPropertyDescriptor.FromProperty(VisibilityProperty, typeof(UIElement));
            visibility.AddValueChanged(_runPanel, (_, _) => UpdatePanelButtons());
            visibility.AddValueChanged(_planPanel, (_, _) => UpdatePanelButtons());
        }
        var runPanel = _runPanel.Visibility == Visibility.Visible;
        ShowOpen(PromptsButton, runPanel && _runPanel.Tab == RunTab.Prompts);
        ShowOpen(ChangedFilesButton, runPanel && _runPanel.Tab == RunTab.Files);
        ShowOpen(QueueButton, runPanel && _runPanel.Tab == RunTab.Tasks);
        ShowOpen(PlanButton, _planPanel.Visibility == Visibility.Visible);
    }

    private static void ShowOpen(Button button, bool open)
    {
        if (open)
        {
            button.SetResourceReference(BackgroundProperty, "SubtleFillColorSecondaryBrush");
            button.SetResourceReference(ForegroundProperty, "AccentTextFillColorPrimaryBrush");
        }
        else
        {
            button.ClearValue(BackgroundProperty);
            button.ClearValue(ForegroundProperty);
        }
        // A screen reader hears it too.
        AutomationProperties.SetItemStatus(button, open ? "Open" : "");
    }

    /// <summary>The top bar's "More" menu: the credentials vault, every prompt, the chat archive.</summary>
    private void More_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        var vault = Menus.Item("Credentials Vault…", ShowVault, Icons.Key);
        vault.InputGestureText = "Ctrl+Shift+K";
        vault.ToolTip = "API keys and passwords the agent can use without seeing them";
        menu.Items.Add(vault);
        var knowledge = Menus.Item("Knowledge Packs…", ShowKnowledgePacks, Icons.Library);
        knowledge.InputGestureText = "Ctrl+Shift+J";
        knowledge.ToolTip = "What your private models should know and do, shared with Periscope";
        menu.Items.Add(knowledge);
        var prompts = Menus.Item("All Prompts…", ShowAllPrompts, Icons.History);
        prompts.InputGestureText = "Ctrl+Alt+H";
        menu.Items.Add(prompts);
        menu.Items.Add(Menus.Item("Chat Archive…", ShowChatArchive, Icons.Library));
        Menus.Open(menu, MoreButton);
    }
}
