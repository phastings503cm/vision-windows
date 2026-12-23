namespace Vision.App.Model;

// MARK: - Which mode shows a chat (Vision for macOS 0.23.2, WorkspaceMode.modeShowing / cannotShow)
//
// A chat opened from a mode that doesn't list it (an Agent thread from Chat mode, a chat from Agent mode or Automations) opens in
// the mode that does, in one step (AppModel.OpenAcrossModes.cs).

public static class WorkspaceModes
{
    /// <summary>The mode to move to so a chat shows, or null when <paramref name="mode"/> shows it already. Agent threads live in
    /// Agent mode. Every other chat shows in Chat or Code mode (either one lists and draws it), and from Agent mode or Automations
    /// it opens in its own: Code mode for a chat kept with the code chats (<paramref name="inCode"/>: one started in Code mode),
    /// Chat mode otherwise.</summary>
    public static WorkspaceMode? ModeShowing(this WorkspaceMode mode, bool isAgent, bool inCode) => mode switch
    {
        WorkspaceMode.Agent => isAgent ? null : inCode ? WorkspaceMode.Code : WorkspaceMode.Chat,
        WorkspaceMode.Chat or WorkspaceMode.Code => isAgent ? WorkspaceMode.Agent : null,
        _ => isAgent ? WorkspaceMode.Agent : inCode ? WorkspaceMode.Code : WorkspaceMode.Chat,
    };

    /// <summary>Whether <paramref name="mode"/>'s screen doesn't show this kind of chat at all: Agent mode shows only its threads,
    /// Chat mode none of them. (Code mode's chat panel shows any chat; Automations shows its own screen whatever is selected, and a
    /// chat selected meanwhile doesn't pull the user out of it.)</summary>
    public static bool CannotShow(this WorkspaceMode mode, bool isAgent) => mode switch
    {
        WorkspaceMode.Agent => !isAgent,
        WorkspaceMode.Chat => isAgent,
        _ => false,
    };
}
