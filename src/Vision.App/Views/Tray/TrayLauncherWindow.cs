using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Tray;

/// <summary>The tray launcher: type a task, pick the mode and the project, and Enter starts an agent in the background (Ctrl+Enter
/// a /goal) without bringing the window forward. Under it, what is working now, with the way to the activity menu and Stop all.
/// It closes when it loses the focus; while closed it follows nothing. Vision for macOS has the same in its menu bar
/// (TrayLauncher.swift).</summary>
public sealed class TrayLauncherWindow : Window
{
    private const string MicGlyph = "";

    private readonly AppModel _model;
    private readonly TrayController _tray;
    private readonly TextBox _prompt;
    private readonly ComboBox _mode = new() { MinWidth = 92 };
    private readonly ComboBox _project = new() { MinWidth = 150, MaxWidth = 200 };
    private readonly Button _mic;
    private readonly TextBlock _heading = Ui.Text("New agent", 14, FontWeights.SemiBold, wrap: false);
    private readonly TextBlock _result = Ui.Text("", 12, brushKey: "TextFillColorSecondaryBrush");
    private readonly TextBlock _resultGlyph = Ui.Glyph(Icons.CheckMark, 12);
    private readonly Button _openLast;
    private readonly DockPanel _resultRow = new() { Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
    private readonly Button _start;
    private readonly Button _goal;
    private readonly TextBlock _activity = Ui.Text("", 12, brushKey: "TextFillColorSecondaryBrush");
    private readonly Button _stopAll;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private IReadOnlyList<string> _projects = [];
    private SessionVM? _lastSession;
    /// <summary>Opened as "Run a goal" (the Jump List's task, a vision://goal link): Enter starts a goal too.</summary>
    private bool _goalByDefault;
    private DateTime _lastLaunchAt = DateTime.MinValue;
    /// <summary>The text typed before dictation started; what is heard goes after it.</summary>
    private string? _dictationBase;

    public const double LauncherWidth = 400;

    /// <summary>When it last closed (a click on the tray icon that closed it mustn't open it again).</summary>
    public DateTime ClosedAt { get; private set; } = DateTime.MinValue;

    public TrayLauncherWindow(AppModel model, TrayController tray)
    {
        _model = model;
        _tray = tray;
        Title = "New agent — Vision";
        Width = LauncherWidth;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.ToolWindow;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = true;
        SetResourceReference(BackgroundProperty, "SolidBackgroundFillColorBaseBrush");

        _prompt = Ui.Field(placeholder: "Start an agent… (Enter starts it, Ctrl+Enter runs it as a goal)");
        _prompt.AcceptsReturn = true;
        _prompt.TextWrapping = TextWrapping.Wrap;
        _prompt.MinHeight = 64;
        _prompt.MaxHeight = 160;
        _prompt.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _prompt.PreviewKeyDown += OnPromptKey;
        _prompt.TextChanged += (_, _) => UpdateButtons();
        System.Windows.Automation.AutomationProperties.SetName(_prompt, "Task for the agent");

        _mic = new Button { Content = Ui.Glyph(MicGlyph, 14), Padding = new Thickness(6), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top };
        _mic.SetResourceReference(StyleProperty, "IconButton");
        _mic.Click += (_, _) => ToggleDictation();

        foreach (var mode in AgentLaunchModes.All) _mode.Items.Add(new ComboBoxItem { Content = mode.Label(), Tag = mode });
        _mode.ToolTip = "Chat, Code (in the project) or an Agent thread";
        _mode.SelectionChanged += (_, _) => UpdateProjectPicker();
        System.Windows.Automation.AutomationProperties.SetName(_mode, "Mode");
        System.Windows.Automation.AutomationProperties.SetName(_project, "Project");

        _openLast = Ui.LinkButton("Open", OpenLast);
        _start = Ui.Button("Start", () => Launch(goal: _goalByDefault), accent: true, tooltip: "Start an agent in the background (Enter)");
        _goal = Ui.Button("Run as goal", () => Launch(goal: true), tooltip: "Start it as /goal: the agent keeps working until it's done (Ctrl+Enter)");
        _stopAll = Ui.LinkButton("Stop all…", _tray.StopAllAsking);
        _stopAll.ToolTip = "Stop every agent and task list, after asking";

        Content = Build();
        _timer.Tick += (_, _) => RefreshActivity();
        Deactivated += (_, _) => Dismiss();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Dismiss();
        };
        // Closing it (Alt+F4, the title bar's X) only hides it: it is opened again from the tray.
        Closing += (_, e) =>
        {
            if (_closingForGood) return;
            e.Cancel = true;
            Dismiss();
        };
    }

    private bool _closingForGood;

    /// <summary>App exit: close it for real.</summary>
    public void CloseForGood()
    {
        _closingForGood = true;
        StopDictation();
        _timer.Stop();
        Close();
    }

    private UIElement Build()
    {
        var root = new StackPanel { Margin = new Thickness(14, 10, 14, 12) };
        _heading.Margin = new Thickness(0, 0, 0, 8);
        root.Children.Add(_heading);

        var promptRow = new DockPanel();
        DockPanel.SetDock(_mic, Dock.Right);
        promptRow.Children.Add(_mic);
        promptRow.Children.Add(_prompt);
        root.Children.Add(promptRow);

        var choices = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        choices.Children.Add(_mode);
        _project.Margin = new Thickness(8, 0, 0, 0);
        choices.Children.Add(_project);
        root.Children.Add(choices);

        DockPanel.SetDock(_resultGlyph, Dock.Left);
        _resultGlyph.Margin = new Thickness(0, 1, 6, 0);
        _resultGlyph.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(_openLast, Dock.Right);
        _openLast.VerticalAlignment = VerticalAlignment.Top;
        _resultRow.Children.Add(_resultGlyph);
        _resultRow.Children.Add(_openLast);
        _resultRow.Children.Add(_result);
        root.Children.Add(_resultRow);

        var buttons = Ui.Buttons(_goal, _start);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        buttons.Margin = new Thickness(0, 10, 0, 0);
        root.Children.Add(buttons);

        root.Children.Add(Ui.Divider(10));
        var activityRow = new DockPanel();
        var links = Ui.Stack(Orientation.Horizontal, Ui.LinkButton("Show", _tray.ShowStatus), _stopAll);
        DockPanel.SetDock(links, Dock.Right);
        links.VerticalAlignment = VerticalAlignment.Top;
        activityRow.Children.Add(links);
        _activity.VerticalAlignment = VerticalAlignment.Center;
        activityRow.Children.Add(_activity);
        root.Children.Add(activityRow);

        var footer = Ui.Stack(Orientation.Horizontal, Ui.LinkButton($"Open {AppPaths.FolderName}", _tray.OpenMain));
        footer.Margin = new Thickness(-4, 6, 0, 0);
        root.Children.Add(footer);
        return root;
    }

    // MARK: Opening and closing

    /// <summary>Open it (in the bottom corner by the notification area), with the choices a link or the Jump List made.</summary>
    public void Open(VisionLinkCommand.OpenLauncher? prefill = null)
    {
        _projects = LauncherChoices.Projects(_model.Project, _model.Config.LiveRecentProjects);
        // A half-typed prompt keeps the choices that went with it.
        if (prefill is not null || _prompt.Text.Trim().Length == 0)
        {
            SelectMode(prefill?.Mode ?? AppModel.LaunchMode(_model.Mode));
            FillProjects(prefill?.ProjectPath ?? _model.Project);
            _goalByDefault = prefill?.AsGoal ?? false;
        }
        else
        {
            FillProjects((_project.SelectedItem as ComboBoxItem)?.Tag as string);
        }
        _heading.Text = _goalByDefault ? "Run a goal" : "New agent";
        _start.ToolTip = _goalByDefault ? "Start it as /goal: the agent keeps working until it's done (Enter)" : "Start an agent in the background (Enter)";
        _goal.Visibility = _goalByDefault ? Visibility.Collapsed : Visibility.Visible;
        _mic.Visibility = LauncherDictation.Provider is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateMic();
        UpdateButtons();
        RefreshActivity();
        _timer.Start();
        if (!IsVisible) Show();
        Place();
        Activate();
        _prompt.Focus();
        Keyboard.Focus(_prompt);
        _prompt.CaretIndex = _prompt.Text.Length;
    }

    private void Dismiss()
    {
        if (!IsVisible) return;
        StopDictation();
        _timer.Stop();
        ClosedAt = DateTime.UtcNow;
        Hide();
    }

    /// <summary>Above the notification area: the bottom-right corner of the screen's working area (the taskbar's side of it when
    /// the taskbar is at the top or on the left).</summary>
    private void Place()
    {
        UpdateLayout();
        var area = SystemParameters.WorkArea;
        var screen = new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        const double margin = 12;
        Left = area.Left > screen.Left ? area.Left + margin : area.Right - ActualWidth - margin;
        Top = area.Top > screen.Top ? area.Top + margin : area.Bottom - ActualHeight - margin;
    }

    // MARK: Choices

    private AgentLaunchMode SelectedMode => (_mode.SelectedItem as ComboBoxItem)?.Tag is AgentLaunchMode mode ? mode : AgentLaunchMode.Code;

    private string? SelectedProject => SelectedMode == AgentLaunchMode.Agent ? null : (_project.SelectedItem as ComboBoxItem)?.Tag as string;

    private void SelectMode(AgentLaunchMode mode) =>
        _mode.SelectedItem = _mode.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag is AgentLaunchMode m && m == mode);

    private void FillProjects(string? selected)
    {
        _project.Items.Clear();
        _project.Items.Add(new ComboBoxItem { Content = "No project", Tag = null, ToolTip = "A chat without a project" });
        foreach (var path in _projects)
            _project.Items.Add(new ComboBoxItem { Content = AgentLaunchRequest.FolderName(path), Tag = path, ToolTip = path });
        _project.SelectedItem = _project.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(i => i.Tag is string path && string.Equals(path, selected, StringComparison.OrdinalIgnoreCase)) ?? _project.Items[0];
        UpdateProjectPicker();
    }

    private void UpdateProjectPicker()
    {
        var agent = SelectedMode == AgentLaunchMode.Agent;
        _project.IsEnabled = !agent;
        _project.ToolTip = agent ? "Agent threads work in their own folder" : SelectedProject ?? "A chat without a project";
        Placeholder.SetText(_prompt, agent ? "Ask the agent… (Enter starts it, Ctrl+Enter runs it as a goal)" : "Start an agent… (Enter starts it, Ctrl+Enter runs it as a goal)");
    }

    private void UpdateButtons()
    {
        var any = _prompt.Text.Trim().Length > 0;
        _start.IsEnabled = any;
        _goal.IsEnabled = any;
    }

    // MARK: Starting

    private void OnPromptKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        var modifiers = Keyboard.Modifiers;
        // Shift+Enter is a new line.
        if (modifiers.HasFlag(ModifierKeys.Shift)) return;
        e.Handled = true;
        Launch(goal: modifiers.HasFlag(ModifierKeys.Control) || _goalByDefault);
    }

    private void Launch(bool goal)
    {
        if (_prompt.Text.Trim().Length == 0 || (DateTime.UtcNow - _lastLaunchAt).TotalMilliseconds < 500) return;
        _lastLaunchAt = DateTime.UtcNow;
        StopDictation();
        AgentLaunchRequest request;
        try
        {
            request = LauncherChoices.Request(_prompt.Text, SelectedProject, SelectedMode, goal, _projects);
        }
        catch (LaunchInputException error)
        {
            ShowResult(error.Message, failed: true, null);
            return;
        }
        var outcome = _model.LaunchAgent(request, "Started from the tray launcher.");
        if (outcome is { Started: true, Session: { } session })
        {
            var projectName = session.IsAgent || session.WorkspacePath is null ? null : AgentLaunchRequest.FolderName(session.WorkspacePath);
            ShowResult(LaunchReplies.Started(request, projectName), failed: false, session);
            _prompt.Clear();
            RefreshActivity();
        }
        else
        {
            // A chat made but refused its prompt says why: Open goes to it.
            ShowResult(outcome.Problem ?? "Nothing started.", failed: true, outcome.Session);
        }
    }

    private void ShowResult(string text, bool failed, SessionVM? session)
    {
        _lastSession = session;
        _result.Text = text;
        _resultGlyph.Text = failed ? Icons.Warning : Icons.CheckMark;
        _resultGlyph.SetResourceReference(TextBlock.ForegroundProperty, failed ? "SystemFillColorCautionBrush" : "SystemFillColorSuccessBrush");
        _openLast.Visibility = session is null ? Visibility.Collapsed : Visibility.Visible;
        _resultRow.Visibility = Visibility.Visible;
        Place();
    }

    private void OpenLast()
    {
        if (_lastSession is not { } session) return;
        Dismiss();
        _tray.OpenMain();
        _model.OpenLaunched(session);
    }

    // MARK: What is working

    private void RefreshActivity()
    {
        IReadOnlyList<ActivityItem> items;
        try
        {
            items = _model.ActivityNow();
        }
        catch (InvalidOperationException)
        {
            return; // the chats changed while they were read; the next tick reads them again
        }
        _activity.Text = LaunchReplies.Active(items, limit: 3);
        _stopAll.Visibility = _model.AnythingRunning ? Visibility.Visible : Visibility.Collapsed;
    }

    // MARK: Dictation

    private void ToggleDictation()
    {
        if (LauncherDictation.Provider is not { } provider) return;
        if (provider.IsListening || _dictationBase is not null)
        {
            StopDictation();
            return;
        }
        var start = _prompt.Text.Trim();
        _dictationBase = start;
        provider.ListeningChanged += UpdateMic;
        provider.Start(heard =>
        {
            if (_dictationBase is not { } typed) return;
            _prompt.Text = typed.Length == 0 ? heard : typed + " " + heard;
            _prompt.CaretIndex = _prompt.Text.Length;
        });
        UpdateMic();
    }

    private void StopDictation()
    {
        if (_dictationBase is null) return;
        _dictationBase = null;
        if (LauncherDictation.Provider is { } provider)
        {
            provider.Stop();
            provider.ListeningChanged -= UpdateMic;
        }
        UpdateMic();
    }

    private void UpdateMic()
    {
        var listening = LauncherDictation.Provider?.IsListening == true;
        _mic.ToolTip = listening ? "Stop dictating" : "Dictate the task";
        System.Windows.Automation.AutomationProperties.SetName(_mic, listening ? "Stop dictating" : "Dictate");
        if (_mic.Content is TextBlock glyph)
            glyph.SetResourceReference(TextBlock.ForegroundProperty, listening ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush");
    }
}
