using CommunityToolkit.Mvvm.ComponentModel;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - Settings › General › Chats › Name chats

public sealed partial class AppConfig
{
    /// <summary>Settings › General › Chats › Name chats: how the model names chats — not at all ("off"), once from the first
    /// reply ("firstReply"), or keeping up as the work moves on ("keepUp", the default). A <see cref="ChatNamingMode"/> raw value
    /// (the Mac's values); stored as "chatNaming" only when it isn't the default.</summary>
    [ObservableProperty] private string _chatNaming = ChatNamingModes.Default.Raw();

    /// <summary>The Name chats setting as a mode (an unknown stored value means the default).</summary>
    public ChatNamingMode ChatNamingMode
    {
        get => ChatNamingModes.FromRaw(ChatNaming) ?? ChatNamingModes.Default;
        set => ChatNaming = value.Raw();
    }

    partial void OnChatNamingChanged(string value) => OnPropertyChanged(nameof(ChatNamingMode));

    /// <summary>A stored Name chats value as this build reads it: one it knows, else the default.</summary>
    private static string StoredChatNaming(string? raw) => (ChatNamingModes.FromRaw(raw) ?? ChatNamingModes.Default).Raw();

    /// <summary>What Name chats writes: nothing for the default, so a settings file only says it when it was changed.</summary>
    private string? ChatNamingToStore => ChatNamingMode == ChatNamingModes.Default ? null : ChatNamingMode.Raw();
}
