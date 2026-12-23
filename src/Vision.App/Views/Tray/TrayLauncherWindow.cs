using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Tray;

/// <summary>The tray launcher: type a task, pick the mode and the project, and Enter starts an agent in the background (Ctrl+Enter
/// a /goal) without bringing the window forward. Under it, the agents working now (the sidebar's Active Agents rows), the task
/// lists, and Open Vision, Settings, the API server's port and Quit. It closes when it loses the focus; while closed it follows
/// nothing. Vision for macOS has the same in its menu bar (TrayLauncher.swift).</summary>
public sealed class TrayLauncherWindow : Window
{
    /// <summary>More rows than this scroll, in a list <see cref="ScrollingHeight"/> high.</summary>
    private const int RowsBeforeScrolling = 6;
    private const double ScrollingHeight = 170;
    /// <summary>Segoe Fluent Icons' power button, beside Quit.</summary>
    private const string PowerGlyph = "\uE7E8";

    private readonly AppModel _model;
    private readonly ILauncherHost _host;
    private readonly TextBox _prompt;
    private readonly Dictionary<AgentLaunchMode, RadioButton> _modes = [];
    private readonly ComboBox _project = new() { MinWidth = 150, MaxWidth = 210 };
    private readonly Button _mic;
    private readonly TextBlock _heading = Ui.Text("New agent", 14, FontWeights.SemiBold, wrap: false);
    private readonly TextBlock _result = Ui.Text("", 12, brushKey: "TextFillColorSecondaryBrush");
    private readonly TextBlock _resultGlyph = Ui.Glyph(Icons.CheckMark, 12);
    private readonly Button _openLast;
    private readonly DockPanel _resultRow = new() { Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
    private readonly Button _start;
    private readonly Button _goal;
    private readonly TextBlock _agentsHeader = Ui.Text("ACTIVE AGENTS", 11, FontWeights.SemiBold, "TextFillColorTertiaryBrush", wrap: false);
    private readonly Button _stopAll;
    private readonly ContentControl _agentsBody = new() { Focusable = false };
    private readonly TextBlock _queueGlyph = Ui.Glyph(Icons.Queue, 12);
    private readonly TextBlock _queueText = Ui.Text("", 12, brushKey: "TextFillColorSecondaryBrush", wrap: false);
    private readonly Button _queueStop;
    private readonly TextBlock _apiPort = Ui.Text("", 11, brushKey: "TextFillColorTertiaryBrush", wrap: false);
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private IReadOnlyList<string> _projects = [];
    private SessionVM? _lastSession;
    /// <summary>Opened as "Run a goal" (the Jump List's task, a vision://goal link): Enter starts a goal too.</summary>
    private bool _goalByDefault;
    private DateTime _lastLaunchAt = DateTime.MinValue;
    /// <summary>The launcher's own dictation is on (or starting).</summary>
    private bool _dictating;
    /// <summary>Counts dictations and launches: words heard for a prompt that has since been sent are dropped.</summary>
    private int _dictationRun;
    /// <summary>The dictation service whose events the launcher follows.</summary>
    private ILauncherDictation? _dictationEvents;
    private bool _closingForGood;
    /// <summary>The rows drawn now, by agent id, and what decides their layout (see <see cref="ActiveAgentRow.Shape"/>).</summary>
    private readonly Dictionary<string, ActiveAgentRow> _rows = new(StringComparer.Ordinal);
    private IReadOnlyList<ActiveAgent> _agents = [];
    private string _drawn = "\u0000";

    public const double LauncherWidth = 400;

    /// <summary>When it last closed (a click on the tray icon that closed it mustn't open it again).</summary>
    public DateTime ClosedAt { get; private set; } = DateTime.MinValue;

    /// <summary>It is open and follows the chats (its list refreshes each second); closed, it follows nothing.</summary>
    internal bool IsFollowing => _timer.IsEnabled;

    public TrayLauncherWindow(AppModel model, ILauncherHost host)
    {
        _model = model;
        _host = host;
        Title = $"New agent — {AppPaths.FolderName}";
        Width = LauncherWidth;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.ToolWindow;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = true;
        SetResourceReference(BackgroundProperty, "SolidBackgroundFillColorBaseBrush");

        _prompt = Ui.Field(placeholder: "Start an agent…");
        _prompt.AcceptsReturn = true;
        _prompt.TextWrapping = TextWrapping.Wrap;
        // One to six lines, as on the Mac.
        _prompt.MinLines = 1;
        _prompt.MaxLines = 6;
        _prompt.MinHeight = 36;
        _prompt.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _prompt.PreviewKeyDown += OnPromptKey;
        _prompt.TextChanged += (_, _) => UpdateButtons();
        AutomationProperties.SetName(_prompt, "Task for the agent");

        _mic = new Button { Content = Ui.Glyph(Icons.Microphone, 14), Padding = new Thickness(6), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top };
        _mic.SetResourceReference(StyleProperty, "IconButton");
        _mic.Click += (_, _) => ToggleDictation();

        AutomationProperties.SetName(_project, "Project");

        _openLast = Ui.LinkButton("Open", OpenLast);
        _start = Ui.Button("Start", () => Launch(goal: _goalByDefault), accent: true, tooltip: "Start an agent in the background (Enter)");
        // The default button, as on the Mac: Enter starts it from the mode or the project too (the prompt handles its own Enter).
        _start.IsDefault = true;
        _goal = Ui.Button("Run as Goal", () => Launch(goal: true), tooltip: "Start it as /goal: the agent keeps working until it's done (Ctrl+Enter)");
        // Stopping everything from outside the window asks first (the tray's Stop all agents… does too).
        _stopAll = Ui.LinkButton("Stop All…", () => _host.StopAllAsking());
        _stopAll.ToolTip = "Stop every agent, the task lists included (asks first)";
        if (_stopAll.Content is TextBlock stopText)
        {
            stopText.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCriticalBrush");
            stopText.FontSize = 11;
            stopText.FontWeight = FontWeights.SemiBold;
        }
        _queueStop = Ui.LinkButton("Stop", StopTaskLists);
        _queueStop.ToolTip = "Stop every chat's task list (the task running goes back in line)";

        Content = Build();
        _timer.Tick += (_, _) => Refresh();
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

    /// <summary>App exit: close it for real.</summary>
    public void CloseForGood()
    {
        _closingForGood = true;
        StopDictation();
        if (_dictationEvents is { } events)
        {
            events.ListeningChanged -= OnListeningChanged;
            events.Failed -= OnDictationFailed;
        }
        _timer.Stop();
        Close();
    }

    private UIElement Build()
    {
        var root = new StackPanel();
        var launcher = new StackPanel { Margin = new Thickness(14, 10, 14, 10) };
        _heading.Margin = new Thickness(0, 0, 0, 8);
        launcher.Children.Add(_heading);

        var promptRow = new DockPanel();
        DockPanel.SetDock(_mic, Dock.Right);
        promptRow.Children.Add(_mic);
        promptRow.Children.Add(_prompt);
        launcher.Children.Add(promptRow);

        // Chat, Code or Agent, as a segmented control (the Mac's segmented picker, and the window's own mode switch).
        var segments = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var mode in AgentLaunchModes.All)
        {
            var segment = new RadioButton { Content = mode.Label(), GroupName = "LauncherMode" + GetHashCode(), Padding = new Thickness(10, 3, 10, 3) };
            segment.SetResourceReference(StyleProperty, "Segment");
            segment.Checked += (_, _) => UpdateProjectPicker();
            AutomationProperties.SetName(segment, mode.Label());
            _modes[mode] = segment;
            segments.Children.Add(segment);
        }
        var modeHost = new Border { Child = segments, VerticalAlignment = VerticalAlignment.Center, ToolTip = "Chat, Code (in the project) or an Agent thread" };
        modeHost.SetResourceReference(StyleProperty, "SegmentHost");
        var choices = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        choices.Children.Add(modeHost);
        _project.Margin = new Thickness(8, 0, 0, 0);
        _project.VerticalAlignment = VerticalAlignment.Center;
        choices.Children.Add(_project);
        launcher.Children.Add(choices);

        DockPanel.SetDock(_resultGlyph, Dock.Left);
        _resultGlyph.Margin = new Thickness(0, 1, 6, 0);
        _resultGlyph.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(_openLast, Dock.Right);
        _openLast.VerticalAlignment = VerticalAlignment.Top;
        _openLast.ToolTip = "Open its chat";
        _resultRow.Children.Add(_resultGlyph);
        _resultRow.Children.Add(_openLast);
        _resultRow.Children.Add(_result);
        launcher.Children.Add(_resultRow);

        var buttons = Ui.Buttons(_goal, _start);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        buttons.Margin = new Thickness(0, 10, 0, 0);
        launcher.Children.Add(buttons);
        root.Children.Add(launcher);

        // The agents working now.
        root.Children.Add(Ui.Divider());
        var agents = new StackPanel { Margin = new Thickness(8, 8, 8, 8) };
        var header = new DockPanel { Margin = new Thickness(8, 0, 8, 2) };
        DockPanel.SetDock(_stopAll, Dock.Right);
        header.Children.Add(_stopAll);
        _agentsHeader.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(_agentsHeader);
        agents.Children.Add(header);
        agents.Children.Add(_agentsBody);
        root.Children.Add(agents);

        // The task lists.
        root.Children.Add(Ui.Divider());
        var queue = new DockPanel { Margin = new Thickness(14, 6, 14, 6) };
        _queueGlyph.Margin = new Thickness(0, 0, 8, 0);
        _queueGlyph.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(_queueGlyph, Dock.Left);
        queue.Children.Add(_queueGlyph);
        DockPanel.SetDock(_queueStop, Dock.Right);
        queue.Children.Add(_queueStop);
        _queueText.VerticalAlignment = VerticalAlignment.Center;
        queue.Children.Add(_queueText);
        root.Children.Add(queue);

        // The way back to the window.
        root.Children.Add(Ui.Divider());
        var footer = new DockPanel { Margin = new Thickness(8, 4, 8, 6) };
        var quit = FooterButton("Quit", PowerGlyph, () => _host.Quit(), $"Quit {AppPaths.FolderName} (it asks first when agents are working)");
        DockPanel.SetDock(quit, Dock.Right);
        footer.Children.Add(quit);
        _apiPort.VerticalAlignment = VerticalAlignment.Center;
        _apiPort.Margin = new Thickness(6, 0, 6, 0);
        _apiPort.ToolTip = "The local API server is running";
        System.Windows.Documents.Typography.SetNumeralAlignment(_apiPort, FontNumeralAlignment.Tabular);
        DockPanel.SetDock(_apiPort, Dock.Right);
        footer.Children.Add(_apiPort);
        var left = new StackPanel { Orientation = Orientation.Horizontal };
        left.Children.Add(FooterButton($"Open {AppPaths.FolderName}", Icons.OpenInWindow, OpenMain, null));
        left.Children.Add(FooterButton("Settings…", Icons.Settings, OpenSettings, null));
        footer.Children.Add(left);
        root.Children.Add(footer);
        return root;
    }

    private static Button FooterButton(string text, string glyph, Action action, string? tooltip)
    {
        var label = new StackPanel { Orientation = Orientation.Horizontal };
        var icon = Ui.Glyph(glyph, 11);
        icon.Margin = new Thickness(0, 0, 5, 0);
        icon.VerticalAlignment = VerticalAlignment.Center;
        label.Children.Add(icon);
        var words = Ui.Text(text, 11.5, brushKey: "TextFillColorSecondaryBrush", wrap: false);
        words.VerticalAlignment = VerticalAlignment.Center;
        label.Children.Add(words);
        var button = new Button { Content = label, Padding = new Thickness(6, 3, 6, 3), ToolTip = tooltip };
        button.SetResourceReference(StyleProperty, "SubtleButton");
        AutomationProperties.SetName(button, text);
        button.Click += (_, _) => action();
        return button;
    }

    // MARK: Opening and closing

    /// <summary>Open it (in the bottom corner by the notification area), with the choices a link or the Jump List made.</summary>
    public void Open(VisionLinkCommand.OpenLauncher? prefill = null)
    {
        Prepare(prefill);
        if (!IsVisible) Show();
        Place();
        Activate();
        _prompt.Focus();
        Keyboard.Focus(_prompt);
        _prompt.CaretIndex = _prompt.Text.Length;
    }

    /// <summary>Everything opening does but showing it: the choices (they follow the window while the prompt is empty), and the
    /// list, which follows the chats from now until it closes.</summary>
    internal void Prepare(VisionLinkCommand.OpenLauncher? prefill = null)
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
        _drawn = "\u0000";
        Refresh();
        _timer.Start();
    }

    /// <summary>Close it (it only hides): dictation stops, and the list stops following the chats.</summary>
    internal void Dismiss()
    {
        StopDictation();
        _timer.Stop();
        if (!IsVisible) return;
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

    private void OpenMain()
    {
        Dismiss();
        _host.OpenMain();
    }

    /// <summary>Settings…: Settings, over the window.</summary>
    internal void OpenSettings()
    {
        Dismiss();
        _host.OpenSettings();
    }

    // MARK: Choices

    private AgentLaunchMode SelectedMode
    {
        get
        {
            foreach (var (mode, segment) in _modes)
            {
                if (segment.IsChecked == true) return mode;
            }
            return AgentLaunchMode.Code;
        }
    }

    private string? SelectedProject => SelectedMode == AgentLaunchMode.Agent ? null : (_project.SelectedItem as ComboBoxItem)?.Tag as string;

    internal void SelectMode(AgentLaunchMode mode) => _modes[mode].IsChecked = true;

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
        Placeholder.SetText(_prompt, agent ? "Ask the agent…" : "Start an agent…");
    }

    private void UpdateButtons()
    {
        // Only the launch buttons wait for a prompt: the last launch's Open works with the box empty.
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

    /// <summary>Start what is typed (Enter, Start), or start it as a /goal (Ctrl+Enter, Run as Goal). Launches closer together than
    /// half a second are one.</summary>
    internal void Launch(bool goal)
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
            // Words still on their way from the last dictation don't refill the box.
            _dictationRun++;
            _prompt.Clear();
            // In the list straight away, not at the next tick.
            Refresh();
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
        if (IsVisible) Place();
    }

    /// <summary>What the result line says now (empty before the first launch).</summary>
    internal string ResultText => _resultRow.Visibility == Visibility.Visible ? _result.Text : "";

    private void OpenLast()
    {
        if (_lastSession is not { } session) return;
        Dismiss();
        _host.OpenMain();
        _model.OpenLaunched(session);
    }

    // MARK: What is working

    /// <summary>Read the chats again: the Active Agents rows (rebuilt only when their layout changes, otherwise their words and
    /// clocks rewritten in place), the task lists' line and the API server's port.</summary>
    internal void Refresh()
    {
        IReadOnlyList<ActiveAgent> agents;
        try
        {
            agents = _model.Host.ActiveAgentList();
        }
        catch (InvalidOperationException)
        {
            return; // the chats changed while they were read; the next tick reads them again
        }
        var changed = !agents.SequenceEqual(_agents);
        _agents = agents;
        var now = DateTimeOffset.Now;
        _agentsHeader.Text = agents.Count == 0 ? "ACTIVE AGENTS" : $"ACTIVE AGENTS · {agents.Count}";
        _agentsHeader.ToolTip = LaunchReplies.Active(agents);
        _stopAll.Visibility = agents.Count > 0 || _model.AnythingRunning ? Visibility.Visible : Visibility.Collapsed;
        var shape = ActiveAgentRow.Shape(agents);
        if (shape != _drawn)
        {
            _drawn = shape;
            DrawAgents(agents, now);
        }
        else
        {
            foreach (var agent in agents)
            {
                if (_rows.TryGetValue(agent.Id, out var row)) row.Update(agent, now, changed);
            }
        }
        RefreshQueue();
        _apiPort.Text = _model.Host.Api is { } api ? $"API :{api.BoundPort ?? _model.Config.ApiServerPort}" : "";
        _apiPort.Visibility = _apiPort.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DrawAgents(IReadOnlyList<ActiveAgent> agents, DateTimeOffset now)
    {
        var focused = ActiveAgentRow.FocusedId(_rows);
        _rows.Clear();
        if (agents.Count == 0)
        {
            var empty = Ui.Text("Nothing is working right now", 11, brushKey: "TextFillColorTertiaryBrush", wrap: false);
            empty.Margin = new Thickness(8, 3, 8, 3);
            _agentsBody.Content = empty;
            return;
        }
        var rows = new StackPanel();
        foreach (var agent in agents)
        {
            var row = new ActiveAgentRow(agent, now, StopAgent, OpenAgent) { Margin = new Thickness(0, 0, 0, 1) };
            _rows[agent.Id] = row;
            rows.Children.Add(row);
        }
        // A long list scrolls, so the launcher stays on the screen.
        _agentsBody.Content = agents.Count > RowsBeforeScrolling
            ? new ScrollViewer
            {
                Content = rows, Height = ScrollingHeight, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            }
            : rows;
        ActiveAgentRow.Refocus(_rows, focused);
        if (IsVisible) Place();
    }

    private void StopAgent(ActiveAgent agent)
    {
        _model.Host.StopActiveAgent(agent);
        Refresh();
    }

    /// <summary>A row's click (or Enter): its chat, in the window brought forward.</summary>
    private void OpenAgent(ActiveAgent agent)
    {
        Dismiss();
        _host.OpenMain();
        _model.Reveal(agent.SessionId);
    }

    /// <summary>The rows' titles, in order (the tests and the self-test read them).</summary>
    internal IReadOnlyList<string> AgentTitles => _rows.Values.Select(r => r.Title).ToList();

    /// <summary>The header over the rows.</summary>
    internal string AgentsHeader => _agentsHeader.Text;

    /// <summary>"Task lists: 2 waiting · 5 done", with Stop while any list runs. Windows' task lists are per chat (there is no one
    /// queue to start), so the line has no Start: a list starts from its chat.</summary>
    private void RefreshQueue()
    {
        var stats = QueueStats.Of(_model.Host.Queue.Tasks);
        var running = _model.Host.QueueRunning;
        _queueText.Text = $"Task lists: {stats.Queued} waiting · {stats.Completed} done";
        _queueGlyph.Text = running ? Icons.Play : Icons.Queue;
        _queueGlyph.SetResourceReference(TextBlock.ForegroundProperty, running ? "AccentTextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");
        _queueStop.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The task lists' line.</summary>
    internal string QueueLine => _queueText.Text;

    private void StopTaskLists()
    {
        _model.Host.StopAllQueues();
        Refresh();
    }

    // MARK: Dictation

    /// <summary>The mic: start listening, the words going after what was typed (each update replacing the last), or stop. The
    /// last words still land after a stop; after a launch they don't.</summary>
    internal void ToggleDictation()
    {
        if (LauncherDictation.Provider is not { } provider) return;
        if (_dictating)
        {
            StopDictation();
            return;
        }
        Follow(provider);
        var typed = _prompt.Text.Trim();
        var run = ++_dictationRun;
        _dictating = true;
        provider.Start(heard =>
        {
            if (run != _dictationRun) return; // the prompt was sent meanwhile
            _prompt.Text = typed.Length == 0 ? heard : heard.Length == 0 ? typed : typed + " " + heard;
            _prompt.CaretIndex = _prompt.Text.Length;
        });
        UpdateMic();
    }

    private void StopDictation()
    {
        if (!_dictating) return;
        _dictating = false;
        LauncherDictation.Provider?.Stop();
        UpdateMic();
    }

    /// <summary>Hear when the service's listening changes and when it fails (once per service).</summary>
    private void Follow(ILauncherDictation provider)
    {
        if (ReferenceEquals(_dictationEvents, provider)) return;
        if (_dictationEvents is { } old)
        {
            old.ListeningChanged -= OnListeningChanged;
            old.Failed -= OnDictationFailed;
        }
        _dictationEvents = provider;
        provider.ListeningChanged += OnListeningChanged;
        provider.Failed += OnDictationFailed;
    }

    /// <summary>It stopped by itself (a long silence, voice input stopped from the window): the mic is off again.</summary>
    private void OnListeningChanged()
    {
        if (_dictating && LauncherDictation.Provider is { IsListening: false }) _dictating = false;
        UpdateMic();
    }

    /// <summary>Listening couldn't start or stopped early: why, on the result line.</summary>
    private void OnDictationFailed(string problem)
    {
        StopDictation();
        ShowResult(problem, failed: true, null);
    }

    /// <summary>The prompt as typed (the tests type into it).</summary>
    internal string Prompt
    {
        get => _prompt.Text;
        set => _prompt.Text = value;
    }

    /// <summary>The mic shows (a dictation service is there).</summary>
    internal bool MicShown => _mic.Visibility == Visibility.Visible;

    private void UpdateMic()
    {
        var listening = LauncherDictation.Provider?.IsListening == true;
        _mic.ToolTip = listening ? "Stop dictating"
            : _model.Config.DictationPreferOnDevice ? "Dictate the task"
            : "Dictate the task (Microsoft's speech service hears it)";
        AutomationProperties.SetName(_mic, listening ? "Stop dictating" : "Dictate");
        if (_mic.Content is TextBlock glyph)
            glyph.SetResourceReference(TextBlock.ForegroundProperty, listening ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush");
    }
}
