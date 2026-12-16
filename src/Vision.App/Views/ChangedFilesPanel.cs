using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views;

// MARK: - Changed files (Ctrl+Shift+G, or the Files tab of the right column)
//
// Every file the open chat's agent created, edited or deleted — for the latest prompt or the whole chat — with the lines added
// and removed, and the selected file's diff below. The rows come from the chat's checkpoints (ChangedFiles), the running turn
// measured as it goes; they are worked out again when a tool changes files, a turn ends or is rewound, or a prompt is sent —
// never per streamed token. Double-click (or Enter) opens a file in code mode when it is in the project, otherwise in Explorer.
// The Mac's panel is ChatMeta.swift (⇧⌘E there; Ctrl+Shift+E is Toggle Sidebar here).

/// <summary>The Files tab: the open chat's changed files, their +/− counts, and the selected one's diff.</summary>
public sealed class ChangedFilesPanel : UserControl
{
    private readonly AppModel _model;
    private AgentHost Host => _model.Host;
    private readonly TextBlock _subtitle = Ui.Text("", 11.5, brushKey: "TextFillColorTertiaryBrush", wrap: false);
    private readonly TextBlock _totals = Ui.Text("", 11.5, brushKey: "TextFillColorSecondaryBrush", wrap: false);
    private readonly Button _latest;
    private readonly Button _whole;
    private readonly ListBox _list = new();
    private readonly StackPanel _empty = new() { Margin = new Thickness(18, 36, 18, 18) };
    private readonly FlowDocumentScrollViewer _diff = new();
    private readonly Border _diffHost;
    private readonly RowDefinition _diffRow = new() { Height = new GridLength(0) };
    private SessionVM? _watched;
    private IReadOnlyList<ChangedFile> _rows = [];
    private string? _selectedPath;
    private string _diffStamp = "";
    private bool _queued;
    private int _generation;

    public ChangedFilesPanel(AppModel model)
    {
        _model = model;
        var header = new StackPanel { Margin = new Thickness(12, 8, 12, 6) };
        header.Children.Add(Ui.Text("Changed Files", 14, FontWeights.SemiBold, wrap: false));
        _subtitle.TextTrimming = TextTrimming.CharacterEllipsis;
        header.Children.Add(_subtitle);

        // Latest prompt | Whole chat.
        _latest = Segment("Latest prompt", "The files the latest prompt's turn changed", () => SetWholeChat(false));
        _whole = Segment("Whole chat", "Every file this chat's turns changed", () => SetWholeChat(true));
        var segments = new Border
        {
            CornerRadius = new CornerRadius(6), Padding = new Thickness(2), HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 8, 0, 0), Child = Ui.Stack(Orientation.Horizontal, _latest, _whole),
        };
        segments.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
        header.Children.Add(segments);
        _totals.Margin = new Thickness(0, 6, 0, 0);
        header.Children.Add(_totals);

        _list.BorderThickness = new Thickness(0);
        _list.Background = Brushes.Transparent;
        _list.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        _list.SelectionChanged += (_, _) =>
        {
            if (_list.SelectedItem is ListBoxItem { Tag: ChangedFile file }) _selectedPath = file.Path;
            ShowDiff();
        };
        _list.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || _list.SelectedItem is not ListBoxItem { Tag: ChangedFile file }) return;
            e.Handled = true;
            Open(file);
        };
        _empty.Visibility = Visibility.Collapsed;

        _diff.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _diff.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        _diffHost = new Border { Child = _diff, BorderThickness = new Thickness(0, 1, 0, 0) };
        _diffHost.SetResourceReference(Border.BorderBrushProperty, "DividerStrokeColorDefaultBrush");

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(_diffRow);
        var listArea = new Grid();
        listArea.Children.Add(_list);
        listArea.Children.Add(_empty);
        Grid.SetRow(header, 0);
        Grid.SetRow(listArea, 1);
        Grid.SetRow(_diffHost, 2);
        grid.Children.Add(header);
        grid.Children.Add(listArea);
        grid.Children.Add(_diffHost);
        Content = grid;

        Host.PropertyChanged += OnHostChanged;
        Host.CheckpointsChanged += chatId =>
        {
            if (chatId == _watched?.Id) QueueRefresh();
        };
        _model.Config.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppConfig.ChangedFilesWholeChat)) QueueRefresh();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) return;
            Watch(Host.Selected);
            QueueRefresh();
        };
        Watch(Host.Selected);
        ShowScope();
    }

    private ChangedFilesScope Scope => _model.Config.ChangedFilesWholeChat ? ChangedFilesScope.WholeChat : ChangedFilesScope.LatestPrompt;

    private void SetWholeChat(bool whole)
    {
        _model.Config.ChangedFilesWholeChat = whole;
        ShowScope();
    }

    private void ShowScope()
    {
        Mark(_latest, !_model.Config.ChangedFilesWholeChat);
        Mark(_whole, _model.Config.ChangedFilesWholeChat);
    }

    private void OnHostChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(AgentHost.SelectedId) or nameof(AgentHost.Selected))) return;
        _selectedPath = null;
        Watch(Host.Selected);
        QueueRefresh();
    }

    private void Watch(SessionVM? session)
    {
        if (ReferenceEquals(_watched, session)) return;
        if (_watched is not null)
        {
            _watched.FileEditsChanged -= QueueRefresh;
            _watched.PromptsChanged -= QueueRefresh;
        }
        _watched = session;
        if (_watched is not null)
        {
            _watched.FileEditsChanged += QueueRefresh;
            _watched.PromptsChanged += QueueRefresh;
        }
    }

    /// <summary>Work the rows out again soon (once, however many changes arrive meanwhile) — only while the panel shows.</summary>
    private void QueueRefresh()
    {
        if (_queued) return;
        _queued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _queued = false;
            if (IsVisible) Refresh();
        });
    }

    /// <summary>Read the chat's checkpoints (and measure the running turn) off the UI thread, then show the rows.</summary>
    public void Refresh()
    {
        ShowScope();
        var generation = ++_generation;
        if (_watched is not { } vm)
        {
            _subtitle.Text = "No chat open";
            Show([], null);
            return;
        }
        _subtitle.Text = vm.Title;
        _subtitle.ToolTip = vm.Title;
        var scope = Scope;
        Host.ChangedFilesAsync(vm, scope).ContinueWith(t =>
        {
            // A newer refresh (another chat, another scope) wins.
            if (generation != _generation || !ReferenceEquals(vm, _watched)) return;
            Show(t.IsCompletedSuccessfully ? t.Result : [], vm);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void Show(IReadOnlyList<ChangedFile> rows, SessionVM? vm)
    {
        _rows = rows;
        _totals.Text = rows.Count > 0 ? ChangedFiles.Totals(rows) : "";
        _totals.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _empty.Children.Clear();
        _empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (rows.Count == 0)
        {
            var glyph = Ui.Glyph(Icons.Search, 22, "TextFillColorTertiaryBrush");
            glyph.HorizontalAlignment = HorizontalAlignment.Center;
            var line = Ui.Text(ChangedFiles.Empty(Scope, vm is not null), 12.5, brushKey: "TextFillColorSecondaryBrush");
            line.TextAlignment = TextAlignment.Center;
            line.Margin = new Thickness(0, 8, 0, 4);
            var note = Ui.Text(ChangedFiles.Explanation, 11.5, brushKey: "TextFillColorTertiaryBrush");
            note.TextAlignment = TextAlignment.Center;
            _empty.Children.Add(glyph);
            _empty.Children.Add(line);
            _empty.Children.Add(note);
        }
        var root = vm is null ? null : Root(vm);
        _list.Items.Clear();
        ListBoxItem? keep = null;
        foreach (var file in rows)
        {
            var item = Row(file, root);
            _list.Items.Add(item);
            if (string.Equals(file.Path, _selectedPath, StringComparison.OrdinalIgnoreCase)) keep = item;
        }
        // The selection (and the diff it shows) survives a refresh while its file is still listed.
        if (keep is not null) _list.SelectedItem = keep;
        else
        {
            _selectedPath = null;
            ShowDiff();
        }
    }

    /// <summary>Where the chat works: paths are shown relative to it.</summary>
    private static string Root(SessionVM vm) => vm.WorkspacePath ?? vm.WorkingFolder;

    private ListBoxItem Row(ChangedFile file, string? root)
    {
        var (key, fallback) = file.Change switch
        {
            CheckpointChange.Created => ("SystemFillColorSuccessBrush", Colors.SeaGreen),
            CheckpointChange.Deleted => ("SystemFillColorCriticalBrush", Colors.IndianRed),
            _ => ("AccentTextFillColorPrimaryBrush", Colors.SteelBlue),
        };
        var tint = ThemeService.Brush(key, fallback);
        var tintColor = tint is SolidColorBrush solid ? solid.Color : fallback;
        var badge = new Border
        {
            Width = 18, Height = 18, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Color.FromArgb(0x24, tintColor.R, tintColor.G, tintColor.B)),
            Child = new TextBlock
            {
                Text = file.Letter, FontSize = 10, FontWeight = FontWeights.Bold, Foreground = tint,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
            ToolTip = file.Label,
        };
        var shown = CheckpointRewind.Display(file.Path, root);
        var name = Ui.Text(Path.GetFileName(file.Path), 12.5, FontWeights.Medium, wrap: false);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        if (file.Change == CheckpointChange.Deleted) name.TextDecorations = TextDecorations.Strikethrough;
        var lines = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        lines.Children.Add(name);
        var folder = Path.GetDirectoryName(shown.Replace('/', Path.DirectorySeparatorChar)) ?? "";
        if (folder.Length > 0)
        {
            var where = Ui.Text(folder.Replace('\\', '/'), 10.5, brushKey: "TextFillColorTertiaryBrush", wrap: false);
            where.TextTrimming = TextTrimming.CharacterEllipsis;
            lines.Children.Add(where);
        }
        var counts = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        if (file.Binary) counts.Children.Add(Ui.Text("binary", 11, brushKey: "TextFillColorTertiaryBrush", wrap: false));
        else
        {
            var added = Ui.Text($"+{file.Added}", 11, brushKey: "SystemFillColorSuccessBrush", wrap: false);
            var removed = Ui.Text($"−{file.Removed}", 11, brushKey: "SystemFillColorCriticalBrush", wrap: false);
            removed.Margin = new Thickness(5, 0, 0, 0);
            foreach (var text in new[] { added, removed }) text.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
            counts.Children.Add(added);
            counts.Children.Add(removed);
        }
        var dock = new DockPanel();
        DockPanel.SetDock(badge, Dock.Left);
        DockPanel.SetDock(counts, Dock.Right);
        dock.Children.Add(badge);
        dock.Children.Add(counts);
        dock.Children.Add(lines);

        var item = new ListBoxItem
        {
            Content = dock, Tag = file, Padding = new Thickness(8, 4, 8, 4),
            ToolTip = $"{file.Path}\n{file.Label}{(file.Turns > 1 ? $" in {file.Turns} turns" : "")} · last {Formatting.Stamp(file.LastAt)}" +
                      "\nDouble-click to open it",
        };
        item.MouseDoubleClick += (_, e) =>
        {
            e.Handled = true;
            Open(file);
        };
        var menu = new ContextMenu();
        menu.Items.Add(MenuItem(file.Change == CheckpointChange.Deleted ? "Show Folder in Explorer" : "Open", () => Open(file)));
        var reveal = MenuItem("Reveal in Explorer", () => ShellIntegration.RevealInExplorer(file.Path));
        reveal.IsEnabled = file.Change != CheckpointChange.Deleted;
        menu.Items.Add(reveal);
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuItem("Copy Path", () =>
        {
            try { Clipboard.SetText(file.Path); } catch (Exception) { } // a clipboard another app holds: nothing to do
        }));
        item.ContextMenu = menu;
        return item;
    }

    private static MenuItem MenuItem(string header, Action click)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => click();
        return item;
    }

    /// <summary>The selected file's diff across the span, worked out off the UI thread (a long file takes a moment).</summary>
    private void ShowDiff()
    {
        if (_list.SelectedItem is not ListBoxItem { Tag: ChangedFile file } || _watched is not { } vm)
        {
            _diffStamp = "";
            _diffRow.Height = new GridLength(0);
            _diffHost.Visibility = Visibility.Collapsed;
            return;
        }
        _diffRow.Height = new GridLength(1.4, GridUnitType.Star);
        _diffHost.Visibility = Visibility.Visible;
        // Rebuilt only when what it shows changed, so a refresh doesn't lose the scroll position or the text selected in it.
        var stamp = $"{file.Path}|{file.Before}|{file.After}|{file.Added}|{file.Removed}|{file.Late}";
        if (stamp == _diffStamp) return;
        _diffStamp = stamp;
        var store = Host.Checkpoints;
        var root = Root(vm);
        _diff.Document = RewindWindow.Render("…");
        _ = Task.Run(() => ChangedFiles.Diff(store, file, root)).ContinueWith(t =>
        {
            if (stamp == _diffStamp) _diff.Document = RewindWindow.Render(t.IsCompletedSuccessfully ? t.Result : "The diff couldn't be worked out.");
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>Into code mode's editor when the file is in the open project or the chat's; otherwise Explorer shows it (a deleted
    /// file's folder).</summary>
    private void Open(ChangedFile file)
    {
        var folders = new[] { _model.Project, _watched?.WorkspacePath }.OfType<string>();
        if (file.Change == CheckpointChange.Deleted || !File.Exists(file.Path)
            || !folders.Any(folder => !Path.IsPathRooted(CheckpointRewind.Display(file.Path, folder))))
        {
            ShellIntegration.RevealInExplorer(file.Path);
            return;
        }
        _model.Mode = WorkspaceMode.Code;
        if (_model.Project is null && _watched?.WorkspacePath is { } root) _model.OpenProject(root, activateSession: false);
        _model.Code.Reveal(file.Path);
    }

    private static Button Segment(string text, string tooltip, Action click)
    {
        var button = new Button { Content = Ui.Text(text, 12, wrap: false), Padding = new Thickness(10, 3, 10, 3), ToolTip = tooltip };
        button.SetResourceReference(StyleProperty, "SubtleButton");
        System.Windows.Automation.AutomationProperties.SetName(button, text);
        button.Click += (_, _) => click();
        return button;
    }

    private static void Mark(Button button, bool on)
    {
        if (on) button.SetResourceReference(BackgroundProperty, "ControlFillColorDefaultBrush");
        else button.Background = Brushes.Transparent;
        if (button.Content is TextBlock label) label.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
    }

    /// <summary>Select the first row, showing its diff (the self-test).</summary>
    internal void SelfTestSelectFirst()
    {
        if (_list.Items.Count > 0) _list.SelectedIndex = 0;
    }

    /// <summary>The rows showing now (the self-test reads them).</summary>
    internal IReadOnlyList<ChangedFile> SelfTestRows => _rows;
}
