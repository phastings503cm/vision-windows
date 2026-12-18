using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Vision.App.Model;
using Vision.App.Views.Dialogs;

namespace Vision.App.Views;

// MARK: - Worktrees and the chat archive in the window
//
// File › Use Worktrees for New Code Chats (shown for an open project that is a git repository, which is found out in the
// background when the menu opens or the project changes), the worktree bar's Merge Back… / Finish…, a worktree chat that couldn't
// be archived opening its merge instead, and Session › Chat Archive….

public partial class MainWindow
{
    private ChatArchiveWindow? _archiveWindow;

    private void InitWorktrees()
    {
        if (UseWorktreesItem.Parent is MenuItem fileMenu)
            fileMenu.SubmenuOpened += (_, _) =>
            {
                if (Model.Project is { } project && Model.Host.RepoStateOf(project).State == RepoState.Unknown) _ = UpdateUseWorktreesItemAsync();
                else UpdateUseWorktreesItem();
            };
        Model.PropertyChanged += OnModelChangedForWorktrees;
        Model.Host.RepoStateChanged += _ => UpdateUseWorktreesItem();
        Model.Config.WorktreeProjectsChanged += UpdateUseWorktreesItem;
        Model.FinishWorktreeRequested += session => _ = FinishWorktreeAsync(session);
        Model.Host.FinishWorktreeRequested += session => Dispatcher.BeginInvoke(() => _ = FinishWorktreeAsync(session));
        Model.ChatArchiveRequested += ShowChatArchive;
        _ = UpdateUseWorktreesItemAsync();
    }

    private void OnModelChangedForWorktrees(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppModel.Project)) _ = UpdateUseWorktreesItemAsync();
    }

    /// <summary>Find out (in the background) whether the open project is a repository, then show the menu's checkbox for it.</summary>
    private async Task UpdateUseWorktreesItemAsync()
    {
        UpdateUseWorktreesItem();
        if (Model.Project is { } project) await Model.Host.ResolveRepoAsync(project);
        UpdateUseWorktreesItem();
    }

    private void UpdateUseWorktreesItem()
    {
        var project = Model.Project;
        var repository = project is not null && Model.Host.RepoStateOf(project).State == RepoState.Repository;
        UseWorktreesItem.Visibility = repository ? Visibility.Visible : Visibility.Collapsed;
        UseWorktreesItem.IsChecked = repository && Model.Host.UsesWorktrees(project);
    }

    /// <summary>File › Use Worktrees for New Code Chats: the same per-repository choice as the box above a new code chat.</summary>
    private void UseWorktrees_Click(object sender, RoutedEventArgs e)
    {
        if (Model.Project is { } project) Model.Host.SetUsesWorktrees(project, UseWorktreesItem.IsChecked);
        UpdateUseWorktreesItem();
    }

    /// <summary>Finish a worktree chat (the worktree bar's Merge Back… / Finish…, the sidebar's Merge or Discard Worktree…, or a
    /// worktree chat that couldn't be archived): open it, say what its worktree holds, and merge it back into the branch it was cut
    /// from — or discard it — as the user chooses. Not Yet leaves everything as it is.</summary>
    private async Task FinishWorktreeAsync(SessionVM session)
    {
        if (Model.Host.Session(session.Id) is null || Model.Host.WorktreeFor(session.Id) is not { } reference || session.Running) return;
        if (Model.Host.SelectedId != session.Id) Model.Reveal(session.Id);
        var status = await Model.Host.WorktreeStatusFor(session.Id);
        var lines = new List<string>();
        if (!status.Exists) lines.Add("The worktree folder is already gone.");
        if (status.Ahead > 0) lines.Add($"{status.Ahead} commit{(status.Ahead == 1 ? "" : "s")} to merge");
        if (status.Behind > 0) lines.Add($"{reference.BaseBranch} has {status.Behind} newer commit{(status.Behind == 1 ? "" : "s")}");
        if (status.IsDirty) lines.Add($"{status.Changes.Count} uncommitted file{(status.Changes.Count == 1 ? "" : "s")}, committed first");
        if (!status.HasWork && status.Exists) lines.Add("Nothing to merge");
        var message = $"Merges {reference.Branch} into {reference.BaseBranch} in {reference.RepoPath}, then deletes the worktree and its " +
                      "branch. A merge that conflicts is aborted, so nothing changes.\n\n" + string.Join("\n", lines.Select(line => "• " + line));
        var choice = Dialog.Ask($"Finish “{session.Title}”?", message,
            new Dialog.Choice("Not Yet", IsCancel: true),
            new Dialog.Choice("Discard Work…", IsDestructive: true),
            new Dialog.Choice(status.HasWork ? $"Merge into {reference.BaseBranch}" : "Delete Worktree", IsDefault: true));
        if (choice == 2)
        {
            await Model.Host.MergeWorktreeAsync(session);
        }
        else if (choice == 1 && Dialog.Confirm("Discard this worktree's work?",
                     $"Uncommitted changes and commits on {reference.Branch} are deleted and can't be recovered. The main checkout is never touched.",
                     "Delete Worktree and Branch", destructive: true))
        {
            await Model.Host.DiscardWorktreeAsync(session);
        }
    }

    private void ChatArchive_Click(object sender, RoutedEventArgs e) => ShowChatArchive();

    /// <summary>Session › Chat Archive… (one window; asking again brings it to the front).</summary>
    private void ShowChatArchive()
    {
        if (_archiveWindow is { IsLoaded: true } open)
        {
            open.Activate();
            return;
        }
        _archiveWindow = new ChatArchiveWindow(Model) { Owner = this };
        _archiveWindow.Closed += (_, _) => _archiveWindow = null;
        _archiveWindow.Show();
    }
}
