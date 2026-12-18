using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Vision.App.Model;

// MARK: - A chat that needs you, in the sidebar
//
// A chat waiting for your answer to a permission question, or one whose turn ended in an error you haven't seen, counts on
// Vision's taskbar button (AgentHost.AttentionCount). Its row in the sidebar says so too: a small caution dot on its icon, with
// what it is waiting for in the dot's tooltip — so you can tell which chat it is without opening each one.

public static class ChatAttention
{
    /// <summary>What a chat that needs the user is waiting for; null when it needs nothing.</summary>
    public static string? Note(bool waitingForPermission, bool unseenError) =>
        !AgentHost.NeedsAttention(waitingForPermission, unseenError) ? null
        : waitingForPermission ? "Waiting for your permission"
        : "A turn here ended in an error you haven't seen";
}

/// <summary>The sidebar row's caution dot from [PendingGates.Count, UnseenError]: its visibility, or (any other target) its
/// tooltip.</summary>
public sealed class ChatAttentionConverter : IMultiValueConverter
{
    public static ChatAttentionConverter Instance { get; } = new();

    public object? Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        var note = ChatAttention.Note(values.ElementAtOrDefault(0) is int waiting && waiting > 0, values.ElementAtOrDefault(1) is true);
        if (targetType == typeof(Visibility)) return note is null ? Visibility.Collapsed : Visibility.Visible;
        return note;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
