using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vision.Core;

// MARK: - memory_save

/// <param name="chatId">The chat this tool saves from, so the note records where it was learned (null = none).</param>
/// <param name="chatTitle">That chat's title at the moment of saving.</param>
public sealed class MemorySaveTool(MemoryStore store, string? chatId = null, Func<string?>? chatTitle = null) : IToolExecutor
{
    public const string ToolName = "memory_save";
    public string Name => ToolName;
    public ToolSpec Spec { get; } = new(ToolName,
        "Save a note to long-term memory so it is remembered in future chats. Use it for durable, non-obvious facts: the user's preferences, a decision and its reason, a project convention, a fix that keeps being needed. Keep it short and specific, one fact per note. Never save secrets — put credentials in the vault and note only where to find them. A note that repeats an existing one updates it. Preferences are remembered everywhere; other kinds belong to the current project unless scope is 'global'.",
        """{"type":"object","properties":{"title":{"type":"string","description":"A short label (a few words)"},"content":{"type":"string","description":"The fact itself, in a sentence or two"},"kind":{"type":"string","enum":["preference","fact","decision","procedure","reference","note"]},"scope":{"type":"string","enum":["project","global"],"description":"project = only in this project folder; global = in every chat"},"tags":{"type":"array","items":{"type":"string"},"description":"A few keywords to find it by"}},"required":["title","content"]}""");

    public Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var args = JsonArgs.Object(arguments);
        var title = (JsonArgs.String(args, "title") ?? "").Trim();
        var content = (JsonArgs.String(args, "content") ?? "").Trim();
        if (content.Length == 0) return Task.FromResult<ToolResult>("Error: content is required.");
        var tags = args["tags"] is JsonArray array
            ? array.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "").Where(s => s.Length > 0).ToList()
            : [];
        if (SecretGuard.LooksLikeSecret(title + ": " + content + " " + string.Join(' ', tags)))
            return Task.FromResult<ToolResult>("Error: that looks like a credential, and memory is stored as plain text. Add it to the Credentials Vault instead (the user does that, Ctrl+Shift+K) and save only a note about what it is for and where it lives.");

        var kind = MemoryKinds.Normalize(JsonArgs.String(args, "kind"));
        var scope = (JsonArgs.String(args, "scope") ?? "").Trim().ToLowerInvariant();
        var global = scope == "global" || (scope != "project" && MemoryKinds.GlobalByDefault(kind)) || IsHome(context.Workspace);
        // Pinning puts a note in every future system prompt: that is the user's call (the notes window), never the agent's.
        var result = store.Save(new MemoryDraft
        {
            Title = title,
            Body = content,
            Tags = tags,
            Kind = kind,
            Project = global ? null : context.Workspace,
            Source = "agent",
            ChatId = chatId,
            ChatTitle = chatId is null ? null : chatTitle?.Invoke(),
        });
        var verb = result.Kind == MemorySaveKind.Created ? "Saved" : "Updated";
        var where = result.Item.Project is null ? "everywhere" : "this project";
        return Task.FromResult<ToolResult>($"{verb} note [{result.Item.Id}] “{result.Item.Title}” ({result.Item.Kind}, {where}).");
    }

    private static bool IsHome(string workspace)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return home.Length > 0 && string.Equals(MemoryStore.NormalizeProject(workspace), MemoryStore.NormalizeProject(home), StringComparison.OrdinalIgnoreCase);
    }
}

// MARK: - memory_search

public sealed class MemorySearchTool(MemoryStore store) : IToolExecutor
{
    public const string ToolName = "memory_search";
    public string Name => ToolName;
    public ToolSpec Spec { get; } = new(ToolName,
        "Search long-term memory for notes about something (a preference, a past decision, how a task was done before). Relevant notes are already attached to each message automatically; use this when you want to look something up on purpose.",
        """{"type":"object","properties":{"query":{"type":"string","description":"What to look for"},"limit":{"type":"integer","description":"How many notes at most (default 5)"}},"required":["query"]}""");

    public Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var args = JsonArgs.Object(arguments);
        var query = (JsonArgs.String(args, "query") ?? "").Trim();
        if (query.Length == 0) return Task.FromResult<ToolResult>("Error: query is required.");
        var limit = Math.Clamp(JsonArgs.Int(args, "limit", 5), 1, 15);
        var hits = store.Search(query, new MemoryQueryOptions { Project = context.Workspace, Limit = limit, IncludePinned = true, MinRelevance = 0.08 });
        if (hits.Count == 0) return Task.FromResult<ToolResult>($"No saved notes match “{query}”.");
        store.NoteUsed(hits.Select(h => h.Item.Id));
        var text = new StringBuilder($"{hits.Count} note{(hits.Count == 1 ? "" : "s")}:\n");
        foreach (var hit in hits)
        {
            var item = hit.Item;
            var scope = item.Project is null ? "global" : "this project";
            text.Append($"- [{item.Id}] ({item.Kind}, {scope}, saved {item.UpdatedAt:yyyy-MM-dd}) {MemoryRecall.Neutralize(item.Title)}\n");
            if (item.Body.Length > 0) text.Append("  ").Append(MemoryRecall.Neutralize(MemoryText.Clip(item.Body, 700))).Append('\n');
        }
        return Task.FromResult<ToolResult>(text.ToString().TrimEnd());
    }
}

// MARK: - memory_forget

public sealed class MemoryForgetTool(MemoryStore store) : IToolExecutor
{
    public const string ToolName = "memory_forget";
    public string Name => ToolName;
    public ToolSpec Spec { get; } = new(ToolName,
        "Delete a note from long-term memory, by the id shown in brackets when it was recalled or searched (e.g. a1b2c3d4). Use it when a note turns out to be wrong or out of date.",
        """{"type":"object","properties":{"id":{"type":"string","description":"The note id, e.g. a1b2c3d4"}},"required":["id"]}""");

    public async Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var id = (JsonArgs.String(arguments, "id") ?? "").Trim();
        if (id.Length == 0) return "Error: id is required.";
        var item = store.Get(id);
        if (item is null) return $"Error: there is no note {id}. memory_search lists ids.";
        // A note the agent wrote it may take back. One the user wrote, pinned, or that came from a file or an import, is theirs to
        // delete — and text the agent read on the web must not be able to talk it into wiping them.
        if ((!MemorySources.ModelWritten(item.Source) || item.Pinned)
            && !await context.RequestPermission($"forget-{item.Id}", ToolName, $"Forget the note “{TextUtil.Prefix(item.Title, 80)}”?").ConfigureAwait(false))
            return $"Not forgotten: [{item.Id}] “{item.Title}” was not written by the agent and the user did not agree.";
        // (An "Allow" that arrives after the call was given up on — the tool timeout — must not delete anything now.)
        cancellationToken.ThrowIfCancellationRequested();
        store.Delete(item.Id);
        return $"Forgot [{item.Id}] “{item.Title}”.";
    }
}

// MARK: - memory_timeline

/// <param name="chatId">The chat the tool runs in, so its own notes can be told apart ("this chat").</param>
public sealed class MemoryTimelineTool(MemoryStore store, string? chatId = null, TimeProvider? clock = null) : IToolExecutor
{
    public const string ToolName = "memory_timeline";
    public const int DefaultLimit = 25;
    public const int MaxLimit = 60;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public string Name => ToolName;
    public ToolSpec Spec { get; } = new(ToolName,
        "List long-term memory in the order it was learned: when each note was saved and when it was last changed, what kind it is, and the chat it came from. Use it for questions about time and history — what was decided last week, what came out of a particular chat, when the notes on a topic were saved or last changed — where memory_search ranks by relevance instead. Earlier versions of a note are not kept: every line shows the note as it reads now. Lists this project's notes and the global ones, oldest first; when there are many, the latest ones.",
        """{"type":"object","properties":{"since":{"type":"string","description":"Where to start: today, yesterday, this week, this month, 7d, 2w, 3mo, 1y, or a date (2026-12-01)"},"until":{"type":"string","description":"Where to stop: a date (up to the end of that day), today or yesterday"},"about":{"type":"string","description":"Only notes about this (matched like memory_search)"},"chat":{"type":"string","enum":["any","this"],"description":"this = only notes learned in the current chat"},"limit":{"type":"integer","description":"How many events at most (default 25, max 60); the latest are kept"}}}""");

    public Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var args = JsonArgs.Object(arguments);
        var now = _clock.GetUtcNow();
        var zone = _clock.LocalTimeZone;
        var sinceText = (JsonArgs.String(args, "since") ?? "").Trim();
        var untilText = (JsonArgs.String(args, "until") ?? "").Trim();
        DateTimeOffset? since = null, until = null;
        if (sinceText.Length > 0)
        {
            if (!MemoryTimeline.TryParseStart(sinceText, now, zone, out var start))
                return Task.FromResult<ToolResult>($"Error: since “{sinceText}” isn't a date. Use today, yesterday, this week, 7d, 2w, 3mo, 1y or 2026-12-01.");
            since = start;
        }
        if (untilText.Length > 0)
        {
            if (!MemoryTimeline.TryParseEnd(untilText, now, zone, out var end))
                return Task.FromResult<ToolResult>($"Error: until “{untilText}” isn't a date. Use today, yesterday or 2026-12-01.");
            until = end;
        }
        var onlyThisChat = string.Equals((JsonArgs.String(args, "chat") ?? "").Trim(), "this", StringComparison.OrdinalIgnoreCase);
        if (onlyThisChat && chatId is null) return Task.FromResult<ToolResult>("No notes: notes aren't linked to this chat.");
        var limit = Math.Clamp(JsonArgs.Int(args, "limit", DefaultLimit), 1, MaxLimit);

        IReadOnlySet<string>? ids = null;
        var about = (JsonArgs.String(args, "about") ?? "").Trim();
        if (about.Length > 0)
        {
            var hits = store.Search(about, new MemoryQueryOptions { Project = context.Workspace, IncludePinned = true, Limit = 200, Browse = true });
            if (hits.Count == 0) return Task.FromResult<ToolResult>($"No saved notes match “{about}”.");
            // Only pieces of MEMORY.md matched: they are a copy of the file, not learned, so a wider range would not find them.
            if (hits.All(h => MemoryTimeline.IsFileCopy(h.Item)))
                return Task.FromResult<ToolResult>($"Only pieces of the project's MEMORY.md match “{about}”, and those aren't on the timeline (they were read from the file, not learned). memory_search finds them.");
            ids = hits.Select(h => h.Item.Id).ToHashSet(StringComparer.Ordinal);
        }
        var all = store.Timeline(new MemoryTimelineOptions
        {
            Project = context.Workspace, Since = since, Until = until, Ids = ids, ChatId = onlyThisChat ? chatId : null,
        });
        if (all.Count == 0)
            return Task.FromResult<ToolResult>("Nothing was remembered " + (since is null && until is null && ids is null && !onlyThisChat ? "yet." : "that matches. Try a wider range."));
        var events = all.Count > limit ? all.Skip(all.Count - limit).ToList() : all;
        return Task.FromResult<ToolResult>(Format(events, all.Count, chatId, zone));
    }

    /// <summary>The timeline as the model reads it: a heading per day, a line per event, and a note's text the first time it appears.</summary>
    internal static string Format(IReadOnlyList<MemoryEvent> events, int total, string? currentChat, TimeZoneInfo zone)
    {
        var text = new StringBuilder();
        text.Append(total > events.Count
            ? $"The latest {events.Count} of {total} memory events, oldest first (narrow with since, until or about for earlier ones):\n"
            : $"{events.Count} memory event{(events.Count == 1 ? "" : "s")}, oldest first:\n");
        var shown = new HashSet<string>(StringComparer.Ordinal);
        foreach (var day in MemoryTimeline.ByDay(events, zone))
        {
            text.Append(day.Day.ToString("ddd yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('\n');
            foreach (var entry in day.Events)
            {
                var item = entry.Item;
                var time = TimeZoneInfo.ConvertTime(entry.At, zone).ToString("HH:mm", CultureInfo.InvariantCulture);
                var verb = entry.Kind == MemoryEventKind.Learned ? "learned" : "updated";
                var scope = item.Project is null ? "global" : "this project";
                var origin = Origin(item, currentChat);
                text.Append($"- {time} {verb} [{item.Id}] {MemoryRecall.Neutralize(item.Title)} ({item.Kind}, {scope}{(origin.Length > 0 ? ", " + origin : "")})\n");
                // The text once, the first time the note comes up (a title that is the text's own start says it already).
                if (shown.Add(item.Id) && item.Body.Length > 0 && !item.Body.StartsWith(item.Title.TrimEnd('…'), StringComparison.OrdinalIgnoreCase))
                    text.Append("  ").Append(MemoryRecall.Neutralize(MemoryText.Clip(item.Body, 240))).Append('\n');
            }
        }
        return text.ToString().TrimEnd();
    }

    /// <summary>Where a note came from, in a few words: "in this chat", "in the chat “Fix the deploy”", "added by the user".</summary>
    internal static string Origin(MemoryItem item, string? currentChat)
    {
        // A compaction's key facts say so: "from a compaction in the chat “Fix the deploy”".
        var compaction = item.Source == MemorySources.Compaction ? "from a compaction" : "";
        var by = compaction.Length > 0 ? compaction + " " : "";
        if (item.ChatId is not null && string.Equals(item.ChatId, currentChat, StringComparison.Ordinal)) return by + "in this chat";
        if (item.ChatId is not null)
            return by + (item.ChatTitle is { Length: > 0 } title ? $"in the chat “{MemoryRecall.Neutralize(title)}”" : "in an earlier chat");
        if (item.Source.StartsWith("import:", StringComparison.Ordinal)) return "imported";
        return item.Source == "user" ? "added by the user" : compaction;
    }
}

/// <summary>The memory tools over one store, for one chat (null = none: a note saved through them records no chat).</summary>
public static class MemoryTools
{
    public static IReadOnlyList<IToolExecutor> All(MemoryStore store, string? chatId = null, Func<string?>? chatTitle = null) =>
        [new MemorySaveTool(store, chatId, chatTitle), new MemorySearchTool(store), new MemoryForgetTool(store), new MemoryTimelineTool(store, chatId)];

    /// <summary>The ones that only look: Plan only mode changes nothing, including what is remembered.</summary>
    public static IReadOnlyList<IToolExecutor> ReadOnly(MemoryStore store, string? chatId = null) =>
        [new MemorySearchTool(store), new MemoryTimelineTool(store, chatId)];
}
