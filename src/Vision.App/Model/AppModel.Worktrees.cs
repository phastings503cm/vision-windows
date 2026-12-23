using System.IO;
using Vision.App.Views.Dialogs;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - Worktree chats and the chat archive at the app's level
//
// The open project follows a chat into the worktree made for its first message (the file tree, editor and terminal go with it), a
// new code chat started while another chat's worktree is open starts in the repository itself (and gets a worktree of its own),
// with the open project following it there, and the archive's chat opened in place of an archived one opens the way a click does.
// As in Vision for macOS (AppModel followIntoWorktree, newCodeChatFolder, archiveWorktreeChat).
//
// Nobody asked for the panes to move in the first two, so they never end a terminal (a dev server, say) or close an editor with
// unsaved changes: the panes stay then, and the bar above the box moves them when the user says so (ShowChatFiles). Choosing the
// chat again while it is on screen (one of its prompts, its row in Active Agents, a search hit) doesn't move them either.

public sealed partial class AppModel
{
    /// <summary>The worktree bar's Merge Back… / Finish…, and the sidebar's Merge or Discard Worktree…: the window says what the
    /// worktree holds and merges it back, or discards it, as the user chooses.</summary>
    public event Action<SessionVM>? FinishWorktreeRequested;

    /// <summary>Session › Chat Archive…, and the sidebar's archive button.</summary>
    public event Action? ChatArchiveRequested;

    /// <summary>The chat on screen the panes didn't follow, so as not to end a terminal or drop unsaved changes (null once another
    /// chat is on screen).</summary>
    private string? _filesStayedFor;

    /// <summary>The last chat folder <see cref="FilesShownElsewhere"/> looked for on the disk, and whether it was there: looked for
    /// when a chat comes on screen or a worktree changes, not each time the bar is updated.</summary>
    private (string Path, bool Exists)? _chatFolder;

    private void InitWorktrees()
    {
        Host.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(AgentHost.SelectedId)) return;
            _filesStayedFor = null;
            _chatFolder = null;
        };
        Host.WorktreesChanged += () => _chatFolder = null;
        Host.WorktreeAttached += FollowIntoWorktree;
        Host.ChatArchived += (_, next) =>
        {
            if (next is not null) Select(next);
        };
    }

    /// <summary>The chat moved into the worktree made for its first message: when it is the one on screen, the file tree, editor
    /// and terminal follow it there, as they do when a worktree chat is selected (without adding the worktree to Open Recent). With a
    /// terminal open or unsaved changes they stay where they are, and the chat says so.</summary>
    private void FollowIntoWorktree(SessionVM session)
    {
        if (Host.SelectedId != session.Id || Host.WorktreeFor(session.Id) is not { } reference) return;
        if (SamePath(Project, reference.WorktreePath) || !Directory.Exists(reference.WorktreePath)) return;
        if (LeavingFilesLosesWork(reference.WorktreePath))
        {
            _filesStayedFor = session.Id;
            Host.RecordWorktreeNote(session, AutoWorktree.FilesStayedNotice(Code.RootName ?? "", Code.HasTerminals, Code.HasUnsavedChanges));
            return;
        }
        OpenProject(reference.WorktreePath, activateSession: false, remember: false);
    }

    /// <summary>A new code chat started while another chat's worktree is open starts in the repository (<see cref="NewCodeChatFolder"/>):
    /// the file tree, editor and terminal go there too, rather than show the other chat's worktree. With a terminal open or unsaved
    /// changes they stay (the bar above the box says so; nothing is written in the chat, which nobody has used yet).</summary>
    private void FollowNewCodeChat(SessionVM session)
    {
        if (Mode != WorkspaceMode.Code || session.WorkspacePath is not { } folder || SamePath(Project, folder)) return;
        if (!Directory.Exists(folder)) return;
        if (LeavingFilesLosesWork(folder))
        {
            _filesStayedFor = session.Id;
            return;
        }
        OpenProject(folder, activateSession: false);
    }

    /// <summary>Taking the file tree, editor and terminal to <paramref name="folder"/> would end a terminal or close an editor with
    /// unsaved changes.</summary>
    private bool LeavingFilesLosesWork(string folder) => !SamePath(Code.Root, folder) && (Code.HasTerminals || Code.HasUnsavedChanges);

    /// <summary>The panes stayed behind when <paramref name="session"/> moved to <paramref name="folder"/>, it has been on screen since,
    /// and what they stayed for is still open: only <see cref="ShowChatFiles"/>, which asks, moves them.</summary>
    private bool FilesStayFor(SessionVM session, string folder) => _filesStayedFor == session.Id && LeavingFilesLosesWork(folder);

    /// <summary>Code mode shows another folder than the one <paramref name="session"/> works in (null when it doesn't): the panes
    /// stayed behind when the chat moved, or the user kept unsaved changes there. For the bar above the box. (Null too when the chat's
    /// folder is gone, as after a merge or a discard: there is nothing to show of it.)</summary>
    public string? FilesShownElsewhere(SessionVM session) =>
        Mode == WorkspaceMode.Code && Code.Root is { } root && session.WorkspacePath is { } folder && !SamePath(root, folder)
        && session.WorktreeStatus is not { Exists: false } && ChatFolderExists(folder)
            ? Code.RootName
            : null;

    private bool ChatFolderExists(string folder)
    {
        if (_chatFolder is not { } known || !SamePath(known.Path, folder)) _chatFolder = known = (folder, Directory.Exists(folder));
        return known.Exists;
    }

    /// <summary>The bar's <see cref="AutoWorktree.ShowFilesButton"/>: the file tree, editor and terminal move to the folder the chat
    /// works in, asking first about the terminals that ends and about unsaved changes. Cancel leaves everything as it is.</summary>
    public void ShowChatFiles(SessionVM session)
    {
        if (session.WorkspacePath is not { } cwd) return;
        var folder = Path.GetFullPath(cwd);
        if (Directory.Exists(folder) && !SamePath(Code.Root, folder))
        {
            if (Code.HasTerminals && !Dialog.Confirm(Code.Terminals.Count == 1 ? "End the open terminal?" : $"End the {Code.Terminals.Count} open terminals?",
                    $"Showing this chat's files closes what is open in “{Code.RootName}”. Anything still running in a terminal there stops.",
                    "Show Files", destructive: true)) return;
            // (It asks about unsaved changes itself.)
            if (Directory.Exists(folder) && !Code.Open(folder)) return;
        }
        OpenProject(folder, activateSession: false, remember: Host.WorktreeFor(session.Id) is null);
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
