using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Vision.Core;

namespace Vision.App.Views.Tray;

/// <summary>The questions a <c>vision://</c> link asks before it does anything: "Start an agent from a link?" (the whole task,
/// where it would run and with which permissions) and "Stop all agents?". Windows doesn't say which app opened a link — a web
/// page can, and so can a reply the model wrote — so every link that would start or stop agents asks.</summary>
public static class LinkConfirmation
{
    public static bool AskToStart(AgentLaunchRequest request, AgentLaunchPlan plan, PermissionPreset preset)
    {
        // Unattended runs (the self-test) never wait on a question, and never start what a link asks.
        if (SelfTest.Current is not null) return false;
        var question = StartQuestion(request, plan, preset);
        question.ShowDialog();
        return question.Accepted;
    }

    public static bool AskToStopAll(int count)
    {
        if (SelfTest.Current is not null) return false;
        var question = new LinkQuestion(LaunchReplies.StopTitle,
            $"A vision:// link — from a browser, another app, or a link clicked in {AppPaths.FolderName} — asks to stop everything. " +
            LaunchReplies.StopQuestion(count), "Stop All", destructive: true);
        question.ShowDialog();
        return question.Accepted;
    }

    /// <summary>The start question, not yet shown.</summary>
    public static LinkQuestion StartQuestion(AgentLaunchRequest request, AgentLaunchPlan plan, PermissionPreset preset)
    {
        var detail = new StackPanel();
        var size = Ui.Text("The task — " + LaunchReplies.TaskSize(request.Prompt), 12, brushKey: "TextFillColorSecondaryBrush");
        size.Margin = new Thickness(0, 0, 0, 4);
        detail.Children.Add(size);
        // The whole task, read-only and scrollable: what isn't shown here must not be sent.
        var task = new TextBox
        {
            Text = request.Prompt,
            IsReadOnly = true,
            IsReadOnlyCaretVisible = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 80,
            MaxHeight = 260,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(8, 6, 8, 6),
        };
        System.Windows.Automation.AutomationProperties.SetName(task, "The task the link asks for");
        detail.Children.Add(task);

        var kind = request.AsGoal ? "a /goal" : "an agent";
        var question = new LinkQuestion("Start an agent from a link?",
            $"A vision:// link — from a browser, another app, or a link clicked in {AppPaths.FolderName} — asks to start {kind} " +
            $"{plan.Place} with the task below. It runs with the permissions new {plan.Mode.Label().ToLowerInvariant()} chats start with " +
            $"({preset.Label().ToLowerInvariant()}). Start it only if you expected this.",
            request.AsGoal ? "Run Goal" : "Start Agent", detail: detail, focus: task);
        // A task taller than its box says so, so nothing is started unread below the fold.
        question.ContentRendered += (_, _) =>
        {
            if (task.ExtentHeight > task.ViewportHeight + 1) size.Text += " · scroll to read it all";
        };
        return question;
    }
}

/// <summary>A question a <c>vision://</c> link asks. It comes up on top of whatever you were doing and takes the focus, so
/// nothing typed into it by mistake says yes: no button has an access key, typed letters go nowhere (WPF otherwise matches a
/// letter no control takes against the access keys, Alt or not), Enter and Esc mean Cancel, and the button that says yes only
/// works a second after the window comes to the front.</summary>
public sealed class LinkQuestion : Window
{
    /// <summary>How long the yes button stays off after the window comes to the front.</summary>
    public static readonly TimeSpan AcceptDelay = TimeSpan.FromSeconds(1);

    private readonly DispatcherTimer _arming = new() { Interval = AcceptDelay };

    /// <summary>The button that says yes: off until the window has been in front for <see cref="AcceptDelay"/>.</summary>
    public Button Accept { get; }

    /// <summary>Cancel, which Enter and Esc press too.</summary>
    public Button Cancel { get; }

    /// <summary>Yes was clicked.</summary>
    public bool Accepted { get; private set; }

    public LinkQuestion(string title, string message, string accept, bool destructive = false, UIElement? detail = null, IInputElement? focus = null)
    {
        Title = title;
        SizeToContent = SizeToContent.Height;
        Width = 520;
        ResizeMode = ResizeMode.NoResize;
        // Not owned by the main window: it may be minimised, and a window it owns would be hidden with it.
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = true;
        Topmost = true;
        SetResourceReference(BackgroundProperty, "SolidBackgroundFillColorBaseBrush");

        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        var heading = Ui.Text(title, 18, FontWeights.SemiBold);
        heading.Margin = new Thickness(0, 0, 0, 8);
        panel.Children.Add(heading);
        var text = Ui.Text(message, 13, brushKey: "TextFillColorSecondaryBrush");
        text.LineHeight = 20;
        text.Margin = new Thickness(0, 0, 0, 10);
        panel.Children.Add(text);
        if (detail is not null) panel.Children.Add(detail);

        Cancel = new Button { Content = "Cancel", MinWidth = 96, IsCancel = true, IsDefault = true };
        // Plain text, never "_Start": an access key would be pressed by the bare letter typed into the window.
        Accept = new Button { Content = accept, MinWidth = 110, Margin = new Thickness(8, 0, 0, 0), IsEnabled = false };
        if (destructive)
        {
            Accept.SetResourceReference(Control.BackgroundProperty, "SystemFillColorCriticalBrush");
            Accept.Foreground = Brushes.White;
        }
        else
        {
            Accept.SetResourceReference(StyleProperty, "AccentButtonStyle");
        }
        Accept.Click += (_, _) =>
        {
            if (!Accept.IsEnabled) return;
            Accepted = true;
            Close();
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(Cancel);
        buttons.Children.Add(Accept);
        panel.Children.Add(buttons);
        Content = panel;

        // Typed text goes nowhere (the read-only task box leaves it unhandled, and the window would match it against access keys).
        PreviewTextInput += (_, e) => e.Handled = true;
        // Each time it comes to the front, yes waits a moment: a window that took the focus mid-sentence isn't answered by it.
        _arming.Tick += (_, _) =>
        {
            _arming.Stop();
            Accept.IsEnabled = true;
        };
        Activated += (_, _) => Arm();
        Deactivated += (_, _) => Disarm();
        Closed += (_, _) => _arming.Stop();
        Loaded += (_, _) =>
        {
            Activate();
            (focus ?? Cancel).Focus();
        };
    }

    private void Arm()
    {
        Accept.IsEnabled = false;
        _arming.Stop();
        _arming.Start();
    }

    private void Disarm()
    {
        _arming.Stop();
        Accept.IsEnabled = false;
    }
}
