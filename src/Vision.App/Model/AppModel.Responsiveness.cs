using System.IO;

namespace Vision.App.Model;

// MARK: - Code mode follows the project only while it is showing; a deleted chat's place goes to the next one
//
// Selecting a chat from another project used to re-root code mode whatever was on screen: every editor closed (unsaved edits
// silently dropped) and every terminal ended, dev servers included, from a click in the sidebar. Now the project follows the
// chat, and code mode moves to it only when it is on screen — or when it comes on screen (Ctrl+2) at a project other than the
// one it shows, asking first about unsaved edits. As in Vision for macOS (AppModel.openProject, modeChanged).

public sealed partial class AppModel
{
    private void InitResponsiveness()
    {
        Host.ChatDeleted += (_, next) =>
        {
            if (next is not null) Select(next);
        };
    }

    /// <summary>Code mode came on screen: at the open project, unless it shows it already (or the user kept unsaved edits).</summary>
    private void FollowProjectIntoCodeMode(WorkspaceMode mode)
    {
        // On the way to a chat (AppModel.OpenAcrossModes.cs): Code mode shows that chat's project once it is open, not the one
        // before it first.
        if (_openingChosenChat) return;
        if (mode != WorkspaceMode.Code || Project is not { } project || SamePath(Code.Root, project)) return;
        if (!Directory.Exists(project)) return;
        Code.Open(project);
    }
}
