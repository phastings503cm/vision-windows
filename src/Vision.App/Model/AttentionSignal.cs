namespace Vision.App.Model;

/// <summary>What Vision shows outside its window when chats need the user (a permission question, an error nobody has seen): a
/// count on its taskbar button, and one flash of the button when the first one comes up while Vision is in the background
/// (Vision for macOS's Dock badge and bounce).</summary>
public static class AttentionSignal
{
    /// <summary>The badge for <paramref name="count"/> chats; null clears it. A badge this small holds one digit.</summary>
    public static string? Badge(int count) => count <= 0 ? null : count > 9 ? "9+" : count.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Flash the taskbar button only when the first chat starts needing the user and Vision isn't in front: a second one
    /// adds to the badge without asking again.</summary>
    public static bool ShouldFlash(int old, int @new, bool active) => old == 0 && @new > 0 && !active;

    /// <summary>The taskbar button's tooltip line; empty when no chat needs the user, so the tooltip is the window's own title.</summary>
    public static string Description(int count) =>
        count <= 0 ? "" : count == 1 ? "Vision — 1 chat needs you" : $"Vision — {count} chats need you";
}
