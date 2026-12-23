using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views;

// MARK: - The Files tab of the right column: every file the open chat's agent created, edited or deleted
//
// Vision for macOS's changed-files panel (ChatMeta.swift), for the latest prompt's turn or the whole chat: from the turns'
// checkpoints, which hold each file before and after whoever changed it, and where there is none from the chat's tool calls —
// write_file, edit, a plugin's apply_patch, and shell commands that plainly change files (Vision.Core's ChangedFiles puts the two
// together). A row opens the file in code mode (or shows it in Explorer when it is outside the project); its ± button shows what
// changed in it.

public enum ChangedFilesScope { Latest, Whole }

public sealed class ChangedFilesPanel : UserControl
{
    public const string LatestLabel = "Latest prompt";
    public const string WholeLabel = "Whole chat";
    public const string Hint =
        "Files the agent writes, edits or deletes — with its file tools or with commands like Remove-Item, Move-Item, Set-Content, rm or > — appear here.";

    private readonly AppModel _model;
    private AgentHost Host => _model.Host;
    private readonly TextBlock _subtitle = Ui.Text("No chat open", 11.5, brushKey: "TextFillColorSecondaryBrush", wrap: false);
    private readonly Segment _latest;
    private readonly Segment _whole;
    private readonly TextBlock _totals = Ui.Text("", 11.5, brushKey: "TextFillColorSecondaryBrush", wrap: false);
    private readonly ListBox _list = new()
    {
        BorderThickness = new Thickness(0),
        Background = Brushes.Transparent,
        Padding = new Thickness(0, 4, 0, 6),
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
    };
    private readonly TextBlock _emptyTitle = Ui.Text("", 13, brushKey: "TextFillColorSecondaryBrush");
    private readonly StackPanel _empty;
    private readonly Popup _diff = new() { StaysOpen = false, Placement = PlacementMode.Left, AllowsTransparency = true, HorizontalOffset = -6 };
    private SessionVM? _watched;
    private bool _queued;
    /// <summary>The chat and span whose rows were read from the checkpoints. Until they are, what its tool calls say will do.</summary>
    private (SessionVM Chat, ChangedFilesScope Scope)? _readFor;
    private Task _reading = Task.CompletedTask;
    private bool _readAgain;
    /// <summary>Where the open diff goes once it is loaded (a newer diff replaces it).</summary>
    private ContentControl? _diffBody;

    public ChangedFilesPanel(AppModel model)
    {
        _model = model;
        var header = new DockPanel { Margin = new Thickness(12, 8, 10, 6) };
        var icon = Ui.Glyph(Icons.Document, 14, "AccentTextFillColorPrimaryBrush");
        icon.VerticalAlignment = VerticalAlignment.Top;
        icon.Margin = new Thickness(0, 2, 8, 0);
        DockPanel.SetDock(icon, Dock.Left);
        header.Children.Add(icon);
        var titles = new StackPanel();
        titles.Children.Add(Ui.Text("Changed Files", 14, FontWeights.SemiBold, wrap: false));
        titles.Children.Add(_subtitle);
        header.Children.Add(titles);

        _latest = new Segment(LatestLabel, () => SetScope(ChangedFilesScope.Latest));
        _whole = new Segment(WholeLabel, () => SetScope(ChangedFilesScope.Whole));
        var segments = new Border
        {
            CornerRadius = new CornerRadius(6), Padding = new Thickness(2), Margin = new Thickness(12, 0, 12, 6),
            HorizontalAlignment = HorizontalAlignment.Left, Child = Ui.Stack(Orientation.Horizontal, _latest, _whole),
        };
        segments.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
        _totals.Margin = new Thickness(14, 0, 12, 6);
        _totals.Typography.NumeralAlignment = FontNumeralAlignment.Tabular;

        _list.SetResourceReference(ItemsControl.ItemContainerStyleProperty, "NavListItem");
        _list.ItemTemplate = new DataTemplate { VisualTree = new FrameworkElementFactory(typeof(ChangedFileRow)) };
        VirtualizingPanel.SetIsVirtualizing(_list, true);
        VirtualizingPanel.SetVirtualizationMode(_list, VirtualizationMode.Recycling);
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        System.Windows.Automation.AutomationProperties.SetName(_list, "Changed files");
        // Enter opens the row the keyboard is on, as a click does.
        _list.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || RowOf(e.OriginalSource) is not { } item) return;
            e.Handled = true;
            Open(item.File);
        };
        // The keyboard comes into the list: its row shows as the one it is on.
        _list.GotKeyboardFocus += (_, e) =>
        {
            if (_list.SelectedItem is null && e.NewFocus is ListBoxItem row) row.IsSelected = true;
        };

        var emptyIcon = Ui.Glyph(Icons.Search, 22, "TextFillColorTertiaryBrush");
        emptyIcon.HorizontalAlignment = HorizontalAlignment.Center;
        _emptyTitle.TextAlignment = TextAlignment.Center;
        var hint = Ui.Text(Hint, 11.5, brushKey: "TextFillColorTertiaryBrush");
        hint.TextAlignment = TextAlignment.Center;
        _empty = new StackPanel { Margin = new Thickness(20, 30, 20, 20), Children = { emptyIcon, _emptyTitle, hint } };
        _emptyTitle.Margin = new Thickness(0, 8, 0, 6);

        var grid = new Grid();
        foreach (var height in new[] { GridLength.Auto, GridLength.Auto, GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star) })
            grid.RowDefinitions.Add(new RowDefinition { Height = height });
        var rule = Ui.Divider();
        Grid.SetRow(header, 0);
        Grid.SetRow(segments, 1);
        Grid.SetRow(_totals, 2);
        Grid.SetRow(rule, 3);
        Grid.SetRow(_list, 4);
        Grid.SetRow(_empty, 4);
        foreach (var child in new UIElement[] { header, segments, _totals, rule, _list, _empty }) grid.Children.Add(child);
        Content = grid;

        Host.PropertyChanged += OnHostChanged;
        Host.CheckpointsChanged += id =>
        {
            if (id == _watched?.Id) QueueRefresh();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) return;
            Watch(Host.Selected);
            Refresh();
        };
        Watch(Host.Selected);
        Refresh();
    }

    // MARK: What it lists

    /// <summary>The span shown, kept in Settings (the Mac keeps it per Mac too).</summary>
    public ChangedFilesScope Scope => _model.Config.ChangedFilesScope == "whole" ? ChangedFilesScope.Whole : ChangedFilesScope.Latest;

    public void SetScope(ChangedFilesScope scope)
    {
        _model.Config.ChangedFilesScope = scope == ChangedFilesScope.Whole ? "whole" : "latest";
        Refresh();
    }

    /// <summary>The rows for <paramref name="scope"/> as the chat's own tool calls tell them, without a look at the disk: what a chat
    /// just opened shows until <see cref="AgentHost.ChangedFilesAsync"/> has answered.</summary>
    public static IReadOnlyList<ChangedFile> Rows(SessionVM vm, ChangedFilesScope scope) => scope switch
    {
        ChangedFilesScope.Whole => FileEdits.Summarize(vm.EditRecords, null),
        _ => vm.LatestPromptId is { } prompt ? FileEdits.Summarize(vm.EditRecords, prompt) : [],
    };

    /// <summary>"4 files · +120 −35" — the counts only when some row has them.</summary>
    public static string Totals(IReadOnlyList<ChangedFile> rows)
    {
        var text = $"{rows.Count} file{(rows.Count == 1 ? "" : "s")}";
        if (rows.Any(r => r.Added is not null || r.Removed is not null))
            text += $" · +{rows.Sum(r => r.Added ?? 0)} −{rows.Sum(r => r.Removed ?? 0)}";
        return text;
    }

    public static string EmptyText(SessionVM? vm, ChangedFilesScope scope) =>
        vm is null ? "No chat open."
        : scope == ChangedFilesScope.Latest ? "The latest prompt hasn't changed any files."
        : "No files changed in this chat yet.";

    /// <summary>"C:\repo\src\a.cs\nEdited in 3 steps · last …" (no "last" for edits replayed from rows stored without a time).</summary>
    public static string RowTooltip(ChangedFile file) =>
        $"{file.Path}\n{file.Operation.Label()}{(file.Touches > 1 ? $" in {file.Touches} steps" : "")}"
        + (TranscriptStamp.Known(file.LastAt) is { } last ? $" · last {Formatting.Stamp(last)}" : "");

    /// <summary>The folder paths are shown relative to: the chat's project, or the folder it works in.</summary>
    public static string? Root(SessionVM? vm) => vm is null ? null : vm.WorkspacePath ?? vm.WorkingFolder;

    /// <summary>What the panel shows now (the self-test and the tests read it).</summary>
    public IReadOnlyList<ChangedFile> Shown { get; private set; } = [];

    public string ShownEmptyText => _empty.Visibility == Visibility.Visible ? _emptyTitle.Text : "";

    /// <summary>Bring the panel up to date. While it is on screen its rows are read from the checkpoints, off the UI thread; what it
    /// shows of the same chat stays until they are there.</summary>
    public void Refresh()
    {
        var vm = _watched;
        var scope = Scope;
        _latest.IsOn = scope == ChangedFilesScope.Latest;
        _whole.IsOn = scope == ChangedFilesScope.Whole;
        _subtitle.Text = vm?.Title ?? "No chat open";
        _subtitle.ToolTip = vm?.Title;
        if (vm is null || _readFor != (vm, scope))
        {
            _readFor = null;
            Show(vm, scope, vm is null ? [] : Rows(vm, scope));
        }
        if (IsVisible) _ = ReadAsync();
    }

    /// <summary>Read the rows and show them, one reading at a time: what changes meanwhile is read right after it.</summary>
    internal Task ReadAsync()
    {
        _readAgain = true;
        return _reading.IsCompleted ? _reading = ReadAllAsync() : _reading;
    }

    private async Task ReadAllAsync()
    {
        while (_readAgain)
        {
            _readAgain = false;
            var (vm, scope) = (_watched, Scope);
            if (vm is null) return;
            var rows = await Host.ChangedFilesAsync(vm, scope == ChangedFilesScope.Whole);
            // (Another chat or span meanwhile: Refresh has asked for a reading of its own.)
            if (!ReferenceEquals(vm, _watched) || scope != Scope) continue;
            _readFor = (vm, scope);
            Show(vm, scope, rows);
        }
    }

    private void Show(SessionVM? vm, ChangedFilesScope scope, IReadOnlyList<ChangedFile> rows)
    {
        Shown = rows;
        _totals.Text = rows.Count > 0 ? Totals(rows) : "";
        _totals.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _list.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _empty.Visibility = rows.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        _emptyTitle.Text = EmptyText(vm, scope);
        var root = Root(vm);
        var items = rows.Select(r => new ChangedFileItem(r, FileEdits.DisplayPath(r.Path, root), this)).ToList();
        if (_list.ItemsSource is List<ChangedFileItem> now && now.Count == items.Count
            && now.Zip(items).All(pair => pair.First.Shown == pair.Second.Shown && pair.First.File.Shows(pair.Second.File))) return;
        // The row that was chosen stays so, and keeps the keyboard.
        var chosen = (_list.SelectedItem as ChangedFileItem)?.File.Path;
        var hasKeyboard = _list.IsKeyboardFocusWithin;
        _list.ItemsSource = items;
        if (chosen is null) return;
        _list.SelectedItem = items.Find(i => FileEdits.SamePath(i.File.Path, chosen));
        if (!hasKeyboard || items.Count == 0) return;
        _list.UpdateLayout();
        (_list.SelectedItem is { } item && _list.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem row ? row : (UIElement)_list).Focus();
    }

    /// <summary>The row something in the list belongs to.</summary>
    private ChangedFileItem? RowOf(object source) =>
        source is DependencyObject element && ItemsControl.ContainerFromElement(_list, element) is ListBoxItem { DataContext: ChangedFileItem item } ? item : null;

    private void OnHostChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(AgentHost.SelectedId) or nameof(AgentHost.Selected))) return;
        Watch(Host.Selected);
        QueueRefresh();
    }

    private void Watch(SessionVM? session)
    {
        if (ReferenceEquals(_watched, session)) return;
        if (_watched is not null)
        {
            _watched.FileEditsChanged -= QueueRefresh;
            _watched.Entries.CollectionChanged -= OnEntriesChanged;
            _watched.ChangedFiles.CollectionChanged -= OnWorkChanged;
            _watched.Agents.CollectionChanged -= OnWorkChanged;
            _watched.PropertyChanged -= OnSessionChanged;
        }
        _watched = session;
        if (_watched is not null)
        {
            _watched.FileEditsChanged += QueueRefresh;
            _watched.Entries.CollectionChanged += OnEntriesChanged;
            _watched.ChangedFiles.CollectionChanged += OnWorkChanged;
            _watched.Agents.CollectionChanged += OnWorkChanged;
            _watched.PropertyChanged += OnSessionChanged;
        }
    }

    /// <summary>A file changed (by one of Claude Code's subagents, say, whose calls have no row), or a subagent went on to its next step:
    /// what it changed so far shows while it works.</summary>
    private void OnWorkChanged(object? sender, NotifyCollectionChangedEventArgs e) => QueueRefresh();

    /// <summary>A new prompt starts a new "latest prompt"; nothing else added to the timeline changes the rows.</summary>
    private void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset
            || e.NewItems?.OfType<MessageEntryVM>().Any(m => m.IsUser) == true
            || e.OldItems?.OfType<MessageEntryVM>().Any(m => m.IsUser) == true)
            QueueRefresh();
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SessionVM.Title)) _subtitle.Text = _watched?.Title ?? "No chat open";
    }

    private void QueueRefresh()
    {
        if (_queued) return;
        _queued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _queued = false;
            if (IsVisible) Refresh(); // (it is brought up to date when it comes on screen)
        });
    }

    // MARK: What a row does

    /// <summary>Into code mode's editor when the file is in the project; otherwise Explorer shows it. A deleted file shows its
    /// folder.</summary>
    internal void Open(ChangedFile file)
    {
        if (file.Operation == FileEditOperation.Deleted)
        {
            if (ExistingFolder(file.Path) is { } folder) ShellIntegration.RevealInExplorer(folder);
            return;
        }
        var project = _model.Project;
        var workspace = _watched?.WorkspacePath;
        if (Inside(file.Path, project) || (project is null && Inside(file.Path, workspace)))
        {
            _model.Mode = WorkspaceMode.Code;
            if (project is null && workspace is not null) _model.OpenProject(workspace, activateSession: false);
            _model.Code.Reveal(file.Path);
        }
        else ShellIntegration.RevealInExplorer(file.Path);
    }

    internal static void Reveal(ChangedFile file) => ShellIntegration.RevealInExplorer(file.Path);

    internal static void CopyPath(ChangedFile file)
    {
        try
        {
            Clipboard.SetText(file.Path);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // The clipboard is busy (another app holds it): nothing to do.
        }
    }

    private static bool Inside(string path, string? folder) =>
        folder is { Length: > 0 } && path.StartsWith(folder.TrimEnd('\\', '/') + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>The nearest folder of a path that still exists (a deleted file's own folder may be gone too).</summary>
    private static string? ExistingFolder(string path)
    {
        var folder = System.IO.Path.GetDirectoryName(path);
        while (folder is { Length: > 0 } && !System.IO.Directory.Exists(folder)) folder = System.IO.Path.GetDirectoryName(folder);
        return string.IsNullOrEmpty(folder) ? null : folder;
    }

    /// <summary>What changed in the file, in a popup beside the row (560 × 420), loaded off the UI thread.</summary>
    internal void ShowDiff(ChangedFile file, string shown, UIElement row)
    {
        var title = Ui.Text(shown, 12, FontWeights.SemiBold, wrap: false);
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.Margin = new Thickness(10);
        title.ToolTip = file.Path;
        var spinner = new Spinner { Width = 16, Height = 16, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        spinner.SetResourceReference(Spinner.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
        var body = new ContentControl { Focusable = false, Content = spinner };
        _diffBody = body;
        var dock = new DockPanel();
        DockPanel.SetDock(title, Dock.Top);
        var rule = Ui.Divider();
        DockPanel.SetDock(rule, Dock.Top);
        dock.Children.Add(title);
        dock.Children.Add(rule);
        dock.Children.Add(body);
        var frame = new Border { Width = 560, Height = 420, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Child = dock };
        frame.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        frame.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        _diff.Child = frame;
        _diff.PlacementTarget = row;
        _diff.IsOpen = true;
        _ = LoadDiffAsync(file, Root(_watched), body);
    }

    private async Task LoadDiffAsync(ChangedFile file, string? root, ContentControl body)
    {
        var store = Host.Checkpoints;
        FileDiffResult result;
        try
        {
            result = await Task.Run(() => ChangedFileDiff.LoadAsync(file, store, root));
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException
                                          or System.ComponentModel.Win32Exception or ArgumentException)
        {
            result = new FileDiffResult.Message(error.Message);
        }
        if (!ReferenceEquals(_diffBody, body)) return;
        switch (result)
        {
            case FileDiffResult.Lines lines:
                var viewer = new FlowDocumentScrollViewer
                {
                    Document = RewindWindow.Render(string.Join("\n", lines.Text)),
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    IsToolBarVisible = false,
                };
                body.Content = viewer;
                break;
            case FileDiffResult.Message message:
                var text = Ui.Text(message.Text, 12.5, brushKey: "TextFillColorSecondaryBrush");
                text.Margin = new Thickness(14);
                body.Content = text;
                break;
        }
    }

    /// <summary>One half of the Latest prompt | Whole chat switch.</summary>
    private sealed class Segment : Button
    {
        private readonly TextBlock _label;

        public Segment(string text, Action click)
        {
            _label = Ui.Text(text, 12, wrap: false);
            Content = _label;
            Padding = new Thickness(10, 3, 10, 3);
            SetResourceReference(StyleProperty, "SubtleButton");
            System.Windows.Automation.AutomationProperties.SetName(this, text);
            Click += (_, _) => click();
        }

        public bool IsOn
        {
            set
            {
                if (value) SetResourceReference(BackgroundProperty, "ControlFillColorDefaultBrush");
                else Background = Brushes.Transparent;
                _label.FontWeight = value ? FontWeights.SemiBold : FontWeights.Normal;
            }
        }
    }
}

/// <summary>A row's data: the file, its path as shown, and the panel that acts on it.</summary>
public sealed record ChangedFileItem(ChangedFile File, string Shown, ChangedFilesPanel Panel);

/// <summary>One file in the panel: what happened to it (A, M or D), where it is, and how many lines went in and out. Built
/// for whichever item it is given (the list recycles rows).</summary>
public sealed class ChangedFileRow : Border
{
    private readonly Button _diffButton;
    private ChangedFileItem? _item;

    public ChangedFileRow()
    {
        Padding = new Thickness(10, 4, 8, 4);
        Background = Brushes.Transparent;
        Cursor = Cursors.Hand;
        _diffButton = new Button { Content = "±", FontSize = 12, FontWeight = FontWeights.SemiBold, Opacity = 0, ToolTip = "Show what changed" };
        _diffButton.SetResourceReference(StyleProperty, "IconButton");
        _diffButton.Padding = new Thickness(5, 0, 5, 1);
        System.Windows.Automation.AutomationProperties.SetName(_diffButton, "Show what changed");
        _diffButton.Click += (_, e) =>
        {
            e.Handled = true;
            if (_item is { } item) item.Panel.ShowDiff(item.File, item.Shown, this);
        };
        MouseEnter += (_, _) => _diffButton.Opacity = 1;
        MouseLeave += (_, _) => _diffButton.Opacity = 0;
        _diffButton.GotKeyboardFocus += (_, _) => _diffButton.Opacity = 1;
        MouseLeftButtonUp += (_, e) =>
        {
            if (_item is { } item && !e.Handled) item.Panel.Open(item.File);
        };
        DataContextChanged += (_, _) => Build(DataContext as ChangedFileItem);
        Loaded += (_, _) => Dress();
    }

    /// <summary>The list's own row around this one is what the keyboard is on: the menu goes there, where the menu key and Shift+F10
    /// find it as a right-click does, and so does the name a screen reader says.</summary>
    private void Dress()
    {
        if (_item is not { } item || ItemsControl.ContainerFromElement(null, this) is not ListBoxItem row) return;
        row.ContextMenu = Menu(item);
        System.Windows.Automation.AutomationProperties.SetName(row, $"{item.File.Operation.Label()} {item.Shown}");
    }

    private void Build(ChangedFileItem? item)
    {
        _item = item;
        if (item is null)
        {
            Child = null;
            return;
        }
        var file = item.File;
        var brush = file.Operation switch
        {
            FileEditOperation.Created => "SystemFillColorSuccessBrush",
            FileEditOperation.Deleted => "SystemFillColorCriticalBrush",
            _ => "AccentTextFillColorPrimaryBrush",
        };
        // The badge: the letter in the operation's colour on a faint fill of it.
        var fill = new Border { CornerRadius = new CornerRadius(4), Opacity = 0.14 };
        fill.SetResourceReference(Border.BackgroundProperty, brush);
        var letter = new TextBlock
        {
            Text = file.Operation.Letter(), FontSize = 9.5, FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        letter.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
        letter.SetResourceReference(TextBlock.ForegroundProperty, brush);
        var badge = new Grid { Width = 16, Height = 16, Margin = new Thickness(0, 1, 8, 0), VerticalAlignment = VerticalAlignment.Top, ToolTip = file.Operation.Label() };
        badge.Children.Add(fill);
        badge.Children.Add(letter);
        DockPanel.SetDock(badge, Dock.Left);

        var counts = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 2, 0) };
        if (file.Added is { } added) counts.Children.Add(Count($"+{added}", "SystemFillColorSuccessBrush"));
        if (file.Removed is { } removed) counts.Children.Add(Count($"−{removed}", "SystemFillColorCriticalBrush"));
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { counts } };
        // (The button moves to the new row; the list recycles this view for another file.)
        if (_diffButton.Parent is Panel old) old.Children.Remove(_diffButton);
        right.Children.Add(_diffButton);
        DockPanel.SetDock(right, Dock.Right);

        var name = Ui.Text(FileEdits.NameOf(file.Path), 12, FontWeights.Medium, wrap: false);
        if (file.Operation == FileEditOperation.Deleted) name.TextDecorations = TextDecorations.Strikethrough;
        var lines = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { name } };
        var folder = FileEdits.FolderOf(item.Shown);
        if (folder.Length > 0)
        {
            var where = Ui.Text(folder.Length <= 48 ? folder : "…" + TextUtil.Suffix(folder, 47), 10.5, brushKey: "TextFillColorSecondaryBrush", wrap: false);
            lines.Children.Add(where);
        }

        var dock = new DockPanel { LastChildFill = true };
        dock.Children.Add(badge);
        dock.Children.Add(right);
        dock.Children.Add(lines);
        Child = dock;
        ToolTip = ChangedFilesPanel.RowTooltip(file);
        Dress();
    }

    private static TextBlock Count(string text, string brush)
    {
        var block = Ui.Text(text, 10.5, brushKey: brush, wrap: false);
        block.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
        block.Margin = new Thickness(4, 0, 0, 0);
        return block;
    }

    private ContextMenu Menu(ChangedFileItem item)
    {
        var deleted = item.File.Operation == FileEditOperation.Deleted;
        MenuItem Entry(string header, Action action, bool enabled = true)
        {
            var entry = new MenuItem { Header = header, IsEnabled = enabled };
            entry.Click += (_, _) => action();
            return entry;
        }
        return new ContextMenu
        {
            Items =
            {
                Entry(deleted ? "Show Folder in Explorer" : "Open", () => item.Panel.Open(item.File)),
                Entry("Show Diff", () => item.Panel.ShowDiff(item.File, item.Shown, this)),
                Entry("Reveal in Explorer", () => ChangedFilesPanel.Reveal(item.File), enabled: !deleted),
                new Separator(),
                Entry("Copy Path", () => ChangedFilesPanel.CopyPath(item.File)),
            },
        };
    }
}
