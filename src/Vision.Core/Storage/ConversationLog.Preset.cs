namespace Vision.Core;

// MARK: - A chat's permission preset, changed in place (Full access for every chat at once)

public sealed partial class ConversationLog
{
    /// <summary>Store a chat's permission preset (a <see cref="PermissionPresets.RawValue"/>). Unlike <see cref="Upsert"/> it
    /// leaves the chat's time alone: moving every chat to another preset at once must not reorder the sidebar.</summary>
    public void SetPreset(string id, string preset)
    {
        lock (_state)
        {
            if (!_rows.TryGetValue(id, out var row) || row.Preset == preset) return;
            row.Preset = preset;
            Persist(id);
        }
    }
}
