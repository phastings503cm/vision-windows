using System.Windows;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Chat;

// MARK: - "Use worktree" above the composer
//
// On an empty code chat in a git repository: the checkbox (remembered per repository). With it on, the first message makes the
// chat's own worktree and branch before it runs (AgentHost.AutoWorktree.cs), whether it is sent or added to the tasks (Ctrl+Enter
// on a free chat would run it at once). While git works the bar says "Creating worktree…", with Stop;
// when it can't, it says why and offers Edit Message, Try Again and Send in My Checkout. A message handed back (Edit Message, a
// Stop while git worked, or one kept across a quit) goes back in the box whole: its linked files and folders as chips, its
// attachments as chips.

public partial class ChatView
{
    private void HookWorktreeBar()
    {
        _model.Host.RepositoriesResolved += UpdateWorktreeBar;
        _model.Host.WorktreesChanged += UpdateWorktreeBar;
        _model.Config.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppConfig.WorktreeProjects)) UpdateWorktreeBar();
        };
        _model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(AppModel.Mode)) return;
            ResolveWorktreeRepository();
            UpdateWorktreeBar();
        };
    }

    /// <summary>Ask git (in the background) whether the chat's folder is a repository: the checkbox shows once it is known.</summary>
    private void ResolveWorktreeRepository()
    {
        if (_session is { WorkspacePath: { } cwd } session && _model.Host.OffersWorktreeChoice(session, _model.IsCodeMode))
            _ = _model.Host.ResolveRepositoryAsync(cwd);
    }

    private void UpdateWorktreeBar()
    {
        var session = _session;
        var setup = session?.WorktreeSetup;
        WorktreeCreating.Visibility = setup is WorktreeSetup.Creating ? Visibility.Visible : Visibility.Collapsed;
        var stopping = setup is WorktreeSetup.Creating { Stopping: true };
        WorktreeCreatingText.Text = stopping
            ? "Stopped: your message comes back to the box once git is done."
            : "Your message runs in its own branch once it's ready.";
        WorktreeStopButton.Visibility = stopping ? Visibility.Collapsed : Visibility.Visible;
        if (setup is WorktreeSetup.Failed failed)
        {
            WorktreeFailedText.Text = "Couldn't create a worktree for this chat. " + failed.Reason;
            WorktreeFailed.Visibility = Visibility.Visible;
        }
        else
        {
            WorktreeFailed.Visibility = Visibility.Collapsed;
        }
        var offers = session is { WorkspacePath: { } cwd } && _model.Host.OffersWorktreeChoice(session, _model.IsCodeMode)
                     && _model.Host.IsRepository(cwd) == true;
        WorktreeChoice.Visibility = offers ? Visibility.Visible : Visibility.Collapsed;
        if (!offers) return;
        var on = _model.Host.UsesWorktrees(session!.WorkspacePath!);
        UseWorktreeBox.IsChecked = on;
        WorktreeChoiceText.Text = on ? "This chat gets its own branch and folder when you send." : "Runs in your checkout.";
    }

    private void UseWorktree_Click(object sender, RoutedEventArgs e)
    {
        if (_session?.WorkspacePath is not { } cwd) return;
        _model.Host.SetUsesWorktrees(cwd, UseWorktreeBox.IsChecked == true);
        UpdateWorktreeBar();
        FocusComposer();
    }

    private void WorktreeStop_Click(object sender, RoutedEventArgs e)
    {
        if (_session is { } session) _model.Host.StopSession(session.Id);
    }

    private void WorktreeEdit_Click(object sender, RoutedEventArgs e)
    {
        if (_session is { } session) _model.Host.ReturnWorktreeSend(session);
    }

    private void WorktreeRetry_Click(object sender, RoutedEventArgs e)
    {
        if (_session is { } session) _model.Host.RetryWorktreeSend(session);
    }

    private void WorktreeCheckout_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { } session) return;
        FollowLatest(TranscriptFollow.Event.Sent);
        _model.Host.SendInMainCheckout(session);
        ScrollIfPinned();
    }

    /// <summary>Put a message the chat handed back into the box, after anything typed there since: what was typed as text,
    /// its linked files and folders as chips, its attachments as chips (read again, as when they were attached).</summary>
    private void TakeReturnedMessage()
    {
        if (_session is not { } session || _model.Host.TakeReturnedMessage(session) is not { } returned) return;
        var parts = PromptPaths.Split(returned.Text);
        var typed = parts.Linked.Count > 0 ? parts.Typed : returned.Text;
        if (typed.Length > 0)
            Composer.Text = Composer.Text.Trim().Length == 0 ? typed : Composer.Text.TrimEnd() + "\n\n" + typed;
        foreach (var link in parts.Linked)
        {
            if (!_links.Any(l => string.Equals(l.Bare, link.Bare, StringComparison.OrdinalIgnoreCase))) _links.Add(link);
        }
        foreach (var attachment in returned.Attachments) Add(attachment);
        Composer.CaretIndex = Composer.Text.Length;
        UpdateSendState();
    }
}
