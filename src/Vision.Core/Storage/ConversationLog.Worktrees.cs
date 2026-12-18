using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vision.Core;

// MARK: - Worktree chats, code or chat, and the archive, in a chat's stored metadata
//
// The same fields, with the same names, as Vision for macOS keeps in a chat's log: `worktree` (where a worktree chat works,
// and its Auto-merge switch), `bucket` ("code" or "chat"), and `archivedAt` / `archiveReason` on a chat in the archive.

public sealed partial record LogSession
{
    /// <summary>The worktree this chat works in (null for an ordinary chat), so it reopens as a worktree chat. Read leniently:
    /// a record this build can't read loses the worktree, never the whole chat.</summary>
    [JsonConverter(typeof(ConversationLog.LenientWorktreeConverter))]
    public WorktreeRef? Worktree { get; set; }

    /// <summary>"code" for a chat started in Code mode, "chat" for a conversation in Chat mode. Null in older files: then a chat
    /// with a project folder counts as a code chat.</summary>
    public string? Bucket { get; set; }

    /// <summary>When the chat went to the archive (only set on a file in the archive).</summary>
    public DateTimeOffset? ArchivedAt { get; set; }

    /// <summary>Why it went ("Archived from the sidebar", …), shown in the archive's list.</summary>
    public string? ArchiveReason { get; set; }
}

public sealed partial class ConversationLog
{
    /// <summary>The bucket values (the Mac's).</summary>
    public const string CodeBucket = "code";
    public const string ChatBucket = "chat";

    /// <summary>Store the worktree a chat works in (null: none). Written only when it changes.</summary>
    public void SetWorktree(string id, WorktreeRef? worktree)
    {
        lock (_state)
        {
            if (!_rows.TryGetValue(id, out var row) || row.Worktree == worktree) return;
            row.Worktree = worktree;
            Persist(id);
        }
    }

    /// <summary>Store whether the chat is a code chat or a conversation (<see cref="CodeBucket"/>, <see cref="ChatBucket"/>).</summary>
    public void SetBucket(string id, string? bucket)
    {
        lock (_state)
        {
            if (!_rows.TryGetValue(id, out var row) || row.Bucket == bucket) return;
            row.Bucket = bucket;
            Persist(id);
        }
    }

    /// <summary>Move the chat to another folder (a first message's worktree), without counting it as activity.</summary>
    public void SetCwd(string id, string? cwd)
    {
        lock (_state)
        {
            if (!_rows.TryGetValue(id, out var row) || row.Cwd == cwd) return;
            row.Cwd = cwd;
            Persist(id);
        }
    }

    /// <summary>A stored worktree, read leniently: the Mac's keys (repoPath, worktreePath, branch, baseBranch, createdAt as an ISO
    /// date or as the Mac's seconds since 2001, autoMerge). A record missing a path or branch reads as none.</summary>
    internal sealed class LenientWorktreeConverter : JsonConverter<WorktreeRef?>
    {
        private static readonly DateTimeOffset AppleEpoch = new(2001, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override bool HandleNull => true;

        public override WorktreeRef? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip();
                return null;
            }
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            string? Text(string name) =>
                Find(root, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
            if (Text("repoPath") is not { Length: > 0 } repo || Text("worktreePath") is not { Length: > 0 } path
                || Text("branch") is not { Length: > 0 } branch || Text("baseBranch") is not { Length: > 0 } baseBranch)
                return null;
            DateTimeOffset? created = Find(root, "createdAt") switch
            {
                { ValueKind: JsonValueKind.String } value when value.TryGetDateTimeOffset(out var date) => date,
                { ValueKind: JsonValueKind.Number } value when value.TryGetDouble(out var seconds) && double.IsFinite(seconds)
                                                             && Math.Abs(seconds) < 1e10 => AppleEpoch.AddSeconds(seconds),
                _ => null,
            };
            bool? autoMerge = Find(root, "autoMerge") is { ValueKind: JsonValueKind.True } ? true : null;
            var reference = new WorktreeRef(repo, path, branch, baseBranch) { AutoMerge = autoMerge };
            return created is { } at ? reference with { CreatedAt = at } : reference;
        }

        private static JsonElement? Find(JsonElement root, string name)
        {
            foreach (var property in root.EnumerateObject())
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) return property.Value;
            return null;
        }

        public override void Write(Utf8JsonWriter writer, WorktreeRef? value, JsonSerializerOptions options)
        {
            if (value is null)
            {
                writer.WriteNullValue();
                return;
            }
            writer.WriteStartObject();
            writer.WriteString("repoPath", value.RepoPath);
            writer.WriteString("worktreePath", value.WorktreePath);
            writer.WriteString("branch", value.Branch);
            writer.WriteString("baseBranch", value.BaseBranch);
            writer.WriteString("createdAt", value.CreatedAt.ToString("O", CultureInfo.InvariantCulture));
            if (value.AutoMerge == true) writer.WriteBoolean("autoMerge", true);
            writer.WriteEndObject();
        }
    }
}
