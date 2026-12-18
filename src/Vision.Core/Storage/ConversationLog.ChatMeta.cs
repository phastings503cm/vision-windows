using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vision.Core;

// MARK: - Chat metadata in the log: reply footers, the turn they belong to, and when a chat started

public sealed partial class ConversationLog
{
    /// <summary>Change the newest stored row of <paramref name="kind"/> in the current turn (the turn's last answer getting its
    /// footer). A prompt after the newest such row means the turn has none, and nothing changes — an earlier turn's row is
    /// never touched. (A message sent into a running turn is part of that turn, not a prompt.)</summary>
    public void UpdateLast(string id, string kind, Func<LogItemRow, LogItemRow> change)
    {
        lock (_state)
        {
            // A chat that's gone keeps nothing; one whose timeline isn't in memory has it read first.
            if (!_rows.ContainsKey(id)) return;
            if (!_items.TryGetValue(id, out var list)) _items[id] = list = ReadItems(id) ?? [];
            var index = list.FindLastIndex(r => r.Kind == kind || (r.Kind == "user" && !r.Steered));
            if (index < 0 || list[index].Kind != kind) return;
            list[index] = change(list[index]);
            Persist(id);
        }
    }

    /// <summary>Store when the chat began (an imported or restored chat: its first row's time, when that has one).</summary>
    public void SetStartedAt(string id, DateTimeOffset? startedAt)
    {
        lock (_state)
        {
            if (!_rows.TryGetValue(id, out var row) || row.StartedAt == startedAt) return;
            row.StartedAt = startedAt;
            Persist(id);
        }
    }

    /// <summary>A row's time, read leniently: anything that isn't a date reads as none.</summary>
    private sealed class LenientDateConverter : JsonConverter<DateTimeOffset?>
    {
        public override bool HandleNull => true;

        public override DateTimeOffset? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String && reader.TryGetDateTimeOffset(out var date)) return date;
            reader.Skip();
            return null;
        }

        public override void Write(Utf8JsonWriter writer, DateTimeOffset? value, JsonSerializerOptions options)
        {
            if (value is { } date) writer.WriteStringValue(date);
            else writer.WriteNullValue();
        }
    }

    /// <summary>A flag read leniently: anything but true or false reads as absent.</summary>
    private sealed class LenientFlagConverter : JsonConverter<bool?>
    {
        public override bool HandleNull => true;

        public override bool? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType is JsonTokenType.True or JsonTokenType.False) return reader.GetBoolean();
            reader.Skip();
            return null;
        }

        public override void Write(Utf8JsonWriter writer, bool? value, JsonSerializerOptions options)
        {
            if (value is { } flag) writer.WriteBooleanValue(flag);
            else writer.WriteNullValue();
        }
    }
}
