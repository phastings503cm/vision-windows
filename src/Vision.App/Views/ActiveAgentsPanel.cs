using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.App.Views.Dialogs;
using Vision.Core;

namespace Vision.App.Views;

/// <summary>The sidebar's "Active Agents" button, and — unfolded — everything working right now in every mode, grouped: chats,
/// code agents, Agent threads, task lists and automations, subagents and background agents. Each row has its model, what it is
/// doing and for how long; a click opens its chat (switching mode if it lives in another), and its stop button stops it where
/// it can be stopped on its own. Stop All asks first. Folded or not is remembered.</summary>
public sealed class ActiveAgentsPanel : UserControl
{
    /// <summary>Rows and headings that fit before the list scrolls, so the chats below stay in reach.</summary>
    private const double MaxListHeight = 280;

    private readonly AppModel _model;
    private readonly ActiveAgentsRegistry _registry;
    private readonly DispatcherTimer _clock = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private readonly Button _header = new();
    private readonly ContentControl _headerIcon = new() { Width = 18, Focusable = false };
    private readonly TextBlock _count = Ui.Text("", 10.5, FontWeights.Bold, wrap: false);
    private readonly Border _badge;
    private readonly TextBlock _chevron = Ui.Glyph(Icons.ChevronRight, 9, "TextFillColorTertiaryBrush");
    private readonly Button _foldedStopAll;
    private readonly StackPanel _list = new();
    private readonly ScrollViewer _scroll;
    private readonly TextBlock _empty = Ui.Text("Nothing is working right now", 11.5, brushKey: "TextFillColorTertiaryBrush", wrap: false);
    private readonly Dictionary<string, AgentRow> _rows = new(StringComparer.Ordinal);
    /// <summary>The ids and groups the list was last laid out with: rows are rebuilt only when these change, otherwise
    /// updated in place (a button being pressed must not vanish under the pointer).</summary>
    private string _layout = "";
    private bool? _spinning;

    public ActiveAgentsPanel(AppModel model)
    {
        _model = model;
        _registry = new ActiveAgentsRegistry(model.Host);
        _registry.Changed += Redraw;
        _clock.Tick += (_, _) => Tick();

        // The button: a spinner while anything works, the count, and a chevron.
        _count.Foreground = Brushes.White;
        _count.HorizontalAlignment = HorizontalAlignment.Center;
        _badge = new Border { Child = _count, CornerRadius = new CornerRadius(7), Padding = new Thickness(5, 0, 5, 0), MinWidth = 16, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        _badge.SetResourceReference(Border.BackgroundProperty, "AccentFillColorDefaultBrush");
        _chevron.Margin = new Thickness(8, 1, 0, 0);
        var label = Ui.Text("Active Agents", 12.5, wrap: false);
        label.VerticalAlignment = VerticalAlignment.Center;
        var headerContent = new DockPanel();
        DockPanel.SetDock(_headerIcon, Dock.Left);
        DockPanel.SetDock(_chevron, Dock.Right);
        DockPanel.SetDock(_badge, Dock.Right);
        headerContent.Children.Add(_headerIcon);
        headerContent.Children.Add(_chevron);
        headerContent.Children.Add(_badge);
        headerContent.Children.Add(label);
        _header.Content = headerContent;
        _header.SetResourceReference(StyleProperty, "SubtleButton");
        _header.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _header.Padding = new Thickness(6, 4, 6, 4);
        _header.Click += (_, _) => _model.Config.ActiveAgentsCollapsed = !_model.Config.ActiveAgentsCollapsed;

        // Folded, Stop All stays one click away, as the running bar this list replaced had it.
        _foldedStopAll = StopButton("Stop every agent, the task lists included (Ctrl+Shift+.)", "Stop all agents", ConfirmStopAll);
        _foldedStopAll.VerticalAlignment = VerticalAlignment.Center;
        var top = new DockPanel();
        DockPanel.SetDock(_foldedStopAll, Dock.Right);
        top.Children.Add(_foldedStopAll);
        top.Children.Add(_header);

        _empty.Margin = new Thickness(30, 2, 8, 4);
        _scroll = new ScrollViewer
        {
            Content = _list, MaxHeight = MaxListHeight, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false,
        };
        var root = new StackPanel { Margin = new Thickness(6, 6, 6, 0) };
        root.Children.Add(top);
        root.Children.Add(_empty);
        root.Children.Add(_scroll);
        Content = root;

        _model.Config.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppConfig.ActiveAgentsCollapsed)) Redraw();
        };
        // Follow the chats only while the sidebar shows (a hidden sidebar costs nothing).
        IsVisibleChanged += (_, _) => Follow();
        Loaded += (_, _) => Follow();
        Unloaded += (_, _) => Follow();
        Redraw();
    }

    private bool Collapsed => _model.Config.ActiveAgentsCollapsed;

    private void Follow()
    {
        if (IsVisible && IsLoaded) _registry.Start();
        else
        {
            _registry.Stop();
            _clock.Stop();
        }
    }

    /// <summary>The self-test: unfolded, read now rather than after the throttle.</summary>
    public void ShowNow(bool unfolded)
    {
        _model.Config.ActiveAgentsCollapsed = !unfolded;
        _registry.Refresh();
        Redraw();
    }

    private void Redraw()
    {
        var agents = _registry.Agents;
        var count = agents.Count;
        _count.Text = count.ToString(System.Globalization.CultureInfo.CurrentCulture);
        _badge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_spinning != count > 0)
        {
            _spinning = count > 0;
            _headerIcon.Content = count > 0
                ? new Spinner { Width = 12, Height = 12, HorizontalAlignment = HorizontalAlignment.Left }.WithBrush("AccentTextFillColorPrimaryBrush")
                : Ui.Glyph(Icons.Robot, 12, "TextFillColorSecondaryBrush");
        }
        _chevron.Text = Collapsed ? Icons.ChevronRight : Icons.ChevronDown;
        _header.ToolTip = count == 0 ? "Active Agents — nothing is working right now"
            : $"{Formatting.Plural(count, "agent", "agents")} working across every mode — click to {(Collapsed ? "show" : "hide")} them";
        AutomationProperties.SetName(_header, $"Active agents, {count}");
        _foldedStopAll.Visibility = Collapsed && count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _empty.Visibility = !Collapsed && count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _scroll.Visibility = !Collapsed && count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!Collapsed && count > 0) Layout(agents);
        else
        {
            _list.Children.Clear();
            _rows.Clear();
            _layout = "";
        }
        if (!Collapsed && count > 0 && _registry.Agents.Any(a => a.StartedAt is not null)) _clock.Start();
        else _clock.Stop();
    }

    private void Layout(IReadOnlyList<ActiveAgent> agents)
    {
        var layout = string.Join("|", agents.Select(a => $"{a.Group}:{a.Id}"));
        if (layout == _layout)
        {
            foreach (var agent in agents)
                if (_rows.TryGetValue(agent.Id, out var row)) row.Update(agent);
            return;
        }
        _layout = layout;
        _list.Children.Clear();
        var rows = new Dictionary<string, AgentRow>(StringComparer.Ordinal);
        foreach (var section in ActiveAgents.Grouped(agents))
        {
            var heading = Ui.Text(section.Group.Label().ToUpperInvariant(), 9.5, FontWeights.SemiBold, "TextFillColorTertiaryBrush", wrap: false);
            heading.Margin = new Thickness(10, 6, 0, 2);
            _list.Children.Add(heading);
            foreach (var agent in section.Agents)
            {
                var row = _rows.GetValueOrDefault(agent.Id) ?? new AgentRow(this);
                row.Update(agent);
                rows[agent.Id] = row;
                _list.Children.Add(row.Element);
            }
        }
        _rows.Clear();
        foreach (var (id, row) in rows) _rows[id] = row;
        var stopAll = Ui.LinkButton("Stop All", ConfirmStopAll);
        if (stopAll.Content is TextBlock text)
        {
            text.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCriticalBrush");
            text.FontSize = 11.5;
            text.FontWeight = FontWeights.SemiBold;
        }
        stopAll.HorizontalAlignment = HorizontalAlignment.Right;
        stopAll.Margin = new Thickness(0, 2, 4, 4);
        stopAll.ToolTip = "Stop every agent, the task lists included (Ctrl+Shift+.)";
        _list.Children.Add(stopAll);
    }

    private void Tick()
    {
        var now = DateTimeOffset.Now;
        foreach (var row in _rows.Values) row.Tick(now);
    }

    /// <summary>Everything stops at once and work in progress is lost: Stop All asks first.</summary>
    private void ConfirmStopAll()
    {
        var count = _registry.Agents.Count;
        if (count == 0 && !_model.AnythingRunning) return;
        var what = count == 1 ? "the agent that is working" : count > 1 ? $"all {count} agents" : "everything that is working";
        if (!Dialog.Confirm($"Stop {what}?",
                "Every chat's turn, subagent and background agent stops now, and the task lists stop too (their tasks go back in line). " +
                "Work in progress is lost.", "Stop All", destructive: true)) return;
        _model.StopAll();
        _registry.Refresh();
    }

    private void Open(ActiveAgent agent) => _model.Reveal(agent);

    private void Stop(ActiveAgent agent)
    {
        _model.Host.StopActiveAgent(agent);
        _registry.Refresh();
    }

    private static Button StopButton(string tooltip, string name, Action action)
    {
        var button = new Button
        {
            Content = Icons.Stop, FontSize = 10.5, MinWidth = 22, MinHeight = 22, Padding = new Thickness(4), ToolTip = tooltip,
        };
        button.SetResourceReference(StyleProperty, "IconButton");
        button.SetResourceReference(ForegroundProperty, "SystemFillColorCriticalBrush");
        AutomationProperties.SetName(button, name);
        button.Click += (_, e) =>
        {
            action();
            e.Handled = true;
        };
        return button;
    }

    /// <summary>One working agent: what it is, on which model, what it is doing, for how long; a click opens its chat.</summary>
    private sealed class AgentRow
    {
        private readonly ActiveAgentsPanel _panel;
        private readonly ContentControl _icon = new() { Width = 14, Focusable = false, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 7, 0) };
        private readonly TextBlock _title = Ui.Text("", 12, wrap: false);
        private readonly TextBlock _subtitle = Ui.Text("", 10.5, brushKey: "TextFillColorTertiaryBrush", wrap: false);
        private readonly TextBlock _elapsed = Ui.Text("", 10.5, brushKey: "TextFillColorSecondaryBrush", wrap: false);
        private bool? _attention;
        private ActiveAgent _agent = null!;

        public Border Element { get; }

        public AgentRow(ActiveAgentsPanel panel)
        {
            _panel = panel;
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var lines = new StackPanel();
            lines.Children.Add(_title);
            lines.Children.Add(_subtitle);
            _elapsed.FontFamily = new FontFamily("Segoe UI Variable Small, Segoe UI");
            _elapsed.Typography.NumeralAlignment = FontNumeralAlignment.Tabular;
            _elapsed.Margin = new Thickness(6, 2, 0, 0);
            _elapsed.VerticalAlignment = VerticalAlignment.Top;
            Grid.SetColumn(lines, 1);
            Grid.SetColumn(_elapsed, 2);
            grid.Children.Add(_icon);
            grid.Children.Add(lines);
            grid.Children.Add(_elapsed);
            Element = new Border
            {
                Child = grid, Padding = new Thickness(8, 3, 4, 3), CornerRadius = new CornerRadius(5), Background = Brushes.Transparent,
                Cursor = Cursors.Hand, Focusable = true, FocusVisualStyle = null,
            };
            Element.MouseEnter += (_, _) => Element.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
            Element.MouseLeave += (_, _) => Element.Background = Brushes.Transparent;
            Element.GotKeyboardFocus += (_, _) => Element.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
            Element.LostKeyboardFocus += (_, _) => Element.Background = Brushes.Transparent;
            Element.MouseLeftButtonUp += (_, e) =>
            {
                if (e.Handled) return;
                _panel.Open(_agent);
                e.Handled = true;
            };
            Element.KeyDown += (_, e) =>
            {
                if (e.Key is Key.Enter or Key.Space)
                {
                    _panel.Open(_agent);
                    e.Handled = true;
                }
            };
            // The stop is also on the row's menu, for the keyboard and screen readers.
            var menu = new ContextMenu();
            var open = new MenuItem { Header = "Open Chat" };
            open.Click += (_, _) => _panel.Open(_agent);
            menu.Items.Add(open);
            Element.ContextMenu = menu;
            _stopItem = new MenuItem();
            _stopItem.Click += (_, _) =>
            {
                if (_agent.Stop is not null) _panel.Stop(_agent);
            };
            menu.Items.Add(_stopItem);
            _grid = grid;
        }

        private readonly MenuItem _stopItem;
        private readonly Grid _grid;
        /// <summary>Only while the agent can be stopped on its own (a foreground subagent stops with its chat's turn).</summary>
        private Button? _stopButton;

        public void Update(ActiveAgent agent)
        {
            _agent = agent;
            _title.Text = agent.Title;
            var subtitle = string.Join(" · ", new[] { agent.Model, agent.Phase }.Where(s => !string.IsNullOrEmpty(s)));
            _subtitle.Text = subtitle;
            _subtitle.Visibility = subtitle.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            _subtitle.SetResourceReference(TextBlock.ForegroundProperty, agent.NeedsAttention ? "SystemFillColorCautionBrush" : "TextFillColorTertiaryBrush");
            if (_attention != agent.NeedsAttention)
            {
                _attention = agent.NeedsAttention;
                _icon.Content = agent.NeedsAttention
                    ? Ui.Glyph(Icons.Shield, 11, "SystemFillColorCautionBrush")
                    : new Spinner { Width = 11, Height = 11, HorizontalAlignment = HorizontalAlignment.Left }.WithBrush("AccentTextFillColorPrimaryBrush");
            }
            var stopHelp = agent.Stop?.Kind switch
            {
                ActiveAgentStopKind.Queue => "Stop this task list (its task goes back in line)",
                ActiveAgentStopKind.BackgroundJob => "Stop this background agent",
                _ => "Stop this agent",
            };
            if (agent.Stop is not null && _stopButton is null)
            {
                _stopButton = StopButton(stopHelp, stopHelp, () => _panel.Stop(_agent));
                _stopButton.VerticalAlignment = VerticalAlignment.Top;
                Grid.SetColumn(_stopButton, 3);
                _grid.Children.Add(_stopButton);
            }
            else if (agent.Stop is null && _stopButton is not null)
            {
                _grid.Children.Remove(_stopButton);
                _stopButton = null;
            }
            if (_stopButton is not null)
            {
                _stopButton.ToolTip = stopHelp;
                AutomationProperties.SetName(_stopButton, stopHelp);
            }
            _stopItem.Header = agent.Stop is null ? "Stops with its chat's turn" : stopHelp;
            _stopItem.IsEnabled = agent.Stop is not null;
            var tooltip = new List<string> { agent.Title };
            if (agent.Detail is { } detail) tooltip.Add(detail);
            if (subtitle.Length > 0) tooltip.Add(subtitle);
            tooltip.Add("Click to open the chat");
            Element.ToolTip = string.Join("\n", tooltip);
            AutomationProperties.SetName(Element, $"{agent.Title}, {agent.Group.Label()}{(subtitle.Length > 0 ? ", " + subtitle : "")}");
            Tick(DateTimeOffset.Now);
        }

        public void Tick(DateTimeOffset now) =>
            _elapsed.Text = _agent.StartedAt is { } started ? (now - started < TimeSpan.Zero ? TimeSpan.Zero : now - started).FormattedDuration() : "";
    }
}

internal static class SpinnerBrush
{
    /// <summary>A spinner drawn in a theme brush.</summary>
    public static Spinner WithBrush(this Spinner spinner, string key)
    {
        spinner.SetResourceReference(Spinner.ForegroundProperty, key);
        return spinner;
    }
}
