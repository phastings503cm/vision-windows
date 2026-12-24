using System.ComponentModel;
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

/// <summary>The sidebar's "Active Agents": a one-line header with the count and, unfolded, everything working right now in every
/// mode, grouped — chats, code agents, Agent threads, task lists and automations, subagents and background agents. A row opens
/// its chat (switching mode when it lives in another) and stops it where it can be stopped on its own. Stop All asks first.
/// Folded or not is remembered (Vision for macOS's ActiveAgentsPanel).</summary>
public sealed class ActiveAgentsPanel : UserControl
{
    private readonly AppModel _model;
    private AgentHost Host => _model.Host;

    /// <summary>Rows and headings that fit before the list scrolls: about five agents, so the chats below stay in view.</summary>
    private const int RowsBeforeScrolling = 7;
    private const double ScrollingHeight = 176;

    public const string StopAllTooltip = "Stop every agent, the task lists included (asks first; Ctrl+Shift+. stops at once)";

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
    private readonly Dictionary<string, ActiveAgentRow> _rows = new(StringComparer.Ordinal);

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
        // Folded, Stop All stays in reach, as the running bar this list replaced had it.
        _foldedStop.Content = Icons.Stop;
        _foldedStop.SetResourceReference(StyleProperty, "IconButton");
        _foldedStop.SetResourceReference(ForegroundProperty, "SystemFillColorCriticalBrush");
        _foldedStop.FontSize = 12;
        _foldedStop.MinWidth = _foldedStop.MinHeight = 24;
        _foldedStop.Padding = new Thickness(4);
        _foldedStop.ToolTip = StopAllTooltip;
        _foldedStop.Visibility = Visibility.Collapsed;
        AutomationProperties.SetName(_foldedStop, "Stop all agents");
        _foldedStop.Click += (_, _) => StopAllAsking();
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

    // MARK: Stop All

    /// <summary>How Stop All asks, given how many are working — the tray's question. (Tests answer it here.)</summary>
    internal Func<int, bool> ConfirmStopAll { get; set; } =
        count => Dialog.Confirm(LaunchReplies.StopTitle, LaunchReplies.StopQuestion(count), "Stop All", destructive: true);

    /// <summary>Stop everything, after asking, as the tray does: it all stops at once and work in progress is lost. When the last
    /// one finished since the list was read, there is nothing to ask or stop. (Ctrl+Shift+. and the menus stop at once.)</summary>
    internal void StopAllAsking()
    {
        var count = _model.ActiveAgentsNow().Count;
        if (count == 0 && !_model.AnythingRunning && !Host.QueueRunning)
        {
            Refresh();
            return;
        }
        if (!ConfirmStopAll(count)) return;
        _model.StopAll();
        Refresh();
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
        var shape = ActiveAgentRow.Shape(agents);
        if (shape != _drawn)
        {
            _drawn = shape;
            Draw(agents, now);
            return;
        }
        // The same rows: their words (when the list changed) and their clocks (every second) are rewritten in place.
        foreach (var agent in agents)
        {
            if (_rows.TryGetValue(agent.Id, out var row)) row.Update(agent, now, changed);
        }
    }

    private void Draw(IReadOnlyList<ActiveAgent> agents, DateTimeOffset now)
    {
        var focused = ActiveAgentRow.FocusedId(_rows);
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
        var stopAll = Ui.LinkButton("Stop All…", StopAllAsking);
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
        ActiveAgentRow.Refocus(_rows, focused);
    }

    /// <summary>One working agent: what it is, on which model, what it is doing, for how long; a click (or Enter) opens its chat (in
    /// the mode that lists it).</summary>
    private ActiveAgentRow Row(ActiveAgent agent, DateTimeOffset now)
    {
        var row = new ActiveAgentRow(agent, now, Host.StopActiveAgent, a => _model.Reveal(a.SessionId));
        _rows[agent.Id] = row;
        return row;
    }

    // MARK: The self-test

    /// <summary>The headings and row titles drawn now (the self-test reads them).</summary>
    internal IReadOnlyList<string> DrawnTexts() =>
        Descendants(_body).OfType<TextBlock>().Select(t => t.Text).Where(t => t.Length > 0).ToList();

    /// <summary>How many stop buttons the rows show (the self-test counts them).</summary>
    internal int StopButtonCount => _rows.Values.Count(r => r.HasStop);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var deeper in Descendants(child)) yield return deeper;
        }
    }
}
