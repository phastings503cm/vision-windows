namespace Vision.Core;

// MARK: - Where a chat's title came from, kept with the chat (see ChatNaming)

public sealed partial class ConversationLog
{
    /// <summary>Rename a chat, noting where the title came from (<see cref="TitleSources.Raw"/>): title, source and the time
    /// change together, in one write.</summary>
    public void SetTitle(string id, string title, string source)
    {
        lock (_state)
        {
            if (!_rows.TryGetValue(id, out var row)) return;
            row.Title = title;
            row.TitleSource = source;
            row.UpdatedAt = DateTimeOffset.Now;
            Persist(id);
        }
    }

    /// <summary>Store where the chat's title came from (an older chat's, once it has been worked out).</summary>
    public void SetTitleSource(string id, string? source)
    {
        lock (_state)
        {
            if (!_rows.TryGetValue(id, out var row) || row.TitleSource == source) return;
            row.TitleSource = source;
            Persist(id);
        }
    }

    /// <summary>Store when the model last named the chat or looked at its name (null: never).</summary>
    public void SetTitleCheckedAt(string id, DateTimeOffset? at)
    {
        lock (_state)
        {
            if (!_rows.TryGetValue(id, out var row) || row.TitleCheckedAt == at) return;
            row.TitleCheckedAt = at;
            Persist(id);
        }
    }
}
