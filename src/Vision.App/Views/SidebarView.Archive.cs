using System.Windows;
using System.Windows.Controls;
using Vision.App.Model;
using Vision.App.Views.Dialogs;

namespace Vision.App.Views;

// MARK: - Archive and worktree chats in a chat's right-click menu
//
// Archive moves a chat to the archive instead of deleting it (Session › Chat Archive… brings it back). A worktree chat offers Merge
// or Discard Worktree…, and Archive only while Settings › General › Clean up a worktree when its chat is archived is on (its
// worktree then goes with it when nothing would be lost). Both wait while the chat works. Delete… offers Archive Instead. As in
// Vision for macOS's sidebar.

public partial class SidebarView
{
    /// <summary>The right-click menu shows what fits the chat it was opened on.</summary>
    private void ChatMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu { DataContext: SessionVM session } menu) return;
        var worktree = _model.Host.WorktreeFor(session.Id) is not null;
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            switch (item.Tag as string)
            {
                case "worktree":
                    item.Visibility = worktree ? Visibility.Visible : Visibility.Collapsed;
                    item.IsEnabled = !session.Running;
                    break;
                case "archive":
                    // Archiving a worktree chat alone would strand its worktree: it is offered when the worktree can go with it.
                    item.Visibility = !worktree || _model.Config.CleanUpWorktreeWhenArchived ? Visibility.Visible : Visibility.Collapsed;
                    item.IsEnabled = !session.Running;
                    item.ToolTip = worktree
                        ? "Archive this chat, and remove its worktree and branch when they hold nothing that isn't merged"
                        : "Keep this chat in the archive (Session › Chat Archive…) instead of the sidebar";
                    break;
            }
        }
        // Force Stop, while the chat is stopping (SidebarView.RunControl.cs).
        OfferForceStop(menu, session);
    }

    private void Archive_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SessionVM session) _ = _model.ArchiveChatAsync(session);
    }

    private void FinishWorktree_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SessionVM session) _model.FinishWorktree(session);
    }

    private void ChatArchive_Click(object sender, RoutedEventArgs e) => _model.ShowChatArchive();

    /// <summary>Delete…, with Archive Instead while the chat isn't working.</summary>
    private void ConfirmDelete(SessionVM session, string message)
    {
        var choices = new List<Dialog.Choice> { new("Cancel", IsCancel: true), new("Delete", IsDefault: true, IsDestructive: true) };
        if (!session.Running)
        {
            message += " Archive keeps it out of the sidebar and lets you restore it later.";
            choices.Add(new Dialog.Choice("Archive Instead"));
        }
        switch (Dialog.Ask($"Delete “{session.Title}”?", message, [.. choices]))
        {
            case 1:
                _model.Host.DeleteSession(session.Id);
                break;
            case 2:
                _ = _model.ArchiveChatAsync(session);
                break;
        }
    }
}
