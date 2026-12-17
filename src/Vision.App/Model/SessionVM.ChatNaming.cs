using Vision.Core;

namespace Vision.App.Model;

// MARK: - Where the chat's title came from (see AgentHost.ChatNaming.cs)

public sealed partial class SessionVM
{
    /// <summary>Where the title came from; null for a chat stored before that was kept, worked out when it first matters
    /// (<see cref="AgentHost.TitleSourceOf"/>).</summary>
    public Vision.Core.TitleSource? TitleSource { get; set; }

    /// <summary>When the model last named the chat, or looked at its name and kept it. Null: never.</summary>
    public DateTimeOffset? TitleCheckedAt { get; set; }

    /// <summary>What the chat has done since then, for deciding when to look at its name again. Not kept across launches.</summary>
    public ChatNamingActivity NamingActivity { get; set; } = new();
}
