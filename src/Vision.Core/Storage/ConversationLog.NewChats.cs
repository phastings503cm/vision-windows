using System.Text.Json;

namespace Vision.Core;

// MARK: - Whether a chat has anything stored (Vision for macOS 0.26: ConversationLog.storedRows)
//
// A new chat nobody used goes when it is left, and at the next launch (the app's AgentHost.NewChats.cs). A chat from an earlier
// launch shows no timeline until it has been read, so the stored one is asked as well — without loading it: from memory when it
// is there, else from a look at the file. A chat nobody used has at most a small file with its details and no rows, so a bigger
// one is taken to have some without reading it. A file that can't be read counts as holding something: nobody can tell.

/// <summary>Whether a chat has anything in its stored timeline (<see cref="ConversationLog.StoredRows(string, Func{string, string?, bool}?)"/>).</summary>
public enum StoredRows
{
    Empty,
    Present,
    /// <summary>Its file can't be read (or the chat isn't here), so nobody can tell.</summary>
    Unknown,
}

public sealed partial class ConversationLog
{
    /// <summary>More than a chat's details and a line or two ever take.</summary>
    private const int EmptyFileLimit = 64 * 1024;

    /// <summary>Chats whose file couldn't be read when it was asked for (with <see cref="_state"/> held): what they hold isn't known,
    /// also after the file has been set aside and an empty one written in its place.</summary>
    private readonly HashSet<string> _unread = new(StringComparer.Ordinal);

    /// <summary>Whether the chat has a stored timeline, without loading one: from memory when it is there (loaded, or on its way
    /// to the disk), else from a look at its file. A chat that isn't here, or whose file couldn't be read, is
    /// <see cref="StoredRows.Unknown"/>, never <see cref="StoredRows.Empty"/>. Rows <paramref name="ignored"/> says are the
    /// harness's own (kind, text) don't count.</summary>
    public StoredRows StoredRows(string id, Func<string, string?, bool>? ignored = null)
    {
        string path;
        lock (_state)
        {
            if (!_rows.ContainsKey(id) || _setAsideNext.Contains(id) || _unread.Contains(id)) return Core.StoredRows.Unknown;
            if (_items.TryGetValue(id, out var loaded)) return Of(loaded, ignored);
            if (_unwritten.TryGetValue(id, out var pending)) return Of(pending.Items, ignored);
            path = FilePath(id);
        }
        return StoredRowsAt(path, ignored);
    }

    /// <summary>The same from the file alone (any thread).</summary>
    public static StoredRows StoredRowsAt(string path, Func<string, string?, bool>? ignored = null)
    {
        try
        {
            if (Directory.Exists(ChatBlobs.Directory(path))) return Core.StoredRows.Present;
            var file = new FileInfo(path);
            if (!file.Exists) return Core.StoredRows.Empty;
            if (file.Length >= EmptyFileLimit) return Core.StoredRows.Present;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Core.StoredRows.Unknown;
        }
        if (ReadChatFile(path) is not { } bytes) return Core.StoredRows.Unknown;
        try
        {
            if (JsonSerializer.Deserialize<SessionFile>(bytes, Json) is not { } file) return Core.StoredRows.Unknown;
            if (file.Sealed is { Count: > 0 }) return Core.StoredRows.Present;
            var items = file.Items ?? [];
            return items.All(i => ignored?.Invoke(i.Kind, i.Text) == true) ? Core.StoredRows.Empty : Core.StoredRows.Present;
        }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
            return Core.StoredRows.Unknown;
        }
    }

    private static StoredRows Of(IReadOnlyList<LogItemRow> rows, Func<string, string?, bool>? ignored) =>
        rows.All(r => ignored?.Invoke(r.Kind, r.Text) == true) ? Core.StoredRows.Empty : Core.StoredRows.Present;
}
