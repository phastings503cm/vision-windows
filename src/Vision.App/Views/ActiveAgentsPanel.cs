using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views;

/// <summary>The sidebar's "Active Agents": a one-line header with the count and, unfolded, everything working right now in every
/// mode, grouped — chats, code agents, Agent threads, task lists and automations, subagents and background agents. A row opens
/// its chat (switching mode when it lives in another) and stops it where it can be stopped on its own. Folded or not is
/// remembered (Vision for macOS's ActiveAgentsPanel).</summary>
public sealed class ActiveAgentsPanel : UserControl
{
    private readonly AppModel _model;
    private AgentHost Host => _model.Host;

    /// <summary>Rows and headings that fit before the list scrolls: about five agents, so the chats below stay in view.</summary>
    private const int RowsBeforeScrolling = 7;
    private const double ScrollingHeight = 176;

    public const string StopAllTooltip = "Stop every agent, the task lists included (Ctrl+Shift+.)";

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Button _header = new();
    private readonly TextBlock _headerGlyph = Ui.Glyph(Icons.Bolt, 12);
    private readonly Border _countPill = new()
    {
        CornerRadius = new CornerRadius(7), Padding = new Thickness(5, 0, 5, 0), MinWidth = 16, Margin = new Thickness(6, 0, 4, 0),
        VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed,
    };
    private readonly TextBlock _count = new() { FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly RotateTransform _chevronTurn = new();
    private readonly Button _foldedStop = new();
    private readonly StackPanel _body = new();

    /// <summary>What the list shows now (a record list: equal when nothing changed).</summary>
    private IReadOnlyList<ActiveAgent> _agents = [];
    /// <summary>What decides the list's layout — the agents, their groups, their stops and whether they need the user — so a row is
    /// rebuilt only when that changes (a click must not lose its button to a redraw); the rest is rewritten in place.</summary>
    private string _drawn = "\u0000";
    private readonly Dictionary<string, RowParts> _rows = new(StringComparer.Ordinal);

    private sealed record RowParts(TextBlock Title, TextBlock Subtitle, TextBlock Elapsed, Border Row);

    /// <summary>"Details…": the background-activity popup (Ctrl+Shift+A), with the models, assignments and logs.</summary>
    public event Action? DetailsRequested;

    public ActiveAgentsPanel(AppModel model)
    {
        _model = model;
        var root = new StackPanel { Margin = new Thickness(0, 4, 0, 2) };
        root.Children.Add(BuildHeader());
        root.Children.Add(_body);
        Content = root;
        _timer.Tick += (_, _) => Refresh();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                Refresh();
                _timer.Start();
            }
            else _timer.Stop();
        };
        model.Config.PropertyChanged += OnConfigChanged;
        Refresh();
    }

    private bool Collapsed => _model.Config.SidebarActiveAgentsCollapsed;

    private void OnConfigChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AppConfig.SidebarActiveAgentsCollapsed)) return;
        _drawn = "\u0000";
        Refresh();
    }

    // MARK: The header

    private UIElement BuildHeader()
    {
        var row = new DockPanel { Margin = new Thickness(6, 0, 6, 0) };
        // Folded, Stop All stays one click away, as the running bar this list replaced had it.
        _foldedStop.Content = Icons.Stop;
        _foldedStop.SetResourceReference(StyleProperty, "IconButton");
        _foldedStop.SetResourceReference(ForegroundProperty, "SystemFillColorCriticalBrush");
        _foldedStop.FontSize = 12;
        _foldedStop.MinWidth = _foldedStop.MinHeight = 24;
        _foldedStop.Padding = new Thickness(4);
        _foldedStop.ToolTip = StopAllTooltip;
        _foldedStop.Visibility = Visibility.Collapsed;
        AutomationProperties.SetName(_foldedStop, "Stop all agents");
        _foldedStop.Click += (_, _) => _model.StopAll();
        DockPanel.SetDock(_foldedStop, Dock.Right);
        row.Children.Add(_foldedStop);

        var label = new DockPanel();
        // Still, not a spinner: the count beside it says that work is going on, and the unfolded rows keep their own spinners.
        _headerGlyph.Width = 18;
        _headerGlyph.TextAlignment = TextAlignment.Center;
        _headerGlyph.Margin = new Thickness(0, 0, 6, 0);
        DockPanel.SetDock(_headerGlyph, Dock.Left);
        label.Children.Add(_headerGlyph);
        var chevron = Ui.Glyph(Icons.ChevronRight, 9, "TextFillColorTertiaryBrush");
        chevron.RenderTransformOrigin = new Point(0.5, 0.5);
        chevron.RenderTransform = _chevronTurn;
        chevron.Margin = new Thickness(2, 0, 0, 0);
        DockPanel.SetDock(chevron, Dock.Right);
        label.Children.Add(chevron);
        _countPill.SetResourceReference(Border.BackgroundProperty, "AccentFillColorDefaultBrush");
        _countPill.Child = _count;
        DockPanel.SetDock(_countPill, Dock.Right);
        label.Children.Add(_countPill);
        var title = Ui.Text("Active Agents", 12, wrap: false);
        title.VerticalAlignment = VerticalAlignment.Center;
        label.Children.Add(title);

        _header.Content = label;
        _header.SetResourceReference(StyleProperty, "SubtleButton");
        _header.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _header.Padding = new Thickness(6, 4, 6, 4);
        _header.Click += (_, _) => _model.Config.SidebarActiveAgentsCollapsed = !Collapsed;
        row.Children.Add(_header);
        return row;
    }

    private void UpdateHeader(int count)
    {
        _headerGlyph.SetResourceReference(TextBlock.ForegroundProperty, count > 0 ? "AccentTextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");
        _countPill.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _count.Text = count.ToString(System.Globalization.CultureInfo.CurrentCulture);
        _chevronTurn.Angle = Collapsed ? 0 : 90;
        _header.ToolTip = count == 0 ? "No agents are working" : $"{count} working across every mode — click to {(Collapsed ? "show" : "hide")} them";
        AutomationProperties.SetName(_header, $"Active agents, {count}");
        _foldedStop.Visibility = Collapsed && count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // MARK: The list

    /// <summary>Read the chats again: the header always, the list when it is unfolded.</summary>
    public void Refresh()
    {
        var agents = Host.ActiveAgentList();
        var changed = !agents.SequenceEqual(_agents);
        _agents = agents;
        UpdateHeader(agents.Count);
        var now = DateTimeOffset.Now;
        if (Collapsed)
        {
            if (_drawn != "folded")
            {
                _body.Children.Clear();
                _rows.Clear();
                _drawn = "folded";
            }
            return;
        }
        var shape = string.Join("|", agents.Select(a => $"{a.Id}:{a.Group}:{a.NeedsAttention}:{a.Stop?.GetType().Name}"));
        if (shape != _drawn)
        {
            _drawn = shape;
            Draw(agents, now);
            return;
        }
        // The same rows: their words (when the list changed) and their clocks (every second) are rewritten in place.
        foreach (var agent in agents)
        {
            if (!_rows.TryGetValue(agent.Id, out var parts)) continue;
            if (changed)
            {
                parts.Title.Text = agent.Title;
                parts.Row.ToolTip = Tooltip(agent);
            }
            // The subtitle too: "no activity for N min" counts up while a turn stays quiet.
            parts.Subtitle.Text = Subtitle(agent, now);
            parts.Subtitle.Visibility = parts.Subtitle.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            parts.Subtitle.SetResourceReference(TextBlock.ForegroundProperty, SubtitleBrush(agent));
            parts.Elapsed.Text = Elapsed(agent, now);
        }
    }

    private void Draw(IReadOnlyList<ActiveAgent> agents, DateTimeOffset now)
    {
        _body.Children.Clear();
        _rows.Clear();
        if (agents.Count == 0)
        {
            var empty = Ui.Text("Nothing is working right now", 11, brushKey: "TextFillColorTertiaryBrush", wrap: false);
            empty.Margin = new Thickness(38, 3, 8, 3);
            _body.Children.Add(empty);
            return;
        }
        var sections = ActiveAgents.Grouped(agents);
        var rows = new StackPanel();
        foreach (var (group, members) in sections)
        {
            var heading = Ui.Text(group.Label().ToUpperInvariant(), 9.5, FontWeights.SemiBold, "TextFillColorTertiaryBrush", wrap: false);
            heading.Margin = new Thickness(14, 4, 8, 1);
            rows.Children.Add(heading);
            foreach (var agent in members) rows.Children.Add(Row(agent, now));
        }
        // A short list sits in the sidebar as it is; a long one scrolls, so the chats below stay in reach.
        if (agents.Count + sections.Count > RowsBeforeScrolling)
        {
            _body.Children.Add(new ScrollViewer
            {
                Content = rows, Height = ScrollingHeight, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            });
        }
        else _body.Children.Add(rows);

        var footer = new DockPanel { Margin = new Thickness(8, 2, 8, 2) };
        var stopAll = Ui.LinkButton("Stop All", () => _model.StopAll());
        if (stopAll.Content is TextBlock stopText)
        {
            stopText.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCriticalBrush");
            stopText.FontSize = 11;
            stopText.FontWeight = FontWeights.SemiBold;
        }
        stopAll.ToolTip = StopAllTooltip;
        DockPanel.SetDock(stopAll, Dock.Right);
        footer.Children.Add(stopAll);
        var details = Ui.LinkButton("Details…", () => DetailsRequested?.Invoke());
        if (details.Content is TextBlock detailsText) detailsText.FontSize = 11;
        details.ToolTip = "Background activity (Ctrl+Shift+A): the model each one runs on, what it was given, and its log";
        details.HorizontalAlignment = HorizontalAlignment.Left;
        footer.Children.Add(details);
        _body.Children.Add(footer);
    }

    /// <summary>One working agent: what it is, on which model, what it is doing, for how long; a click opens its chat.</summary>
    private Border Row(ActiveAgent agent, DateTimeOffset now)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        FrameworkElement icon;
        if (agent.NeedsAttention)
        {
            var shield = Ui.Glyph(Icons.Shield, 11, "SystemFillColorCautionBrush");
            AutomationProperties.SetName(shield, "Waiting for your permission");
            shield.ToolTip = "Waiting for your permission";
            icon = shield;
        }
        else
        {
            var spinner = new Spinner { Width = 11, Height = 11 };
            spinner.SetResourceReference(Spinner.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
            icon = spinner;
        }
        icon.VerticalAlignment = VerticalAlignment.Top;
        icon.HorizontalAlignment = HorizontalAlignment.Left;
        icon.Margin = new Thickness(0, 3, 0, 0);
        grid.Children.Add(icon);

        var lines = new StackPanel();
        var title = Ui.Text(agent.Title, 12, wrap: false);
        lines.Children.Add(title);
        var subtitle = Ui.Text(Subtitle(agent, now), 10.5, brushKey: SubtitleBrush(agent), wrap: false);
        subtitle.Visibility = subtitle.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        lines.Children.Add(subtitle);
        Grid.SetColumn(lines, 1);
        grid.Children.Add(lines);

        var elapsed = Ui.Text(Elapsed(agent, now), 10.5, brushKey: "TextFillColorSecondaryBrush", wrap: false);
        System.Windows.Documents.Typography.SetNumeralAlignment(elapsed, FontNumeralAlignment.Tabular);
        elapsed.VerticalAlignment = VerticalAlignment.Top;
        elapsed.Margin = new Thickness(4, 2, 0, 0);
        Grid.SetColumn(elapsed, 2);
        grid.Children.Add(elapsed);

        if (agent.Stop is { } stop)
        {
            var button = new Button { Content = Icons.Stop, FontSize = 11, MinWidth = 22, MinHeight = 22, Padding = new Thickness(3), Margin = new Thickness(2, 0, 0, 0) };
            button.SetResourceReference(StyleProperty, "IconButton");
            button.SetResourceReference(ForegroundProperty, "SystemFillColorCriticalBrush");
            button.VerticalAlignment = VerticalAlignment.Top;
            button.ToolTip = stop switch
            {
                ActiveAgentStop.Queue => "Stop this chat's task list (this task goes back in line)",
                ActiveAgentStop.BackgroundJob => "Stop this background agent",
                _ => "Stop this agent",
            };
            AutomationProperties.SetName(button, (string)button.ToolTip);
            button.Click += (_, _) => Host.StopActiveAgent(agent);
            Grid.SetColumn(button, 3);
            grid.Children.Add(button);
        }

        var row = new Border
        {
            Child = grid, Padding = new Thickness(8, 3, 4, 3), Margin = new Thickness(6, 0, 6, 1), CornerRadius = new CornerRadius(6),
            Background = Brushes.Transparent, Cursor = Cursors.Hand, ToolTip = Tooltip(agent),
        };
        AutomationProperties.SetName(row, agent.Title);
        row.MouseEnter += (_, _) => row.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
        row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
        row.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _model.Reveal(agent.SessionId);
        };
        _rows[agent.Id] = new RowParts(title, subtitle, elapsed, row);
        return row;
    }

    /// <summary>"glm-4.6 · Execution · Running edit_file", and "no activity for 3 min" once the turn has gone quiet.</summary>
    private static string Subtitle(ActiveAgent agent, DateTimeOffset now) =>
        string.Join(" · ", new[] { agent.Model, agent.Phase, agent.Inactivity(now) }.Where(p => !string.IsNullOrEmpty(p)));

    /// <summary>The caution colour while it waits for an answer or has gone quiet.</summary>
    private static string SubtitleBrush(ActiveAgent agent) =>
        agent.NeedsAttention || agent.QuietSince is not null ? "SystemFillColorCautionBrush" : "TextFillColorTertiaryBrush";

    private static string Tooltip(ActiveAgent agent) =>
        string.Join("\n", new[] { agent.Title, agent.Detail, "Click to open the chat" }.Where(l => l is not null));

    private static string Elapsed(ActiveAgent agent, DateTimeOffset now) =>
        agent.StartedAt is { } started ? (now - started < TimeSpan.Zero ? TimeSpan.Zero : now - started).FormattedDuration() : "";

    // MARK: The self-test

    /// <summary>The headings and row titles drawn now (the self-test reads them).</summary>
    internal IReadOnlyList<string> DrawnTexts() =>
        Descendants(_body).OfType<TextBlock>().Select(t => t.Text).Where(t => t.Length > 0).ToList();

    /// <summary>How many stop buttons the rows show (the self-test counts them).</summary>
    internal int StopButtonCount => _rows.Values.Count(r => r.Row.Child is Grid g && g.Children.OfType<Button>().Any());

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var deeper in Descendants(child)) yield return deeper;
        }
    }
}
