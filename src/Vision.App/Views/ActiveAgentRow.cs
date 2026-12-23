using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Vision.App.Infrastructure;
using Vision.Core;

namespace Vision.App.Views;

/// <summary>One working agent, as the sidebar's Active Agents list and the tray launcher show it: what it is, on which model,
/// what it is doing, for how long, and a stop where it can be stopped on its own; a click opens its chat. From the
/// keyboard, Tab reaches the row, Enter or Space opens the chat, and the menu key or Shift+F10 (as a right-click) shows a menu with
/// both. Its words and clock are rewritten in place (<see cref="Update"/>), so a click never loses its button to a redraw. Vision
/// for macOS's ActiveAgentRow.</summary>
public sealed class ActiveAgentRow : Border
{
    private readonly TextBlock _title;
    private readonly TextBlock _subtitle;
    private readonly TextBlock _elapsed;
    private readonly Action<ActiveAgent> _onOpen;

    /// <param name="agent">The agent the row shows.</param>
    /// <param name="now">The clock its elapsed time counts to.</param>
    /// <param name="onStop">Stops it (the row's stop button and its menu, shown when it can be stopped on its own).</param>
    /// <param name="onOpen">Opens its chat (a click on the row, Enter, its menu).</param>
    public ActiveAgentRow(ActiveAgent agent, DateTimeOffset now, Action<ActiveAgent> onStop, Action<ActiveAgent> onOpen)
    {
        Agent = agent;
        _onOpen = onOpen;
        var menu = new ContextMenu();
        var open = new MenuItem { Header = "Open Chat" };
        open.Click += (_, _) => Open();
        menu.Items.Add(open);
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
        _title = Ui.Text(agent.Title, 12, wrap: false);
        _title.TextTrimming = TextTrimming.CharacterEllipsis;
        lines.Children.Add(_title);
        _subtitle = Ui.Text(Subtitle(agent, now), 10.5, brushKey: SubtitleBrush(agent), wrap: false);
        _subtitle.TextTrimming = TextTrimming.CharacterEllipsis;
        _subtitle.Visibility = _subtitle.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        lines.Children.Add(_subtitle);
        Grid.SetColumn(lines, 1);
        grid.Children.Add(lines);

        _elapsed = Ui.Text(Elapsed(agent, now), 10.5, brushKey: "TextFillColorSecondaryBrush", wrap: false);
        System.Windows.Documents.Typography.SetNumeralAlignment(_elapsed, FontNumeralAlignment.Tabular);
        _elapsed.VerticalAlignment = VerticalAlignment.Top;
        _elapsed.Margin = new Thickness(4, 2, 0, 0);
        Grid.SetColumn(_elapsed, 2);
        grid.Children.Add(_elapsed);

        if (agent.Stop is { } stop)
        {
            var button = new Button { Content = Icons.Stop, FontSize = 11, MinWidth = 22, MinHeight = 22, Padding = new Thickness(3), Margin = new Thickness(2, 0, 0, 0) };
            button.SetResourceReference(StyleProperty, "IconButton");
            button.SetResourceReference(Control.ForegroundProperty, "SystemFillColorCriticalBrush");
            button.VerticalAlignment = VerticalAlignment.Top;
            button.ToolTip = stop switch
            {
                ActiveAgentStop.Queue => "Stop this chat's task list (this task goes back in line)",
                ActiveAgentStop.BackgroundJob => "Stop this background agent",
                _ => "Stop this agent",
            };
            AutomationProperties.SetName(button, (string)button.ToolTip);
            button.Click += (_, _) => onStop(Agent);
            Grid.SetColumn(button, 3);
            grid.Children.Add(button);
            var stopItem = new MenuItem
            {
                Header = stop switch
                {
                    ActiveAgentStop.Queue => "Stop Task List",
                    ActiveAgentStop.BackgroundJob => "Stop Background Agent",
                    _ => "Stop Agent",
                },
                ToolTip = button.ToolTip,
            };
            stopItem.Click += (_, _) => onStop(Agent);
            menu.Items.Add(stopItem);
            HasStop = true;
        }
        ContextMenu = menu;

        Child = grid;
        Padding = new Thickness(8, 3, 4, 3);
        Margin = new Thickness(6, 0, 6, 1);
        CornerRadius = new CornerRadius(6);
        Background = Brushes.Transparent;
        Cursor = Cursors.Hand;
        ToolTip = Tooltip(agent);
        AutomationProperties.SetName(this, agent.Title);
        Focusable = true;
        FocusVisualStyle = null;
        MouseEnter += (_, _) => Fill();
        MouseLeave += (_, _) => Fill();
        IsKeyboardFocusedChanged += (_, _) => Fill();
        MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            Open();
        };
        KeyDown += (_, e) =>
        {
            // (Its stop button has keys of its own.)
            if (e.Key is not (Key.Enter or Key.Space) || !ReferenceEquals(e.OriginalSource, this)) return;
            e.Handled = true;
            Open();
        };
    }

    /// <summary>Open its chat.</summary>
    private void Open() => _onOpen(Agent);

    /// <summary>Lit while it is pointed at or has the keyboard's focus, as the sidebar's buttons are.</summary>
    private void Fill()
    {
        if (IsMouseOver || IsKeyboardFocused) SetResourceReference(BackgroundProperty, "SubtleFillColorSecondaryBrush");
        else Background = Brushes.Transparent;
    }

    /// <summary>The agent whose row (or its stop button) has the keyboard's focus; null when none has.</summary>
    public static string? FocusedId(IReadOnlyDictionary<string, ActiveAgentRow> rows) =>
        rows.Where(r => r.Value.IsKeyboardFocusWithin).Select(r => r.Key).FirstOrDefault();

    /// <summary>Give the focus back to <paramref name="id"/>'s row after its list was drawn again, when it is still there: another
    /// agent finishing must not take the keyboard's place away.</summary>
    public static void Refocus(IReadOnlyDictionary<string, ActiveAgentRow> rows, string? id)
    {
        if (id is null || !rows.TryGetValue(id, out var row)) return;
        // (Once it is laid out, which it can't be focused before — unless the user has gone on to something else by then.)
        row.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (Keyboard.FocusedElement is null or Window or UIElement { IsVisible: false }) row.Focus();
        });
    }

    /// <summary>A screen reader has it as a button named for its agent, which opens the chat.</summary>
    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(ActiveAgentRow row) : FrameworkElementAutomationPeer(row), IInvokeProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Button;

        protected override string GetClassNameCore() => nameof(ActiveAgentRow);

        public override object? GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.Invoke ? this : base.GetPattern(patternInterface);

        // (Answered at once, and opened after: the caller must not wait on what opening does.)
        public void Invoke() => row.Dispatcher.BeginInvoke(DispatcherPriority.Input, row.Open);
    }

    /// <summary>The agent shown now (the last <see cref="Update"/>'s).</summary>
    public ActiveAgent Agent { get; private set; }

    /// <summary>It has a stop button (it can be stopped on its own).</summary>
    public bool HasStop { get; }

    /// <summary>The title shown.</summary>
    public string Title => _title.Text;

    /// <summary>The same agent, newer: its words when <paramref name="textChanged"/>, and its subtitle and clock always ("no activity
    /// for N min" counts up while a turn stays quiet).</summary>
    public void Update(ActiveAgent agent, DateTimeOffset now, bool textChanged)
    {
        Agent = agent;
        if (textChanged)
        {
            _title.Text = agent.Title;
            ToolTip = Tooltip(agent);
            AutomationProperties.SetName(this, agent.Title);
        }
        _subtitle.Text = Subtitle(agent, now);
        _subtitle.Visibility = _subtitle.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _subtitle.SetResourceReference(TextBlock.ForegroundProperty, SubtitleBrush(agent));
        _elapsed.Text = Elapsed(agent, now);
    }

    /// <summary>What decides a list of rows' layout — the agents, their groups, their stops and whether they need the user — so a
    /// list is rebuilt only when that changes and otherwise updated in place.</summary>
    public static string Shape(IEnumerable<ActiveAgent> agents) =>
        string.Join("|", agents.Select(a => $"{a.Id}:{a.Group}:{a.NeedsAttention}:{a.Stop?.GetType().Name}"));

    /// <summary>"glm-4.6 · Execution · Running edit_file", and "no activity for 3 min" once the turn has gone quiet.</summary>
    public static string Subtitle(ActiveAgent agent, DateTimeOffset now) =>
        string.Join(" · ", new[] { agent.Model, agent.Phase, agent.Inactivity(now) }.Where(p => !string.IsNullOrEmpty(p)));

    /// <summary>The caution colour while it waits for an answer or has gone quiet.</summary>
    public static string SubtitleBrush(ActiveAgent agent) =>
        agent.NeedsAttention || agent.QuietSince is not null ? "SystemFillColorCautionBrush" : "TextFillColorTertiaryBrush";

    public static string Tooltip(ActiveAgent agent) =>
        string.Join("\n", new[] { agent.Title, agent.Detail, "Click to open the chat" }.Where(l => l is not null));

    public static string Elapsed(ActiveAgent agent, DateTimeOffset now) =>
        agent.StartedAt is { } started ? (now - started < TimeSpan.Zero ? TimeSpan.Zero : now - started).FormattedDuration() : "";
}
