namespace Vision.App.Model;

// MARK: - Where the chats were left when Agent mode came up on the way to a thread (Vision for macOS 0.23.2)

public sealed partial class AgentHost
{
    /// <summary>Agent mode came up some other way than its own button (a thread opened from Active Agents, the archive or a
    /// search): the chat that was showing is the one leaving Agent mode comes back to, as when the button is used.</summary>
    public void NoteChatBeforeAgent(SessionVM vm)
    {
        if (!vm.IsAgent) _lastChatBeforeAgent = vm.Id;
    }
}
