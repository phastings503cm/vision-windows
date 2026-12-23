using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.App.Views.Dialogs;
using Vision.Core;

namespace Vision.App.Views;

/// <summary>Projects and chats. Anything running sorts to the top and stays reachable without
/// opening its chat.</summary>
public partial class SidebarView : UserControl
{
    private AppModel _model = null!;
    private ListCollectionView _chats = null!;
    private bool _syncingSelection;
    private readonly DispatcherTimer _clock;

    /// <summary>Everything working right now, at the top of the sidebar (made once the model is attached).</summary>
    public ActiveAgentsPanel? ActiveAgents { get; private set; }

    public SidebarView()
    {
        InitializeComponent();
        // "5m ago" labels move on their own.
        _clock = new DispatcherTimer(TimeSpan.FromSeconds(45), DispatcherPriority.Background, (_, _) =>
        {
            foreach (var session in _model.Host.Sessions) session.RefreshRelativeTime();
        }, Dispatcher);
    }

    public void Attach(AppModel model)
    {
        _model = model;
        DataContext = model;
        ActiveAgentsHost.Content = ActiveAgents = new ActiveAgentsPanel(model);
        _chats = new ListCollectionView(model.Host.Sessions);
        _chats.IsLiveFiltering = true;
        _chats.LiveFilteringProperties.Add(nameof(SessionVM.IsAgent));
        // Working chats first, each part in the host's own newest-first order (re-sorted when a turn ends): a tool call or a
        // token in a background chat no longer re-sorts the list, and running rows don't trade places under the pointer.
        _chats.SortDescriptions.Add(new SortDescription(nameof(SessionVM.Running), ListSortDirection.Descending));
        _chats.SortDescriptions.Add(new SortDescription(nameof(SessionVM.ListOrder), ListSortDirection.Ascending));
        _chats.IsLiveSorting = true;
        _chats.LiveSortingProperties.Add(nameof(SessionVM.Running));
        _chats.LiveSortingProperties.Add(nameof(SessionVM.ListOrder));
        _chats.IsLiveFiltering = true;
        _chats.LiveFilteringProperties.Add(nameof(SessionVM.Title));
        ChatList.ItemsSource = _chats;

        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppModel.Project)) UpdateProject();
        };
        model.Host.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AgentHost.SelectedId)) SyncSelection();
        };
        model.Host.Sessions.CollectionChanged += OnSessionsChanged;
        model.Config.RecentProjects.CollectionChanged += (_, _) => UpdateProject();

        UpdateProject();
        OnSessionsChanged(null, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        SyncSelection();
        _clock.Start();
    }

    private void OnSessionsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var count = _model.Host.Sessions.Count;
        EmptyChats.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        // Search only earns its space once there is something to search.
        SearchBox.Visibility = count > 8 || SearchBox.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateProject()
    {
        var project = _model.Project;
        ProjectCard.Visibility = project is null ? Visibility.Collapsed : Visibility.Visible;
        ProjectName.Text = _model.ProjectName ?? "";
        var branch = project is null ? null : ProjectContext.GitBranch(project);
        ProjectBranch.Text = branch is null ? project ?? "" : $"⎇ {branch}";
        var recents = _model.Config.LiveRecentProjects
            .Where(p => !string.Equals(p, project, StringComparison.OrdinalIgnoreCase)).ToList();
        RecentList.ItemsSource = recents;
        RecentExpander.Visibility = recents.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SyncSelection()
    {
        _syncingSelection = true;
        try
        {
            ChatList.SelectedItem = _model.Host.Selected;
            if (ChatList.SelectedItem is not null) ChatList.ScrollIntoView(ChatList.SelectedItem);
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    private void ChatList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection || ChatList.SelectedItem is not SessionVM session) return;
        if (session.Id != _model.Host.SelectedId) _model.Select(session.Id);
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        var query = SearchBox.Text.Trim();
        // Agent mode's threads belong to Agent mode, not to the chat list (the Mac's sidebar does the same).
        // Always a filter, so agent threads never show; the search narrows it when there is one.
        _chats.Filter = item => item is SessionVM s && !s.IsAgent
                               && (query.Length == 0 || s.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase));
    }

    private void ChatList_KeyDown(object sender, KeyEventArgs e)
    {
        if (ChatList.SelectedItem is not SessionVM session) return;
        if (e.Key == Key.F2)
        {
            Rename(session);
            e.Handled = true;
        }
        else if (e.Key == Key.Delete)
        {
            Delete(session);
            e.Handled = true;
        }
    }

    private static SessionVM? SessionOf(object sender) => (sender as FrameworkElement)?.DataContext as SessionVM;

    private void Rename(SessionVM session)
    {
        if (Dialog.Prompt("Rename Chat", "A title for this chat:", session.Title, "Rename") is { } title)
            _model.Host.RenameSession(session.Id, title);
    }

    private void Delete(SessionVM session)
    {
        var message = "The conversation is removed from this computer. This can't be undone.";
        // A chat without a project may have made files in its scratch folder: say where they go.
        if (session.IsPlain && PlainChat.FileCount(session.Id) is var files and > 0)
            message += $" The {(files == 1 ? "file" : $"{(files >= 1000 ? "1,000+" : files.ToString(System.Globalization.CultureInfo.CurrentCulture))} files")} it made in its scratch folder " +
                       $"({PlainChat.Folder(session.Id)}) {(files == 1 ? "goes" : "go")} to the Recycle Bin.";
        // Archive keeps it out of the sidebar and lets it come back (SidebarView.Archive.cs).
        ConfirmDelete(session, message);
    }

    private void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (SessionOf(sender) is { } session) Rename(session);
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (SessionOf(sender) is { } session) Delete(session);
    }

    private void StopSession_Click(object sender, RoutedEventArgs e)
    {
        if (SessionOf(sender) is { } session) _model.Host.StopSession(session.Id);
        e.Handled = true;
    }

    private void RevealSessionProject_Click(object sender, RoutedEventArgs e)
    {
        if (SessionOf(sender)?.WorkspacePath is { } path) ShellIntegration.OpenFolder(path);
    }

    private void CopyTranscript_Click(object sender, RoutedEventArgs e)
    {
        if (SessionOf(sender) is not { } session) return;
        _model.Host.Hydrate(session);
        var text = string.Join("\n\n", session.Entries.Select(entry => entry switch
        {
            MessageEntryVM { IsUser: true } m => "## You\n\n" + m.Text,
            MessageEntryVM { IsAssistant: true } m => "## Assistant\n\n" + m.Text,
            MessageEntryVM m => "> " + m.Text.Replace("\n", "\n> "),
            ToolEntryVM t => $"- {t.Label} `{t.Preview}` → {t.Summary ?? (t.IsOk == false ? "failed" : "ok")}",
            CompactionEntryVM c => $"--- compacted {c.Removed} earlier messages ---",
            CheckpointEntryVM k => $"- {k.Title} {k.LineSummary}{(k.HasStatus ? " · " + k.Status : "")}".TrimEnd(),
            ShotsEntryVM p => string.Join("\n", p.Pictures.Select(s => $"*{p.Title}: {s.Path ?? s.Name}*")),
            // As Vision for macOS copies them (0.26): a tick in italics, and the plan as it was left.
            TicksEntryVM k => $"*✓ {k.Line}*",
            TodosEntryVM list => string.Join("\n", list.Items.Select(i => $"- [{(i.Status == TodoStatus.Completed ? "x" : " ")}] {i.Content}")),
            _ => null,
        }).Where(s => s is not null));
        try { Clipboard.SetText(text); } catch (Exception) { }
    }

    private void ExportMarkdown_Click(object sender, RoutedEventArgs e)
    {
        if (SessionOf(sender) is { } session) _model.ExportChat(session.Id, json: false, Window.GetWindow(this));
    }

    private void ExportJson_Click(object sender, RoutedEventArgs e)
    {
        if (SessionOf(sender) is { } session) _model.ExportChat(session.Id, json: true, Window.GetWindow(this));
    }

    private void SendToGuardian_Click(object sender, RoutedEventArgs e)
    {
        if (SessionOf(sender) is { } session) _ = _model.SendChatToGuardianAsync(session.Id);
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e) => _model.ChooseProject();

    private void Recent_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string path) _model.OpenProject(path);
    }

    private void ForgetRecent_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string path) _model.ForgetProject(path);
    }

    private void RevealProject_Click(object sender, RoutedEventArgs e)
    {
        if (_model.Project is { } project) ShellIntegration.OpenFolder(project);
    }

    private void CopyProjectPath_Click(object sender, RoutedEventArgs e)
    {
        if (_model.Project is { } project)
            try { Clipboard.SetText(project); } catch (Exception) { }
    }

    private void ProjectTerminal_Click(object sender, RoutedEventArgs e)
    {
        _model.Mode = WorkspaceMode.Code;
        _model.Code.NewTerminal();
    }

    private void CloseProject_Click(object sender, RoutedEventArgs e) => _model.CloseProject();

    private void NewChat_Click(object sender, RoutedEventArgs e) => _model.NewChat();

    private void NewPlainChat_Click(object sender, RoutedEventArgs e) => _model.NewPlainChat();

    private void Settings_Click(object sender, RoutedEventArgs e) => _model.ShowSettings();

    private void Skills_Click(object sender, RoutedEventArgs e) => _model.ShowSettings(SettingsTab.Skills);
}
