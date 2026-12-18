using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.App.Views.Dialogs;
using Vision.Core;

namespace Vision.App.Views;

/// <summary>Session › Chat Archive…: every chat that left the sidebar for the archive. Search them, read one, bring it back
/// (Restore) or remove it for good (Delete…). Searching and reading happen off the UI thread; a transcript read for a chat that is
/// no longer the one picked is dropped. The same window and words as Vision for macOS's archive sheet.</summary>
public sealed class ChatArchiveWindow : Window
{
    private readonly AppModel _model;
    private readonly TextBox _search = Ui.Field(placeholder: "Search titles and messages");
    private readonly TextBlock _count = Ui.Secondary("", 12);
    private readonly ListBox _list = new() { BorderThickness = new Thickness(0), Background = System.Windows.Media.Brushes.Transparent };
    private readonly TextBlock _empty = Ui.Secondary("", 12);
    private readonly TextBlock _detailTitle = Ui.Text("", 13.5, FontWeights.SemiBold, wrap: false);
    private readonly TextBlock _detailReason = Ui.Secondary("", 11.5);
    private readonly TextBox _transcript = new()
    {
        IsReadOnly = true,
        TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        BorderThickness = new Thickness(0),
        Padding = new Thickness(12),
        FontSize = 12.5,
        Background = System.Windows.Media.Brushes.Transparent,
    };
    private readonly Grid _detail = new();
    private readonly StackPanel _pick;
    private readonly DispatcherTimer _typing = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private CancellationTokenSource? _searching;
    private IReadOnlyList<ArchivedChat>? _results;
    /// <summary>Bumped each time another chat is picked, so a transcript read for an earlier pick is dropped.</summary>
    private int _reading;

    public ChatArchiveWindow(AppModel model)
    {
        _model = model;
        Title = "Chat Archive";
        Width = 920;
        Height = 620;
        MinWidth = 640;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "SolidBackgroundFillColorBaseBrush");

        // Header: the title, how many, and the folder.
        var header = new DockPanel { Margin = new Thickness(16, 14, 16, 10) };
        var reveal = Ui.Button("Show in Explorer", () => ShellIntegration.OpenFolder(_model.Host.Archive.Directory),
            tooltip: _model.Host.Archive.Directory);
        DockPanel.SetDock(reveal, Dock.Right);
        header.Children.Add(reveal);
        var titles = Ui.Stack(Orientation.Horizontal, Ui.Title("Chat Archive"), _count);
        _count.VerticalAlignment = VerticalAlignment.Bottom;
        _count.Margin = new Thickness(10, 0, 0, 4);
        header.Children.Add(titles);

        // Left: search and the list.
        _search.Margin = new Thickness(10, 0, 10, 8);
        _typing.Tick += (_, _) =>
        {
            _typing.Stop();
            _ = SearchAsync();
        };
        _search.TextChanged += (_, _) =>
        {
            _typing.Stop();
            _typing.Start();
        };
        _list.SetResourceReference(ItemsControl.ItemContainerStyleProperty, "NavListItem");
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        _list.SelectionChanged += (_, _) => ShowSelected();
        _empty.Margin = new Thickness(16, 8, 16, 0);
        var listPane = new DockPanel();
        DockPanel.SetDock(_search, Dock.Top);
        DockPanel.SetDock(_empty, Dock.Top);
        listPane.Children.Add(_search);
        listPane.Children.Add(_empty);
        listPane.Children.Add(_list);
        var listBorder = new Border { Child = listPane, BorderThickness = new Thickness(0, 1, 1, 0), Padding = new Thickness(0, 10, 0, 0) };
        listBorder.SetResourceReference(Border.BorderBrushProperty, "DividerStrokeColorDefaultBrush");
        listBorder.SetResourceReference(Border.BackgroundProperty, "LayerFillColorDefaultBrush");

        // Right: the chat picked, Restore and Delete…, and its transcript.
        var restore = Ui.Button("Restore", Restore, accent: true, tooltip: "Put this chat back in the sidebar and open it");
        var delete = Ui.Button("Delete…", Delete);
        var actions = Ui.Buttons(restore, delete);
        actions.VerticalAlignment = VerticalAlignment.Center;
        var detailHeader = new DockPanel { Margin = new Thickness(14, 12, 14, 10) };
        DockPanel.SetDock(actions, Dock.Right);
        detailHeader.Children.Add(actions);
        detailHeader.Children.Add(Ui.Stack(_detailTitle, _detailReason));
        _detail.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _detail.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _detail.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var divider = Ui.Divider();
        Grid.SetRow(divider, 1);
        Grid.SetRow(_transcript, 2);
        _detail.Children.Add(detailHeader);
        _detail.Children.Add(divider);
        _detail.Children.Add(_transcript);
        _detail.Visibility = Visibility.Collapsed;
        _pick = Ui.Stack(Ui.Subtitle("Pick a chat"), Ui.Secondary("Read it here, or restore it to the sidebar."));
        _pick.HorizontalAlignment = HorizontalAlignment.Center;
        _pick.VerticalAlignment = VerticalAlignment.Center;
        var right = new Grid();
        right.Children.Add(_pick);
        right.Children.Add(_detail);

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(320) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(right, 1);
        body.Children.Add(listBorder);
        body.Children.Add(right);

        var root = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(body);
        Content = root;

        _model.Host.ArchiveChanged += OnArchiveChanged;
        Closed += (_, _) =>
        {
            _model.Host.ArchiveChanged -= OnArchiveChanged;
            _typing.Stop();
            _searching?.Cancel();
        };
        Loaded += (_, _) =>
        {
            Reload();
            _search.Focus();
            // Read the folder again (a backup restored since launch brings its archive along); the list follows when it is read.
            _ = _model.Host.Archive.LoadAsync();
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape) Close();
        };
    }

    private IReadOnlyList<ArchivedChat> Visible => _results ?? _model.Host.Archive.Chats;

    private void OnArchiveChanged()
    {
        // The list changed (a chat archived, restored or deleted): search again over what is there now.
        if (_search.Text.Trim().Length > 0) _ = SearchAsync();
        else Reload();
    }

    private async Task SearchAsync()
    {
        _searching?.Cancel();
        var query = _search.Text.Trim();
        if (query.Length == 0)
        {
            _results = null;
            Reload();
            return;
        }
        var cancel = _searching = new CancellationTokenSource();
        var found = await ChatArchive.SearchAsync(query, _model.Host.Archive.Chats, cancel.Token);
        if (cancel.IsCancellationRequested) return;
        _results = found;
        Reload();
    }

    private void Reload()
    {
        var all = _model.Host.Archive.Chats;
        _count.Text = all.Count.ToString(CultureInfo.CurrentCulture);
        var selectedId = (_list.SelectedItem as FrameworkElement)?.Tag as string;
        _list.Items.Clear();
        foreach (var chat in Visible) _list.Items.Add(Row(chat));
        _empty.Text = Visible.Count > 0 ? "" : _search.Text.Trim().Length == 0 ? "Archived chats appear here." : "Nothing matches.";
        _empty.Visibility = _empty.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var again = _list.Items.OfType<FrameworkElement>().FirstOrDefault(item => item.Tag as string == selectedId);
        if (again is not null) _list.SelectedItem = again;
        else ShowSelected();
    }

    /// <summary>"app · Dec 15, 2:41 PM · archived 5m ago" — its project, when it started, when it was archived.</summary>
    internal static string Subtitle(ArchivedChat chat) =>
        string.Join(" · ", new[]
        {
            chat.Project,
            chat.StartedAt is { } started ? ShortStamp(started) : null,
            "archived " + Formatting.Relative(chat.ArchivedAt),
        }.Where(part => !string.IsNullOrEmpty(part)));

    private static string ShortStamp(DateTimeOffset date)
    {
        var local = date.ToLocalTime();
        return local.ToString("MMM d", CultureInfo.CurrentCulture) + ", " + local.ToString("t", CultureInfo.CurrentCulture);
    }

    private static FrameworkElement Row(ArchivedChat chat)
    {
        var title = Ui.Text(chat.Title, 12.5, wrap: false);
        var subtitle = Ui.Text(Subtitle(chat), 11, brushKey: "TextFillColorSecondaryBrush", wrap: false);
        if (chat.StartedAt is { } started) subtitle.ToolTip = "Started " + Formatting.FullStamp(started);
        var panel = Ui.Stack(title, subtitle);
        panel.Margin = new Thickness(2, 3, 2, 3);
        panel.Tag = chat.Id;
        panel.ToolTip = chat.Reason is { } reason ? $"{chat.Title}\n{reason}" : chat.Title;
        return panel;
    }

    private ArchivedChat? Selected =>
        (_list.SelectedItem as FrameworkElement)?.Tag is string id ? Visible.FirstOrDefault(c => c.Id == id) : null;

    private async void ShowSelected()
    {
        var reading = ++_reading;
        if (Selected is not { } chat)
        {
            _detail.Visibility = Visibility.Collapsed;
            _pick.Visibility = Visibility.Visible;
            _transcript.Text = "";
            return;
        }
        _pick.Visibility = Visibility.Collapsed;
        _detail.Visibility = Visibility.Visible;
        _detailTitle.Text = chat.Title;
        _detailReason.Text = chat.Reason ?? "";
        _detailReason.Visibility = chat.Reason is null ? Visibility.Collapsed : Visibility.Visible;
        _transcript.Text = "";
        var text = await Task.Run(() => ChatArchive.Transcript(chat));
        // Another chat was picked while this one was read: its text must not show under the new title.
        if (reading != _reading) return;
        _transcript.Text = text;
        _transcript.ScrollToHome();
    }

    private void Restore()
    {
        if (Selected is not { } chat) return;
        _model.RestoreArchivedChat(chat.Id);
        Close();
    }

    private void Delete()
    {
        if (Selected is not { } chat) return;
        if (Dialog.Ask($"Delete “{chat.Title}” for good?", "Its files are removed from the archive and can't be recovered.",
                new Dialog.Choice("Cancel", IsCancel: true), new Dialog.Choice("Delete Forever", IsDefault: true, IsDestructive: true)) != 1) return;
        _model.Host.DeleteArchivedForever(chat.Id);
    }
}
