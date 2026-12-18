namespace Vision.App.Model;

/// <summary>Asking before a quit would cut off agents that are working (Vision for macOS's QuitGuard). Logging off, restarting
/// and shutting Windows down never ask: WPF doesn't raise the window's Closing then.</summary>
public static class QuitGuard
{
    /// <summary>What the question says, for <paramref name="chats"/> working and <paramref name="backgroundAgents"/> working in
    /// other chats; null when nothing is working and the app just quits.</summary>
    public static (string Title, string Detail)? Message(int chats, int backgroundAgents)
    {
        var total = chats + backgroundAgents;
        if (total <= 0) return null;
        var parts = new List<string>();
        if (chats > 0) parts.Add(chats == 1 ? "1 chat is working" : $"{chats} chats are working");
        if (backgroundAgents > 0)
            parts.Add(backgroundAgents == 1 ? "1 background agent is working" : $"{backgroundAgents} background agents are working");
        var them = total == 1 ? "it" : "them";
        var detail = $"Quitting stops {them} in the middle; each chat says where it was cut off when Vision opens again. " +
                     $"Keep Working minimizes the window and lets {them} finish.";
        return (string.Join(" and ", parts), detail);
    }

    /// <summary>The buttons, in the order the question shows them.</summary>
    public enum Choice { KeepWorking, Quit, Cancel }
}
