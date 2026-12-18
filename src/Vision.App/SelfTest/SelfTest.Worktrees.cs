using System.IO;
using Vision.App.Model;
using Vision.App.Views;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App;

// MARK: - Worktree chats and the chat archive, as the window shows them

public sealed partial class SelfTest
{
    /// <summary>The bars above a worktree chat's composer — its branch with Auto-merge and Merge Back…, "Creating worktree…" while a
    /// first message waits on git, and why git couldn't with its three buttons — then a chat archived and the Chat Archive window.</summary>
    private async Task CaptureWorktrees(MainWindow window, AppModel model)
    {
        try
        {
            model.Mode = WorkspaceMode.Chat;
            var chat = model.Host.NewSession(Project);
            model.Host.RenameSession(chat.Id, "Fix the login bug");
            chat.Worktree = new WorktreeRef(Project, Path.Combine(Output, "demo-project-worktrees", "fix-login-bug"), "vision/fix-login-bug", "main")
            {
                AutoMerge = true,
            };
            chat.WorktreeStatus = new WorktreeStatus(Ahead: 2, ChangedFiles: [" M src/login.cs"]);
            model.Select(chat.Id);
            await Settle(800);
            Capture(window, "worktree-bar");
            chat.Worktree = null;
            chat.WorktreeStatus = null;

            chat.WorktreeSetup = new WorktreeSetup.Creating();
            await Settle(500);
            Capture(window, "worktree-creating");
            chat.WorktreeSetup = new WorktreeSetup.Failed(
                "The project is on a detached HEAD. Check out a branch first; the worktree needs a branch to merge back into.",
                new PendingWorktreeSend("Fix the login bug", null, [], "Fix the login bug", null));
            await Settle(500);
            Capture(window, "worktree-failed");
            chat.WorktreeSetup = null;

            // Archived from the sidebar, then the archive with it picked.
            chat.AppendMessage(MessageRole.User, "Fix the login bug");
            model.Host.Log.RecordItem(chat.Id, "user", "Fix the login bug");
            if (!model.Host.ArchiveSession(chat.Id, AgentHost.ArchivedFromSidebar)) throw new InvalidOperationException("the chat wasn't archived");
            await model.Host.Archive.PendingWrite;
            await ShowAndCapture(new ChatArchiveWindow(model) { Owner = window }, "chat-archive");
        }
        catch (Exception error)
        {
            Fail("worktrees", error);
        }
    }
}
