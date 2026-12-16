using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Vision.Core;

namespace Vision.App.Views.Tray;

/// <summary>"Start an agent from a link?": the whole task, where it would run and with which permissions, before a
/// <c>vision://</c> link starts anything. Windows doesn't say which app opened a link — a web page can, and so can a reply the
/// model wrote — so every link that would start an agent asks.</summary>
public static class LinkConfirmation
{
    public static bool Ask(AgentLaunchRequest request, AgentLaunchPlan plan, PermissionPreset preset)
    {
        // Unattended runs (the self-test) never wait on a question, and never start what a link asks.
        if (SelfTest.Current is not null) return false;
        var window = new Window
        {
            Title = "Start an agent from a link?",
            SizeToContent = SizeToContent.Height,
            Width = 520,
            ResizeMode = ResizeMode.NoResize,
            // Not owned by the main window: it may be minimised, and a window it owns would be hidden with it.
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ShowInTaskbar = true,
            Topmost = true,
        };
        window.SetResourceReference(Window.BackgroundProperty, "SolidBackgroundFillColorBaseBrush");

        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        var heading = Ui.Text(window.Title, 18, FontWeights.SemiBold);
        heading.Margin = new Thickness(0, 0, 0, 8);
        panel.Children.Add(heading);
        var kind = request.AsGoal ? "a /goal" : "an agent";
        var message = Ui.Text(
            $"A vision:// link — from a browser, another app, or a link clicked in {AppPaths.FolderName} — asks to start {kind} " +
            $"{plan.Place} with the task below. It runs with the permissions new {plan.Mode.Label().ToLowerInvariant()} chats start with " +
            $"({preset.Label().ToLowerInvariant()}). Start it only if you expected this.", 13, brushKey: "TextFillColorSecondaryBrush");
        message.LineHeight = 20;
        message.Margin = new Thickness(0, 0, 0, 10);
        panel.Children.Add(message);
        // The whole task, read-only and scrollable: what isn't shown here must not be sent.
        var task = new TextBox
        {
            Text = request.Prompt,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            MinHeight = 80,
            MaxHeight = 220,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(8, 6, 8, 6),
        };
        AutomationProperties(task, "The task the link asks for");
        panel.Children.Add(task);

        var started = false;
        var cancel = new Button { Content = "Cancel", MinWidth = 96, IsCancel = true };
        // Not the default button: a confirmation that pops up while you type elsewhere mustn't be accepted by Enter.
        var start = new Button { Content = request.AsGoal ? "_Run goal" : "_Start agent", MinWidth = 110, Margin = new Thickness(8, 0, 0, 0) };
        start.SetResourceReference(FrameworkElement.StyleProperty, "AccentButtonStyle");
        start.Click += (_, _) =>
        {
            started = true;
            window.DialogResult = true;
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(cancel);
        buttons.Children.Add(start);
        panel.Children.Add(buttons);
        window.Content = panel;
        window.Loaded += (_, _) =>
        {
            window.Activate();
            task.Focus();
        };
        window.ShowDialog();
        return started;
    }

    private static void AutomationProperties(FrameworkElement element, string name) =>
        System.Windows.Automation.AutomationProperties.SetName(element, name);
}
