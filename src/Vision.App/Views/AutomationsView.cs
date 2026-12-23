using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.App.Views.Dialogs;
using Vision.Core;

namespace Vision.App.Views;

/// <summary>
/// Automations (Ctrl+3): scheduled prompts that run unattended in their own chat — "run the ticket sync every weekday at
/// 8:30", "check the build on Monday". The calendar shows every upcoming run for the month; the list edits, disables and
/// re-runs; each automation keeps its own history, and a run is exactly a `/goal` (round after round until it's done), in
/// its own chat with its own context window. OpenClaw's scheduled tasks import and export both ways.
///
/// The same mode, the same words and the same shapes as Vision for macOS's Automations mode.
/// </summary>
public sealed class AutomationsView : UserControl
{
    private readonly AppModel _model;
    private AgentHost Host => _model.Host;

    private readonly Calendar _calendar = new();
    private readonly ListBox _list = new() { BorderThickness = new Thickness(0), Background = Brushes.Transparent };
    private readonly ContentControl _detail = new() { Focusable = false };
    private readonly TextBlock _month = Ui.Text("", 15, FontWeights.SemiBold, wrap: false);
    private readonly TextBlock _summary = Ui.Secondary("", 12);
    private readonly TextBlock _dayHeading = Ui.Text("", 13.5, FontWeights.SemiBold);
    private readonly StackPanel _dayList = new() { Margin = new Thickness(2) };

    private DateTime _monthStart = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    private DateTime? _selectedDay;
    private string? _selectedId;
    private bool _adding;

    public AutomationsView(AppModel model)
    {
        _model = model;
        Build();
        // The scheduler's own clock: refresh the calendar and the list as runs start and finish.
        var tick = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        tick.Tick += (_, _) => Refresh();
        tick.Start();
        Loaded += (_, _) => { Refresh(); if (_selectedId is null) _list.SelectedIndex = Host.Automations.Automations.Count > 0 ? 0 : -1; };
        Host.AutomationsChanged += Refresh;
        Host.AutomationRunFinished += (_, _, _) => Refresh();
        Unloaded += (_, _) => { Host.AutomationsChanged -= Refresh; tick.Stop(); };
    }

    // MARK: Layout

    private void Build()
    {
        var grid = new Grid { Margin = new Thickness(18) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(340) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(330) });

        // Left: the month calendar.
        var calendarCard = new Border
        {
            Background = (Brush)FindResource("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = (Brush)FindResource("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(14),
        };
        var calendarStack = new StackPanel();
        var header = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 10) };
        var nav = new StackPanel { Orientation = Orientation.Horizontal };
        nav.Children.Add(NavButton(Icons.ChevronLeft, "Previous month", () => { _monthStart = _monthStart.AddMonths(-1); Refresh(); }));
        nav.Children.Add(NavButton("Today", null, () => { _monthStart = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1); Refresh(); }, wide: true));
        nav.Children.Add(NavButton(Icons.ChevronRight, "Next month", () => { _monthStart = _monthStart.AddMonths(1); Refresh(); }));
        DockPanel.SetDock(nav, Dock.Left);
        header.Children.Add(nav);
        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        titleStack.Children.Add(_month);
        header.Children.Add(titleStack);
        calendarStack.Children.Add(header);
        calendarStack.Children.Add(_calendar);
        calendarStack.Children.Add(new TextBlock
        {
            Text = "Each square shows how many automations run that day. Click a day to see what ran, what will run, and to schedule something on it.",
            FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0),
            Foreground = (Brush)FindResource("TextFillColorTertiaryBrush"),
        });
        calendarStack.Children.Add(_summary);
        calendarCard.Child = calendarStack;
        Grid.SetColumn(calendarCard, 0);
        grid.Children.Add(calendarCard);

        // Middle: the list, and the editor below it.
        var listColumn = new Grid { Margin = new Thickness(14, 0, 0, 0) };
        listColumn.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        listColumn.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var listHeader = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 8) };
        var addRow = new StackPanel { Orientation = Orientation.Horizontal };
        addRow.Children.Add(Ui.Button("New automation", StartAdd, accent: true));
        addRow.Children.Add(Ui.Button("Import OpenClaw jobs.json…", ImportOpenClaw, tooltip: "Read the same file OpenClaw's cron uses"));
        addRow.Children.Add(Ui.Button("Export…", ExportOpenClaw, tooltip: "Write the library back as OpenClaw's jobs.json"));
        DockPanel.SetDock(addRow, Dock.Top);
        listHeader.Children.Add(addRow);
        listColumn.Children.Add(listHeader);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _list.ItemContainerStyle = ListStyle();
        _list.SelectionChanged += (_, _) =>
        {
            if (_list.SelectedItem is AutomationRow row) { _selectedId = row.Automation.Id; _adding = false; ShowDetail(); }
        };
        scroll.Content = _list;
        Grid.SetRow(scroll, 1);
        listColumn.Children.Add(scroll);
        Grid.SetColumn(listColumn, 1);
        grid.Children.Add(listColumn);

        // Right: what runs on the selected day, and the selected automation's detail.
        var right = new Grid { Margin = new Thickness(14, 0, 0, 0) };
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var dayCard = new Border
        {
            Background = (Brush)FindResource("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = (Brush)FindResource("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12), Margin = new Thickness(0, 0, 0, 8),
        };
        var dayStack = new StackPanel();
        dayStack.Children.Add(_dayHeading);
        dayStack.Children.Add(_dayList);
        dayCard.Child = dayStack;
        right.Children.Add(dayCard);

        var detailScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        detailScroll.Content = _detail;
        var detailCard = new Border
        {
            Background = (Brush)FindResource("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = (Brush)FindResource("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12),
        };
        detailCard.Child = detailScroll;
        Grid.SetRow(detailCard, 1);
        right.Children.Add(detailCard);
        Grid.SetColumn(right, 2);
        grid.Children.Add(right);

        Content = grid;
    }

    private static Button NavButton(string text, string? tooltip, Action action, bool wide = false)
    {
        var button = Ui.Button(text, action, tooltip: tooltip);
        button.Padding = new Thickness(wide ? 10 : 6, 2, wide ? 10 : 6, 2);
        button.Margin = new Thickness(0, 0, 4, 0);
        return button;
    }

    private Style ListStyle()
    {
        var style = new Style(typeof(ListBoxItem));
        style.Setters.Add(new Setter(PaddingProperty, new Thickness(0)));
        style.Setters.Add(new Setter(MarginProperty, new Thickness(0, 0, 0, 4)));
        style.Setters.Add(new Setter(BackgroundProperty, Brushes.Transparent));
        style.Setters.Add(new Setter(FocusableProperty, true));
        style.Setters.Add(new Setter(TemplateProperty, RowTemplate()));
        return style;
    }

    private static ControlTemplate RowTemplate()
    {
        var template = new ControlTemplate(typeof(ListBoxItem));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        border.SetValue(Border.PaddingProperty, new Thickness(10, 8, 10, 8));
        border.SetBinding(BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        border.AppendChild(content);
        template.VisualTree = border;
        var trigger = new Trigger { Property = IsMouseOverProperty, Value = true };
        trigger.Setters.Add(new Setter(BackgroundProperty, (Brush)Application.Current.FindResource("SubtleFillColorSecondaryBrush")));
        template.Triggers.Add(trigger);
        return template;
    }

    // MARK: Refresh

    public void Refresh()
    {
        if (!IsLoaded && _list.Items.Count > 0) return;
        RenderCalendar();
        RenderList();
        ShowDay();
        if (_adding || _selectedId is null) ShowDetail();
    }

    private void RenderCalendar()
    {
        _month.Text = _monthStart.ToString("MMMM yyyy", CultureInfo.CurrentCulture);
        var upcoming = Host.UpcomingAutomations(90);
        var byDay = upcoming.GroupBy(u => u.At.LocalDateTime.Date).ToDictionary(g => g.Key, g => g.ToList());
        var ran = Host.Automations.Automations
            .Where(a => a.LastRunAt is not null)
            .GroupBy(a => a.LastRunAt!.Value.LocalDateTime.Date)
            .ToDictionary(g => g.Key, g => g.ToList());
        _calendar.Show(_monthStart, byDay, ran, _selectedDay, day =>
        {
            _selectedDay = day;
            Refresh();
        });
        var enabled = Host.Automations.Automations.Count(a => a.Enabled);
        var next = upcoming.FirstOrDefault();
        _summary.Text = Host.Automations.Automations.Count == 0
            ? "Nothing scheduled yet. New automation makes one; Import reads OpenClaw's jobs.json."
            : $"{enabled} of {Host.Automations.Automations.Count} on" +
              (next.Automation is { } soon ? $" · next: {soon.Name}, {next.At.LocalDateTime:d MMM HH:mm}" : " · nothing due");
    }

    private void RenderList()
    {
        var selected = _selectedId;
        _list.Items.Clear();
        foreach (var automation in Host.Automations.Automations)
        {
            var row = new AutomationRow(automation);
            // The switch on the row turns it on or off; anywhere else on the row selects it (and must not toggle as well).
            row.Toggled += () => Host.ToggleAutomation(automation.Id);
            row.MouseLeftButtonUp += (_, _) =>
            {
                _selectedId = automation.Id;
                _adding = false;
                ShowDetail();
            };
            _list.Items.Add(row);
            if (automation.Id == selected) _list.SelectedItem = row;
        }
        if (_adding) _list.SelectedIndex = -1;
    }

    private void ShowDay()
    {
        _dayList.Children.Clear();
        if (_selectedDay is not { } day)
        {
            _dayHeading.Text = "This month";
            var upcoming = Host.UpcomingAutomations(35).Take(8).ToList();
            if (upcoming.Count == 0) _dayList.Children.Add(Ui.Secondary("Nothing scheduled in the next five weeks."));
            foreach (var (at, automation) in upcoming) _dayList.Children.Add(DayRow(at, automation, ran: false));
            return;
        }
        _dayHeading.Text = day.ToString("dddd d MMMM", CultureInfo.CurrentCulture);
        var same = Host.UpcomingAutomations(120).Where(u => u.At.LocalDateTime.Date == day).ToList();
        var ran = Host.Automations.Automations.Where(a => a.LastRunAt?.LocalDateTime.Date == day).ToList();
        foreach (var automation in ran)
        {
            var when = automation.LastRunAt!.Value.LocalDateTime;
            _dayList.Children.Add(DayRow(automation.LastRunAt.Value, automation,
                $"ran {when:HH:mm} · {automation.LastStatus}", ran: true));
        }
        foreach (var (at, automation) in same) _dayList.Children.Add(DayRow(at, automation, ran: false));
        if (_dayList.Children.Count == 0) _dayList.Children.Add(Ui.Secondary("Nothing ran and nothing is scheduled that day."));
    }

    private UIElement DayRow(DateTimeOffset at, Automation automation, string? note = null, bool ran = false)
    {
        var border = new Border
        {
            Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 0, 3), CornerRadius = new CornerRadius(4),
            Background = ran ? (Brush)FindResource("SubtleFillColorTertiaryBrush") : Brushes.Transparent,
        };
        var stack = new StackPanel();
        var line = Ui.Text($"{at.LocalDateTime:HH:mm}  {automation.Name}", 12.5, weight: FontWeights.SemiBold);
        stack.Children.Add(line);
        stack.Children.Add(Ui.Text(note ?? automation.Schedule.Label, 11, brushKey: "TextFillColorTertiaryBrush"));
        border.Child = stack;
        border.Cursor = Cursors.Hand;
        border.MouseLeftButtonUp += (_, _) => { _selectedId = automation.Id; ShowDetail(); };
        return border;
    }

    // MARK: Detail

    private void ShowDetail()
    {
        if (_adding) { ShowEditor(null); return; }
        if (_selectedId is null || Host.Automations.Automation(_selectedId) is not { } automation)
        {
            _detail.Content = new TextBlock
            {
                Text = Host.Automations.Automations.Count == 0
                    ? "An automation is a prompt on a schedule: it runs in its own chat, unattended, as a goal that keeps going until it's done. New automation makes one."
                    : "Pick an automation to edit it, run it now, or see how its runs went.",
                TextWrapping = TextWrapping.Wrap, FontSize = 12.5,
                Foreground = (Brush)FindResource("TextFillColorSecondaryBrush"),
            };
            return;
        }
        ShowEditor(automation);
    }

    private void ShowEditor(Automation? automation)
    {
        var stack = new StackPanel();
        var isNew = automation is null;
        stack.Children.Add(Ui.Title(isNew ? "New automation" : automation!.Name));

        var name = Ui.Field(automation?.Name ?? "", placeholder: "Name — e.g. Ticket sync");
        var prompt = new TextBox
        {
            Text = automation?.Prompt ?? "", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 90,
            Padding = new Thickness(6), FontSize = 12.5,
        };
        var project = Ui.Field(automation?.ProjectPath ?? "", placeholder: "Project folder (leave empty for no project)");
        var scheduleKind = new ComboBox { Margin = new Thickness(0, 0, 0, 6) };
        scheduleKind.Items.Add("Cron — a time and days");
        scheduleKind.Items.Add("Every N minutes");
        scheduleKind.Items.Add("Once, at a moment");
        var cron = Ui.Field(automation?.Schedule is AutomationSchedule.Cron c ? c.Expr : "30 8 * * 1-5", placeholder: "minute hour day month weekday");
        var zone = Ui.Field(automation?.Schedule is AutomationSchedule.Cron z ? z.TimeZone : TimeZoneInfo.Local.Id, placeholder: "Time zone");
        var every = Ui.Field(automation?.Schedule is AutomationSchedule.Interval i ? (i.Seconds / 60).ToString(CultureInfo.InvariantCulture) : "30", placeholder: "Minutes");
        var once = Ui.Field(automation?.Schedule is AutomationSchedule.Once o ? o.At.LocalDateTime.ToString("yyyy-MM-dd HH:mm") : DateTime.Now.AddHours(1).ToString("yyyy-MM-dd HH:mm"),
            placeholder: "yyyy-MM-dd HH:mm");
        var enabled = new CheckBox { Content = "On", IsChecked = automation?.Enabled ?? true, FontSize = 12.5, Margin = new Thickness(0, 0, 0, 6) };
        scheduleKind.SelectedIndex = automation?.Schedule switch
        {
            AutomationSchedule.Interval => 1,
            AutomationSchedule.Once => 2,
            _ => 0,
        };
        void SyncKind()
        {
            cron.IsEnabled = zone.IsEnabled = scheduleKind.SelectedIndex == 0;
            every.IsEnabled = scheduleKind.SelectedIndex == 1;
            once.IsEnabled = scheduleKind.SelectedIndex == 2;
        }
        scheduleKind.SelectionChanged += (_, _) => SyncKind();
        SyncKind();

        var problem = Ui.Text("", 11.5, brushKey: "SystemFillColorCriticalBrush");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };

        AutomationSchedule? BuildSchedule()
        {
            switch (scheduleKind.SelectedIndex)
            {
                case 1:
                    if (!int.TryParse(every.Text.Trim(), out var minutes) || minutes < 1)
                    {
                        problem.Text = "Every N minutes needs a whole number of minutes (at least 1).";
                        return null;
                    }
                    problem.Text = "";
                    return new AutomationSchedule.Interval(minutes * 60, null);
                case 2:
                    if (!DateTime.TryParse(once.Text.Trim(), CultureInfo.CurrentCulture, DateTimeStyles.None, out var at))
                    {
                        problem.Text = "Once needs a date and time, e.g. 2026-12-24 09:00.";
                        return null;
                    }
                    problem.Text = "";
                    return new AutomationSchedule.Once(new DateTimeOffset(at, TimeZoneInfo.Local.GetUtcOffset(at)));
                default:
                    if (!CronParser.IsValid(cron.Text.Trim()))
                    {
                        problem.Text = "That cron expression isn't one this can run: five fields — minute hour day-of-month month day-of-week (e.g. 30 8 * * 1-5).";
                        return null;
                    }
                    problem.Text = "";
                    return new AutomationSchedule.Cron(cron.Text.Trim(), zone.Text.Trim());
            }
        }

        buttons.Children.Add(Ui.Button(isNew ? "Add and schedule" : "Save", () =>
        {
            if (name.Text.Trim().Length == 0) { problem.Text = "Give it a name."; return; }
            if (prompt.Text.Trim().Length == 0) { problem.Text = "Give it a prompt — what it should do when it runs."; return; }
            if (BuildSchedule() is not { } schedule) return;
            var record = (automation ?? new Automation()) with
            {
                Name = name.Text.Trim(),
                Prompt = prompt.Text.Trim(),
                ProjectPath = project.Text.Trim().Length == 0 ? null : project.Text.Trim(),
                Schedule = schedule,
                Enabled = enabled.IsChecked == true,
            };
            Host.PutAutomation(record);
            _selectedId = record.Id;
            _adding = false;
            Refresh();
            ShowDetail();
        }, accent: true));

        if (!isNew)
        {
            buttons.Children.Add(Ui.Button("Run now", () =>
            {
                Host.RunAutomation(automation!.Id, null);
                problem.Text = "Running — it works in its own chat; its history lands here.";
            }));
            buttons.Children.Add(Ui.Button(automation!.Enabled ? "Turn off" : "Turn on", () => { Host.ToggleAutomation(automation.Id); Refresh(); ShowDetail(); }));
            buttons.Children.Add(Ui.Button("Open its chat", () =>
            {
                if (automation.SessionId is not { } id) return;
                // A run that went to the Chat Archive comes back to the sidebar first.
                if (Host.Session(id) is null && Host.Archive.Chats.Any(c => c.Id == id)) Host.RestoreArchived(id);
                // Opened the way a click opens it, so its transcript loads, in the mode that lists it (the Automations screen
                // would hide it).
                if (Host.Session(id) is not null) _model.Reveal(id);
            }, tooltip: automation.SessionId is null ? "It hasn't run yet" : "The chat its last run worked in"));
            buttons.Children.Add(Ui.Button("Delete", () =>
            {
                if (!Dialog.Confirm("Delete this automation?",
                        $"“{automation.Name}” and its run history are removed. Its chats stay.", "Delete", destructive: true)) return;
                Host.RemoveAutomation(automation.Id);
                _selectedId = null;
                Refresh();
                ShowDetail();
            }));
        }
        buttons.Children.Add(Ui.Button("Cancel", () => { _adding = false; ShowDetail(); }));

        stack.Children.Add(Label("Name"));
        stack.Children.Add(name);
        stack.Children.Add(Label("Prompt — the goal it runs"));
        stack.Children.Add(prompt);
        stack.Children.Add(Label("Project folder"));
        stack.Children.Add(project);
        stack.Children.Add(Label("Schedule"));
        stack.Children.Add(scheduleKind);
        stack.Children.Add(cron);
        stack.Children.Add(zone);
        stack.Children.Add(every);
        stack.Children.Add(once);
        stack.Children.Add(new TextBlock
        {
            Text = "Cron: five fields — minute hour day-of-month month day-of-week. 30 8 * * 1-5 is 08:30 on weekdays. */15 * * * * is every quarter hour.",
            TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 0, 0, 8),
            Foreground = (Brush)FindResource("TextFillColorTertiaryBrush"),
        });
        stack.Children.Add(enabled);
        stack.Children.Add(problem);
        stack.Children.Add(buttons);

        if (automation is not null)
        {
            stack.Children.Add(new Separator { Margin = new Thickness(0, 14, 0, 8) });
            var schedule = automation.Schedule;
            stack.Children.Add(Ui.Text($"What it is: {schedule.Label} · {(automation.Enabled ? "on" : "off")}", 12.5));
            if (automation.LastRunAt is { } lastRun)
                stack.Children.Add(Ui.Secondary($"Last run {lastRun.LocalDateTime:yyyy-MM-dd HH:mm} — {automation.LastStatus}" +
                    (automation.LastDuration is { } seconds ? $" ({seconds:0}s)" : "") + $", {automation.RunCount} run{(automation.RunCount == 1 ? "" : "s")} so far."));
            if (schedule is AutomationSchedule.Cron cronSchedule && CronParser.IsValid(cronSchedule.Expr))
                stack.Children.Add(Ui.Secondary(CronParser.Describe(cronSchedule.Expr)));
            stack.Children.Add(Label("History"));
            if (automation.History.Count == 0) stack.Children.Add(Ui.Secondary("It hasn't run yet."));
            foreach (var run in automation.History.Reverse().Take(20))
            {
                var row = new Border { Padding = new Thickness(0, 2, 0, 2) };
                row.Child = new TextBlock
                {
                    FontSize = 11.5, TextWrapping = TextWrapping.Wrap,
                    Text = $"{run.At.LocalDateTime:yyyy-MM-dd HH:mm} · {run.Status}" +
                           (run.Duration is { } d ? $" · {d:0}s" : "") + (run.Detail is { Length: > 0 } detail ? $" — {detail}" : ""),
                    Foreground = (Brush)FindResource("TextFillColorSecondaryBrush"),
                };
                stack.Children.Add(row);
            }
        }
        _detail.Content = stack;
    }

    private static TextBlock Label(string text) => new()
    {
        Text = text, FontSize = 11.5, FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, 8, 0, 3),
        Foreground = (Brush)Application.Current.FindResource("TextFillColorSecondaryBrush"),
    };

    private void StartAdd()
    {
        _adding = true;
        _selectedId = null;
        _list.SelectedIndex = -1;
        ShowEditor(null);
    }

    // MARK: OpenClaw both ways

    private void ImportOpenClaw()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "OpenClaw's jobs.json", Filter = "jobs.json|jobs.json|JSON|*.json" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var automations = OpenClawJobs.ImportJobs(dialog.FileName);
        if (automations.Count == 0)
        {
            Dialog.Info("Nothing to import",
                "That file has no scheduled agent turns this build can run. OpenClaw's jobs.json keeps them under \"jobs\", each with a payload of kind agentTurn and a cron, every or at schedule.");
            return;
        }
        var added = 0;
        foreach (var automation in automations)
        {
            // The same id twice would replace an automation the person made here.
            if (Host.Automations.Automation(automation.Id) is not null) continue;
            Host.PutAutomation(automation);
            added++;
        }
        Dialog.Info("Imported", $"{added} automation{(added == 1 ? "" : "s")} from {Path.GetFileName(dialog.FileName)}" +
            (added < automations.Count ? $" ({automations.Count - added} already here)." : "."));
        Refresh();
    }

    private void ExportOpenClaw()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export as OpenClaw jobs.json", FileName = "jobs.json",
            Filter = "jobs.json|jobs.json|JSON|*.json",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            OpenClawJobs.Export(Host.Automations.Automations, dialog.FileName);
            Dialog.Info("Exported", $"{Host.Automations.Automations.Count} automation(s) written as OpenClaw's jobs.json.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Dialog.Info("Couldn't write it", error.Message);
        }
    }

    // MARK: Rows and the calendar

    private sealed class AutomationRow : Border
    {
        public AutomationRow(Automation automation)
        {
            Automation = automation;
            Padding = new Thickness(10, 8, 10, 8);
            CornerRadius = new CornerRadius(6);
            Background = (Brush)Application.Current.FindResource(
                automation.Enabled ? "CardBackgroundFillColorDefaultBrush" : "SubtleFillColorTertiaryBrush");
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var text = new StackPanel();
            text.Children.Add(Ui.Text(automation.Name, 13, FontWeights.SemiBold, wrap: false));
            var subtitle = automation.Schedule.Label +
                           (automation.LastRunAt is { } last
                               ? $" · last {last.LocalDateTime:d MMM HH:mm} {(automation.LastStatus is "failed" or "stopped" or "blocked" ? "— " + automation.LastStatus : automation.LastStatus ?? "")}"
                               : " · never run");
            text.Children.Add(Ui.Text(subtitle, 11.5, brushKey: "TextFillColorTertiaryBrush", wrap: false));
            grid.Children.Add(text);
            var toggle = new CheckBox
            {
                IsChecked = automation.Enabled, VerticalAlignment = VerticalAlignment.Center,
                ToolTip = automation.Enabled ? "On — turn it off" : "Off — turn it on",
            };
            toggle.Click += (_, e) =>
            {
                // The row's own click handler must not also fire.
                e.Handled = true;
                Toggled?.Invoke();
            };
            Grid.SetColumn(toggle, 1);
            grid.Children.Add(toggle);
            Child = grid;
        }

        public Automation Automation { get; }

        /// <summary>Raised when the row's switch is clicked.</summary>
        public event Action? Toggled;
    }

    /// <summary>The month at a glance: a square per day with how many automations run that day.</summary>
    private sealed class Calendar : Grid
    {
        private readonly Dictionary<DateTime, int> _counts = [];
        private DateTime _monthStart;
        private DateTime? _selected;
        private Action<DateTime>? _onClick;

        public void Show(DateTime monthStart, Dictionary<DateTime, List<(DateTimeOffset At, Automation Automation)>> upcoming,
                         Dictionary<DateTime, List<Automation>> ran, DateTime? selected, Action<DateTime> onClick)
        {
            _monthStart = monthStart;
            _selected = selected;
            _onClick = onClick;
            _counts.Clear();
            foreach (var (day, list) in upcoming) _counts[day] = _counts.GetValueOrDefault(day) + list.Count;
            Children.Clear();
            ColumnDefinitions.Clear();
            RowDefinitions.Clear();
            for (var c = 0; c < 7; c++) ColumnDefinitions.Add(new ColumnDefinition());
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var r = 0; r < 6; r++) RowDefinitions.Add(new RowDefinition());
            var names = CultureInfo.CurrentCulture.DateTimeFormat.AbbreviatedDayNames;
            for (var c = 0; c < 7; c++)
            {
                var label = Ui.Text(names[c], 10.5, FontWeights.SemiBold, brushKey: "TextFillColorTertiaryBrush", wrap: false);
                label.HorizontalAlignment = HorizontalAlignment.Center;
                label.Margin = new Thickness(0, 0, 0, 4);
                SetColumn(label, c);
                SetRow(label, 0);
                Children.Add(label);
            }
            // Monday-first grids read better in most of the world; .NET's FirstDayOfWeek follows the locale.
            var firstDow = (int)monthStart.DayOfWeek;
            var lead = (firstDow - (int)CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek) is var x && x >= 0 ? x : x + 7;
            var cursor = monthStart.AddDays(-lead);
            for (var r = 0; r < 6; r++)
            {
                for (var c = 0; c < 7; c++, cursor = cursor.AddDays(1))
                {
                    var cell = Cell(cursor, ran);
                    SetColumn(cell, c);
                    SetRow(cell, r);
                    Children.Add(cell);
                }
            }
        }

        private Border Cell(DateTime day, Dictionary<DateTime, List<Automation>> ran)
        {
            var inMonth = day.Month == _monthStart.Month && day.Year == _monthStart.Year;
            var isToday = day.Date == DateTime.Today;
            var count = _counts.GetValueOrDefault(day.Date);
            var hasRun = ran.ContainsKey(day.Date);
            var border = new Border
            {
                Margin = new Thickness(1.5), Padding = new Thickness(0), CornerRadius = new CornerRadius(5),
                MinHeight = 46, Background = inMonth ? Brushes.Transparent : (Brush)FindResource("SubtleFillColorTertiaryBrush"),
                BorderThickness = new Thickness(day.Date == _selected ? 1.5 : isToday ? 1 : 0),
                BorderBrush = (Brush)FindResource(isToday && day.Date != _selected ? "AccentFillColorDefaultBrush" : "ControlStrokeColorDefaultBrush"),
                Cursor = Cursors.Hand, Opacity = inMonth ? 1 : 0.55,
            };
            var stack = new StackPanel { Margin = new Thickness(4, 2, 4, 2) };
            stack.Children.Add(Ui.Text(day.Day.ToString(CultureInfo.CurrentCulture), 11.5, isToday ? FontWeights.Bold : null, wrap: false));
            if (count > 0)
                stack.Children.Add(new Border
                {
                    Background = (Brush)FindResource("AccentFillColorDefaultBrush"), CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(3, 0, 3, 0), Margin = new Thickness(0, 1, 0, 0), HorizontalAlignment = HorizontalAlignment.Left,
                    Child = new TextBlock { Text = count.ToString(CultureInfo.CurrentCulture), FontSize = 10, Foreground = TryFindResource("TextOnAccentFillColorPrimaryBrush") as Brush ?? Brushes.White },
                });
            else if (hasRun)
                stack.Children.Add(new Border
                {
                    Background = (Brush)FindResource("SubtleFillColorSecondaryBrush"), CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(3, 0, 3, 0), Margin = new Thickness(0, 1, 0, 0), HorizontalAlignment = HorizontalAlignment.Left,
                    Child = new TextBlock { Text = "ran", FontSize = 9.5, Foreground = (Brush)FindResource("TextFillColorTertiaryBrush") },
                });
            border.Child = stack;
            border.MouseLeftButtonUp += (_, _) => _onClick?.Invoke(day.Date);
            return border;
        }
    }
}
