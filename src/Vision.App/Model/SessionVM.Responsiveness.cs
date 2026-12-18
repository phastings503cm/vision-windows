using CommunityToolkit.Mvvm.ComponentModel;

namespace Vision.App.Model;

// MARK: - A working chat's date moves a few times a minute, and the sidebar keeps a steady order
//
// Streamed text, tool calls starting and finishing, pictures a tool captured and the plan's steps touch the chat's date at most
// every StreamingTouchInterval, not on each one; new messages, steering and turn ends still stamp it at once. The sidebar no
// longer sorts by the date: working chats first (a stable partition), then the host's own newest-first order (ListOrder),
// which changes when a turn finishes. Background chats no longer re-sort the whole list on every token, and running rows stop
// trading places under the pointer. (Vision for macOS 0.22: touchWhileStreaming, 1320234.)

public sealed partial class SessionVM
{
    /// <summary>How old the chat's date must be before streaming work moves it again.</summary>
    public static readonly TimeSpan StreamingTouchInterval = TimeSpan.FromSeconds(5);

    /// <summary>The chat's place in the host's newest-first order (0 = first), kept by the host; the sidebar sorts by it under
    /// the working chats. Not stored.</summary>
    [ObservableProperty] private int _listOrder;

    /// <summary>Move the chat's date to now — only when it is at least <see cref="StreamingTouchInterval"/> old.</summary>
    internal void TouchWhileStreaming(DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.Now;
        if (at - UpdatedAt >= StreamingTouchInterval) UpdatedAt = at;
    }
}
