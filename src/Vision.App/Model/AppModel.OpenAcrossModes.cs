using System.Windows.Threading;

namespace Vision.App.Model;

// MARK: - A chat opened from another mode opens there in one step (Vision for macOS 0.23.2)
//
// Opening a chat from outside the mode that lists it (Active Agents, the queue's "Open chat", the archive, search, a click in the
// sidebar while Agent mode or Automations is showing) moves to that mode first — without the mode doing anything of its own on
// the way, such as Code mode re-rooting at the project that was open before the chat's — and then opens the chat. A chat selected
// any other way that the mode's screen doesn't show (an Agent thread in Chat mode, a chat in Agent mode) moves the mode too, once
// the selection is complete; never out of Automations, whose own screen stays up. The rule is WorkspaceModes.ModeShowing /
// CannotShow.

public sealed partial class AppModel
{
    private bool _openingChosenChat;

    /// <summary>The mode is changing on the way to a particular chat, selected right after: whatever a mode change picks or opens
    /// of its own (the last chat of that side, a new Agent thread, the open project's files) is left out, so nothing but the chat
    /// asked for is opened.</summary>
    public bool OpeningChosenChat => _openingChosenChat;

    /// <summary>Opens <paramref name="id"/> in <paramref name="target"/> mode: one step, so nothing else is opened on the way.</summary>
    public void Open(string id, WorkspaceMode target)
    {
        if (Host.Session(id) is not { } session) return;
        // The thread is the one Agent mode comes back to.
        if (session.IsAgent) Host.NoteAgentThread(session);
        var projectBefore = Project;
        var moved = MoveMode(target);
        // Code mode with its chat panel hidden: the chat it opens shows.
        if (Mode == WorkspaceMode.Code && !Code.ShowChat) Code.ShowChat = true;
        Select(id);
        // Code mode reached on the way here shows the project's files (its own catch-up was skipped). When the chat took the
        // project elsewhere, Code mode already followed it there.
        if (moved && SamePath(Project, projectBefore)) FollowProjectIntoCodeMode(Mode);
    }

    /// <summary>Changes the mode on the way to a chat that is selected right after, without the mode picking or opening anything of
    /// its own. False when it was that mode already.</summary>
    private bool MoveMode(WorkspaceMode target)
    {
        if (Mode == target) return false;
        // Where each side was left, as the mode buttons note it: leaving Agent mode comes back to this chat, and Agent mode to
        // this thread.
        if (Host.Selected is { } open)
        {
            if (target == WorkspaceMode.Agent && !open.IsAgent) Host.NoteChatBeforeAgent(open);
            else if (Mode == WorkspaceMode.Agent && open.IsAgent) Host.NoteAgentThread(open);
        }
        // (Whatever the mode change would pick or open of its own, such as the chats' side as they were left, is skipped:
        // AppModel.NewChats.cs.)
        SwitchModeForChosenChat(target);
        return true;
    }

    /// <summary>Select's first step: a chat this mode doesn't list (an Agent thread from Chat or Code mode, a chat from Agent mode
    /// or Automations) is opened in the mode that does instead. True when it was. The chat already selected is left where it is
    /// (the host opening the next chat after one was deleted or archived behind the Automations screen).</summary>
    private bool OpensElsewhere(string? id)
    {
        if (_openingChosenChat || id is null || id == Host.SelectedId || Host.Session(id) is not { } session) return false;
        if (Mode.ModeShowing(session.IsAgent, session.IsCodeChat) is not { } target) return false;
        Open(id, target);
        return true;
    }

    private void InitOpenAcrossModes(Dispatcher dispatcher)
    {
        Host.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(AgentHost.SelectedId) || Host.SelectedId is null) return;
            // Once the change is complete (a new Agent thread is selected a moment before it is marked one), and before the
            // window draws the chat in a mode that doesn't show it.
            dispatcher.BeginInvoke(DispatcherPriority.Normal, FollowSelectionIntoItsMode);
        };
    }

    /// <summary>The selected chat isn't one this mode's screen shows (selected some other way: a new chat made in Agent mode, a
    /// thread the host opened): on to the mode that shows it.</summary>
    private void FollowSelectionIntoItsMode()
    {
        if (_openingChosenChat || Host.Selected is not { } session || !Mode.CannotShow(session.IsAgent)
            || Mode.ModeShowing(session.IsAgent, session.IsCodeChat) is not { } target) return;
        if (session.IsAgent) Host.NoteAgentThread(session);
        MoveMode(target);
        if (Mode == WorkspaceMode.Code && !Code.ShowChat) Code.ShowChat = true;
        // The mode's screen may need the project the chat works in (its selection already followed the chat there).
        FollowProjectIntoCodeMode(Mode);
    }
}
