using System.IO;

namespace Vision.App.Model;

// MARK: - Worktree chats and the chat archive at the app's level
//
// The open project follows a chat into the worktree made for its first message (the file tree, editor and terminal go with it), a
// new code chat started while another chat's worktree is open starts in the repository itself (and gets a worktree of its own),
// and the archive's chat opened in place of an archived one opens the way a click does. As in Vision for macOS (AppModel
// followIntoWorktree, newCodeChatFolder, archiveWorktreeChat).

public sealed partial class AppModel
{
    /// <summary>The worktree bar's Merge Back… / Finish…, and the sidebar's Merge or Discard Worktree…: the window says what the
    /// worktree holds and merges it back, or discards it, as the user chooses.</summary>
    public event Action<SessionVM>? FinishWorktreeRequested;

    /// <summary>Session › Chat Archive…, and the sidebar's archive button.</summary>
    public event Action? ChatArchiveRequested;

    private void InitWorktrees()
    {
        Host.WorktreeAttached += FollowIntoWorktree;
        Host.ChatArchived += (_, next) =>
        {
            if (next is not null) Select(next);
        };
    }

    /// <summary>The chat moved into the worktree made for its first message: when it is the one on screen, the file tree, editor
    /// and terminal follow it there, as they do when a worktree chat is selected (without adding the worktree to Open Recent).</summary>
    private void FollowIntoWorktree(SessionVM session)
    {
        if (Host.SelectedId != session.Id || Host.WorktreeFor(session.Id) is not { } reference) return;
        if (SamePath(Project, reference.WorktreePath) || !Directory.Exists(reference.WorktreePath)) return;
        OpenProject(reference.WorktreePath, activateSession: false, remember: false);
    }

    /// <summary>Where a new code chat starts: the open project — except that with Use worktree on, a new chat started while another
    /// chat's worktree is open starts in the repository itself, and gets a worktree of its own.</summary>
    private string? NewCodeChatFolder()
    {
        if (Project is not { } path) return null;
        var owner = Host.AllWorktrees.Values.FirstOrDefault(r => SamePath(r.WorktreePath, path));
        return owner is not null && Host.UsesWorktrees(owner.RepoPath) ? owner.RepoPath : path;
    }

    /// <summary>Ask the window to finish a worktree chat: merge its branch back, or discard it.</summary>
    public void FinishWorktree(SessionVM session) => FinishWorktreeRequested?.Invoke(session);

    public void ShowChatArchive() => ChatArchiveRequested?.Invoke();

    /// <summary>Archive from the sidebar: a worktree chat (with Settings › General › Clean up a worktree when its chat is archived on)
    /// takes its worktree and branch with it when nothing would be lost; any other chat simply goes to the archive.</summary>
    public async Task ArchiveChatAsync(SessionVM session)
    {
        if (session.Running) return;
        if (Host.WorktreeFor(session.Id) is not null && Config.CleanUpWorktreeWhenArchived) await Host.ArchiveWorktreeChatAsync(session);
        else Host.ArchiveSession(session.Id, AgentHost.ArchivedFromSidebar);
    }

    /// <summary>Bring an archived chat back and open it where it lives.</summary>
    public void RestoreArchivedChat(string id)
    {
        if (Host.RestoreArchived(id) is { } session) Reveal(session.Id);
    }
}
