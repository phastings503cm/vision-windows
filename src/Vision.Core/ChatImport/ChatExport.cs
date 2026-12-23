using System.Globalization;
using System.Text.Json.Nodes;

namespace Vision.Core;

/// <summary>A chat written out — in the same shapes as Vision for macOS: Markdown to read or share, or JSON
/// (<c>"format":"vision-chat"</c>, version 1) that either harness imports again.</summary>
public static class ChatExport
{
    /// <summary>The format's name in the JSON (<c>"format"</c>), and its version.</summary>
    public const string Format = "vision-chat";
    public const int FormatVersion = 1;

    /// <summary>The chat as JSON, keys sorted: <c>{cwd, createdAt, exportedAt, format, harness, id, rows:[{argSummary, at, edits,
    /// isError, kind, output, stats, steered, text, toolName}], source, sourceId, title, updatedAt, version}</c> — times as ISO-8601
    /// with milliseconds, absent fields left out (a row stored without a time has no <c>at</c>), <c>source</c>/<c>sourceId</c>
    /// only for an imported chat. <c>stats</c> (an answer's footer), <c>edits</c> (the files a tool call changed) and
    /// <c>steered</c> (a message sent into a running turn) are in the shape Guardian keeps them.</summary>
    public static string Json(LogSession session, IEnumerable<LogItemRow> rows, DateTimeOffset? exportedAt = null)
    {
        var list = rows.Where(r => Kinds.Contains(r.Kind)).ToList();
        var items = new JsonArray();
        foreach (var row in list)
        {
            var item = new JsonObject();
            if (row.ArgSummary is { } args) item["argSummary"] = args;
            if (TranscriptStamp.Known(row.At) is { } at) item["at"] = GuardianClient.Iso(at);
            if (row.Edits is { Count: > 0 } edits) item["edits"] = FileEdit.ListToJson(edits);
            item["isError"] = row.IsError;
            item["kind"] = row.Kind;
            if (row.Output is { } output) item["output"] = output;
            if (row.Stats is { } stats) item["stats"] = stats.ToJson();
            if (row.Steered) item["steered"] = true;
            if (row.Text is { } text) item["text"] = text;
            if (row.ToolName is { } tool) item["toolName"] = tool;
            items.Add(item);
        }
        var chat = new JsonObject();
        if (session.Cwd is { Length: > 0 } cwd) chat["cwd"] = cwd;
        if ((session.StartedAt ?? list.Select(r => TranscriptStamp.Known(r.At)).FirstOrDefault(at => at is not null)) is { } created)
            chat["createdAt"] = GuardianClient.Iso(created);
        chat["exportedAt"] = GuardianClient.Iso(exportedAt ?? DateTimeOffset.Now);
        chat["format"] = Format;
        chat["harness"] = GuardianClient.Source;
        chat["id"] = session.Id;
        chat["rows"] = items;
        if (session.Imported is { Source.Length: > 0, Id.Length: > 0 } origin)
        {
            chat["source"] = origin.Source;
            chat["sourceId"] = origin.Id;
        }
        chat["title"] = session.Title;
        chat["updatedAt"] = GuardianClient.Iso(session.UpdatedAt);
        chat["version"] = FormatVersion;
        return chat.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    /// <summary>The kinds a chat file holds (a plan row carries no text in the log, so it is left out).</summary>
    private static readonly HashSet<string> Kinds = new(StringComparer.Ordinal) { "user", "assistant", "tool", "notice", "error", "compaction" };

    /// <summary>The chat as Markdown: a title; when it was exported, where it came from, its folder and its span; then each row
    /// — "**You** · time", "**Assistant** · time", "**Tool: name** `args` → result", its output folded in a details block,
    /// notices quoted, errors and summaries headed.</summary>
    public static string Markdown(LogSession session, IEnumerable<LogItemRow> rows, DateTimeOffset? exportedAt = null)
    {
        // (The pictures of a finished goal are named in the Markdown; the chat file for another harness leaves them out. So are the steps of
        // a plan ticked off, and the plan as it was left: every change to it is a row of its own, and the last one is how it was left.)
        var list = rows.Where(r => Kinds.Contains(r.Kind) || r.Kind is "shots" or "ticks" or "todos").ToList();
        var plan = list.FindLastIndex(r => r.Kind == "todos");
        var index = -1;
        var lines = new List<string> { "# " + session.Title, "", "- Exported from Vision on " + Stamp(exportedAt ?? DateTimeOffset.Now) };
        if (session.Imported is { Source.Length: > 0 } origin)
            lines.Add($"- Imported from {(ChatSources.FromRaw(origin.Source) ?? ChatSource.Vision).Label()}" + (origin.Id.Length > 0 ? $" ({origin.Id})" : ""));
        if (session.Cwd is { Length: > 0 } cwd) lines.Add("- Folder: " + cwd);
        var messages = list.Count(r => r.Kind is "user" or "assistant");
        var times = list.Select(r => TranscriptStamp.Known(r.At)).OfType<DateTimeOffset>().ToList();
        if (list.Count > 0)
            lines.Add($"- {messages} message{(messages == 1 ? "" : "s")}" + (times.Count > 0 ? $", {Stamp(times[0])} – {Stamp(times[^1])}" : ""));
        lines.AddRange(["", "---", ""]);
        foreach (var row in list)
        {
            index++;
            switch (row.Kind)
            {
                case "user":
                    lines.AddRange([$"**You**{When(row.At)}" + (row.Steered ? " (sent while the agent worked)" : ""), "", row.Text ?? "", ""]);
                    break;
                case "assistant":
                    lines.AddRange([$"**Assistant**{When(row.At)}", "", row.Text ?? "", ""]);
                    if (row.Stats is { } stats) lines.AddRange([$"_{stats.Summary}_", ""]);
                    break;
                case "tool":
                    var args = string.IsNullOrEmpty(row.ArgSummary) ? "" : $" `{row.ArgSummary.Replace('`', '\'')}`";
                    var result = row.Text is null ? "" : $" → {row.Text}";
                    lines.AddRange([$"**Tool: {row.ToolName ?? "tool"}**{args}{result}{(row.IsError ? " (failed)" : "")}", ""]);
                    if (row.Edits is { Count: > 0 } edits)
                    {
                        lines.AddRange(edits.Select(e => $"- {e.Operation.Label()} `{e.Path.Replace('`', '\'')}`"
                            + (e.Added is null && e.Removed is null ? "" : $" (+{e.Added ?? 0} −{e.Removed ?? 0})")));
                        lines.Add("");
                    }
                    if (row.Output is { Length: > 0 } output)
                    {
                        var clipped = ChatRowBuilder.Cap(output, ChatRowBuilder.MaxToolOutput);
                        var fence = Fence(clipped);
                        lines.AddRange(["<details><summary>Output</summary>", "", fence + "text", clipped, fence, "", "</details>", ""]);
                    }
                    break;
                case "notice":
                    lines.AddRange((row.Text ?? "").Split('\n').Select(l => "> " + l));
                    lines.Add("");
                    break;
                case "error":
                    lines.AddRange([$"**Error**{When(row.At)}", "", row.Text ?? "", ""]);
                    break;
                case "compaction":
                    lines.AddRange([$"**Earlier conversation, summarized**{When(row.At)}", "", row.Text ?? "", ""]);
                    break;
                case "shots":
                    // What they are of (Vision for macOS 0.26: "Screenshot of localhost:3000", "Video of demo.mp4").
                    var subject = string.IsNullOrWhiteSpace(row.ArgSummary) ? "the finished work" : row.ArgSummary;
                    foreach (var (picture, clip) in ShotPaths(session.Id, row.Output))
                        lines.AddRange([$"*{(clip ? "Video" : "Screenshot")} of {subject}: {picture}*", ""]);
                    break;
                case "ticks" when row.Text is { Length: > 0 } ticked:
                    // A step of the plan ticked off: "*✓ Step 2 of 5: Add the option*" (Vision for macOS 0.26: ChatArchive.render).
                    lines.AddRange([$"*{ticked}*", ""]);
                    break;
                case "todos" when index == plan && WorkPlan.Read(row.Output) is { Count: > 0 } steps:
                    lines.AddRange(steps.Select(step => $"- [{(step.Status == TodoStatus.Completed ? "x" : " ")}] {step.Content}"));
                    lines.Add("");
                    break;
            }
        }
        return string.Join("\n", lines);
    }

    /// <summary>Where the pictures of a "shots" row are kept on this PC: the JSON array of {name, path} its output holds, each path
    /// relative to the chat's attachments folder, given in full (a picture that would point outside it by its name).</summary>
    private static IEnumerable<(string Path, bool Clip)> ShotPaths(string chatId, string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return [];
        try
        {
            var store = AttachmentStore.ForChat(chatId, AppPaths.Attachments);
            var files = new WorkFiles(AppPaths.Attachments);
            return (System.Text.Json.Nodes.JsonNode.Parse(stored) as System.Text.Json.Nodes.JsonArray ?? [])
                .OfType<System.Text.Json.Nodes.JsonObject>()
                .Select(picture =>
                {
                    // A clip is kept with the chat's cards (WorkFiles), a picture with its images.
                    var clip = JsonArgs.String(picture, "kind") == "clip";
                    var path = JsonArgs.String(picture, "path") is { Length: > 0 } kept
                        ? (clip ? files.ClipPath(chatId, kept) : store.ImagePathUnchecked(kept)) ?? JsonArgs.String(picture, "name") ?? kept
                        : JsonArgs.String(picture, "name");
                    return (Path: path, Clip: clip);
                })
                .Where(p => p.Path is not null)
                .Select(p => (p.Path!, p.Clip)).ToList();
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException or InvalidOperationException)
        {
            return [];
        }
    }

    /// <summary>"2026-10-19 14:02", local time.</summary>
    private static string Stamp(DateTimeOffset at) => at.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>" · 2026-10-19 14:02" after a row's heading; nothing for a row stored without a time.</summary>
    private static string When(DateTimeOffset at) => TranscriptStamp.Known(at) is { } known ? " · " + Stamp(known) : "";

    /// <summary>A code fence no run of backticks in <paramref name="text"/> closes early.</summary>
    internal static string Fence(string text)
    {
        int longest = 0, run = 0;
        foreach (var c in text)
        {
            run = c == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }
        return new string('`', Math.Max(3, longest + 1));
    }

    /// <summary>A file name for the chat: its title without path separators or characters Windows and Finder refuse, at most 80
    /// long ("Chat" when nothing is left).</summary>
    public static string FileName(LogSession session, string extension)
    {
        var banned = "/\\:*?\"<>|\n\r\t";
        var name = new string(session.Title.Select(c => banned.Contains(c) ? ' ' : c).ToArray()).Trim(' ', '.');
        if (name.Length > 80) name = TextUtil.Prefix(name, 80).Trim();
        if (name.Length == 0) name = "Chat";
        return name + extension;
    }
}

/// <summary>One search over every chat on this PC — titles and the text of their messages, tool calls and the start of their
/// output — with a source filter (only Claude Code chats, only Guardian's…). Every word must appear in the chat, case and
/// accents ignored; title matches first, then the most recent.</summary>
public static class ChatSearch
{
    public sealed record Match(int Seq, string Kind, string Snippet, DateTimeOffset At);

    public sealed record Result(LogSession Session, ChatSource Source, bool TitleMatch, IReadOnlyList<Match> Matches, int MatchCount);

    public const int MaxMatchesPerChat = 5;

    public static IReadOnlyList<Result> Run(ConversationLog log, string query, ChatSource? source = null, int maxChats = 200, CancellationToken cancellationToken = default) =>
        Run(Snapshot(log), query, source, maxChats, cancellationToken);

    /// <summary>Every chat, with its rows read when the search reaches it (on the search's own thread) and not kept: searching
    /// every chat doesn't load every timeline into memory, or read hundreds of files on the UI thread.</summary>
    public static IReadOnlyList<(LogSession Session, IReadOnlyList<LogItemRow> Rows)> Snapshot(ConversationLog log) =>
        log.List().Select(s => (s, (IReadOnlyList<LogItemRow>)new RowsOnDemand(log, s.Id))).ToList();

    /// <summary>A chat's rows, read from the log when they are looked at and held only weakly, so a search through every chat
    /// lets each one's rows go once it has moved on.</summary>
    private sealed class RowsOnDemand(ConversationLog log, string id) : IReadOnlyList<LogItemRow>
    {
        private WeakReference<IReadOnlyList<LogItemRow>>? _held;

        private IReadOnlyList<LogItemRow> Rows
        {
            get
            {
                if (_held is { } held && held.TryGetTarget(out var rows)) return rows;
                rows = log.ReadRows(id) ?? [];
                _held = new WeakReference<IReadOnlyList<LogItemRow>>(rows);
                return rows;
            }
        }

        public LogItemRow this[int index] => Rows[index];
        public int Count => Rows.Count;
        public IEnumerator<LogItemRow> GetEnumerator() => Rows.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public static IReadOnlyList<Result> Run(IReadOnlyList<(LogSession Session, IReadOnlyList<LogItemRow> Rows)> chats, string query, ChatSource? source = null,
                                            int maxChats = 200, CancellationToken cancellationToken = default)
    {
        var terms = Terms(query);
        var results = new List<Result>();
        if (terms.Count == 0) return results;
        foreach (var (session, rows) in chats)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var from = ChatSources.Of(session);
            if (source is { } wanted && from != wanted) continue;
            var title = session.Title;
            // Every word somewhere in the chat: its title or any row.
            var found = new bool[terms.Count];
            for (var t = 0; t < terms.Count; t++) found[t] = Find(title, terms[t]) >= 0;
            var matches = new List<Match>();
            var count = 0;
            foreach (var row in rows)
            {
                var hit = false;
                for (var t = 0; t < terms.Count; t++)
                {
                    if (Contains(row, terms[t]))
                    {
                        found[t] = true;
                        hit = true;
                    }
                }
                if (!hit) continue;
                count++;
                if (matches.Count < MaxMatchesPerChat) matches.Add(new Match(row.Seq, row.Kind, Snippet(row, terms), row.At));
            }
            if (!found.All(f => f)) continue;
            var titleMatch = terms.All(t => Find(title, t) >= 0);
            results.Add(new Result(session, from, titleMatch, matches, count));
        }
        return results.OrderByDescending(r => r.TitleMatch).ThenByDescending(r => r.Session.UpdatedAt).Take(maxChats).ToList();
    }

    /// <summary>The words of a query; a "quoted phrase" is one term.</summary>
    internal static IReadOnlyList<string> Terms(string query)
    {
        var terms = new List<string>();
        var text = query.Trim();
        var i = 0;
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                i++;
                continue;
            }
            if (text[i] == '"')
            {
                var close = text.IndexOf('"', i + 1);
                var phrase = close < 0 ? text[(i + 1)..] : text[(i + 1)..close];
                if (phrase.Trim().Length > 0) terms.Add(phrase.Trim());
                i = close < 0 ? text.Length : close + 1;
                continue;
            }
            var end = i;
            while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
            terms.Add(text[i..end]);
            i = end;
        }
        return terms.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>A tool's output is searched this far (Vision for macOS's limit too).</summary>
    public const int SearchedOutput = 4_000;

    /// <summary>Case and accents ignored: "cafe" finds "Café".</summary>
    private const CompareOptions Loose = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;

    internal static int Find(string? text, string term) => text is null ? -1 : CultureInfo.InvariantCulture.CompareInfo.IndexOf(text, term, Loose);

    private static bool Contains(LogItemRow row, string term) =>
        Find(row.Text, term) >= 0
        || row.Kind == "tool" && (Find(row.ArgSummary, term) >= 0 || Find(row.ToolName, term) >= 0
                                  || Find(row.Output is { Length: > SearchedOutput } head ? head[..SearchedOutput] : row.Output, term) >= 0);

    /// <summary>About 160 characters around the first term found, on one line.</summary>
    internal static string Snippet(LogItemRow row, IReadOnlyList<string> terms)
    {
        var sources = row.Kind == "tool"
            ? new[] { $"{row.ToolName} {row.ArgSummary}".Trim(), row.Text ?? "", row.Output is { Length: > SearchedOutput } output ? output[..SearchedOutput] : row.Output ?? "" }
            : new[] { row.Text ?? "" };
        foreach (var text in sources)
        {
            foreach (var term in terms)
            {
                var at = Find(text, term);
                if (at < 0) continue;
                var start = Math.Max(0, at - 60);
                var end = Math.Min(text.Length, at + term.Length + 100);
                var snippet = ChatRowBuilder.OneLine(text[start..end], 200);
                return (start > 0 ? "…" : "") + snippet + (end < text.Length ? "…" : "");
            }
        }
        return ChatRowBuilder.OneLine(sources[0], 160);
    }
}
