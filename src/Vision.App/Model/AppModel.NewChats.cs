namespace Vision.App.Model;

// MARK: - New chats at the app's level (Vision for macOS 0.26: AppModel newChat, modeChanged, closeProject, the launch)
//
// A new chat nobody used goes when it is left (AgentHost.NewChats.cs), so where one was, there is a new one again on the way back:
//  * New Chat (and New Chat Without a Project, New Agent Thread) on a new chat of the same kind already on screen is that chat —
//    pressing it twice makes one chat; voice input's new chat always takes a fresh one with an empty prompt box
//  * leaving Agent mode (or Automations, with an Agent thread showing) for Chat or Code mode comes back to the chat the chats
//    were left at — or, when that was a new chat nobody used, to a new one, with what was typed there. Chat and Code mode list
//    the same chats here, so moving between them keeps the chat on screen (on the Mac each has its own list)
//  * closing the project with a new chat of it on screen opens a new chat without a project in its place
//  * at launch, a new chat nobody used that is on screen makes way for this mode's new chat in the open project (one without a
//    project stays: what was typed in it would be out of sight), and the leftovers of earlier runs go in the background

public sealed partial class AppModel
{
    /// <summary>Set while the mode changes on the way to a particular chat: the change then opens no chat of its own on the way.</summary>
    private bool _openingChosenChat;

    /// <summary>The app's own host (tests bring theirs, and turn this on themselves): new chats nobody used go from the start — before
    /// the window shows the chat on screen, whose prompt box is then the one new chats of its mode and project share, with what was
    /// typed there before the relaunch. The self-test renders fixed chats, and none of them goes.</summary>
    private void InitNewChats(bool ownHost)
    {
        if (ownHost && Vision.App.SelfTest.Current is null) Host.LetsUnusedChatsGo = true;
    }

    /// <summary>At launch (Start): new chats nobody used go from now on; the one on screen makes way for this mode's new chat when it
    /// belongs elsewhere, and the leftovers of earlier runs go in the background.</summary>
    private void StartNewChats()
    {
        Host.LetsUnusedChatsGo = true;
        // Left on a new chat nobody had used: a new one again, with what was typed there.
        if (Mode is WorkspaceMode.Chat or WorkspaceMode.Code && Host.Selected is { } open && Host.IsUnused(open)
            && !GoesOnWithNewChat(Mode, open.IsAgent, open.IsCodeChat, hasProject: !open.IsPlain))
            NewChat();
        _ = Host.RemoveLeftoverNewChats();
    }

    /// <summary>At launch, whether to go on with the new chat that comes up when nobody used it. One without a project stays, in its
    /// own mode: the latest project is open again by then, and a new chat in that would leave what was typed in this one out of
    /// sight. Any other makes way for this mode's new chat in the project (which may well be the same one).</summary>
    public static bool GoesOnWithNewChat(WorkspaceMode mode, bool isAgent, bool inCode, bool hasProject) =>
        !isAgent && !hasProject && inCode == (mode == WorkspaceMode.Code);

    /// <summary>New Chat on a new chat of the same kind, in the same folder, already on screen: that chat (null otherwise).</summary>
    private SessionVM? ReusableNewChat()
    {
        var code = Mode == WorkspaceMode.Code;
        var cwd = code ? NewCodeChatFolder() : Project;
        return Host.NewChatOnScreen(cwd, code && cwd is not null);
    }

    /// <summary>Move to <paramref name="mode"/> on the way to a chat of the caller's own (opening, revealing or making one): the
    /// move picks no chat of its own first.</summary>
    public void SwitchModeForChosenChat(WorkspaceMode mode)
    {
        _openingChosenChat = true;
        try
        {
            Mode = mode;
        }
        finally
        {
            _openingChosenChat = false;
        }
    }

    /// <summary>Coming to Chat or Code mode from Agent mode or Automations with an Agent thread (or nothing) showing: back to the
    /// chats, as they were left.</summary>
    partial void OnModeChanged(WorkspaceMode oldValue, WorkspaceMode newValue)
    {
        if (_openingChosenChat || oldValue is not (WorkspaceMode.Agent or WorkspaceMode.Automations)) return;
        if (newValue is not (WorkspaceMode.Chat or WorkspaceMode.Code) || Host.Selected is { IsAgent: false }) return;
        BackToTheChats(newValue);
    }

    /// <summary>The chats' side again: the chat they were left at, the newest when that has gone — or a new chat when they were left
    /// on a new one nobody used (one without a project, in Chat mode, when that is what it was). Nothing when there is no chat.</summary>
    private void BackToTheChats(WorkspaceMode mode)
    {
        if (Host.ChatsLeftOnNewChat(out var plain))
        {
            if (plain && mode == WorkspaceMode.Chat && Project is not null) NewPlainChat();
            else NewChat();
            return;
        }
        Host.LeaveAgentMode();
        // No chat to go back to: an Agent thread doesn't stay on screen in the chats' place.
        if (Host.Selected is { IsAgent: true } && Host.LetsUnusedChatsGo) Select(null);
    }

    /// <summary>The chat on screen is a new chat in the open project nobody has used (it belongs to the project, and goes with it).</summary>
    private bool NewChatOfTheProjectOnScreen() =>
        Host.LetsUnusedChatsGo && Host.Selected is { IsAgent: false, WorkspacePath: not null } open && Host.IsUnused(open);

    // MARK: Clear Prompt

    /// <summary>Session › Clear Prompt (Ctrl+Alt+Backspace), as the eraser beside Send: the prompt box on screen empties.</summary>
    public event Action? ClearPromptRequested;

    /// <summary>Empty the prompt box on screen: the text, pictures, files and folders. Nothing in Automations, or with no chat open.</summary>
    public void ClearPrompt()
    {
        if (Mode == WorkspaceMode.Automations || Host.Selected is null) return;
        ClearPromptRequested?.Invoke();
    }
}
