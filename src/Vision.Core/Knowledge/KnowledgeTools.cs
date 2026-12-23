using System.Text.Json.Nodes;

namespace Vision.Core;

// MARK: - Knowledge pack tools
//
// The chat's model — often a big hosted one, acting as the teacher — reads and grows the user's knowledge packs (see
// KnowledgePacks), and drives Periscope (PeriscopeTool), which tests and compiles them into the user's private models.
// Vision for macOS's KnowledgeTools.swift. The pack folders and the default pack are read when a call runs, so a change in
// Settings applies to the next call without rebuilding the chat's tools.

/// <summary>Search the packs, or list them.</summary>
public sealed class KnowledgeSearchTool(Func<IReadOnlyList<string>> roots) : IToolExecutor
{
    public const string ToolName = "knowledge_search";

    public KnowledgeSearchTool(IReadOnlyList<string> roots) : this(() => roots) { }

    public string Name => ToolName;
    public ToolSpec Spec { get; } = new(ToolName,
        "Search the user's knowledge packs (%USERPROFILE%\\KnowledgePacks): what they want their private models to know (facts) and how they want them to answer (behaviours). An empty query lists the packs with their counts. Returns fact ids, so you can tell the user which to confirm.",
        """{"type":"object","properties":{"query":{"type":"string","description":"Words to match. Empty lists the packs."},"pack":{"type":"string","description":"Only this pack (name or slug)."},"status":{"type":"string","enum":["confirmed","proposed","all"],"description":"Which facts (default confirmed)."}}}""");

    public Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken) =>
        Task.Run(() => new ToolResult(Execute(arguments)), cancellationToken);

    internal string Execute(string arguments)
    {
        var folders = roots();
        var query = (JsonArgs.String(arguments, "query") ?? "").Trim();
        var status = JsonArgs.String(arguments, "status") ?? "confirmed";
        var packs = KnowledgePacks.List(folders);
        if (JsonArgs.String(arguments, "pack") is { Length: > 0 } key)
        {
            if (KnowledgePacks.Find(key, folders) is not { } one)
                return $"Error: no knowledge pack named “{key}”. Packs: {string.Join(", ", packs.Select(p => p.Name))}.";
            packs = [one];
        }
        if (packs.Count == 0)
            return $"There are no knowledge packs yet ({(folders.Count > 0 ? folders[0] : @"%USERPROFILE%\KnowledgePacks")}). knowledge_add creates one.";
        if (query.Length == 0)
        {
            var lines = packs.Select(p =>
            {
                var s = p.Summary();
                return $"- {s.Name} ({s.Slug}): {s.ConfirmedFacts} confirmed facts, {s.ProposedFacts} proposed, {s.Behaviours} behaviours, v{s.Version}"
                       + (s.Scorecards > 0 ? $", {s.Scorecards} scorecards" : "")
                       + (p.Description.Length == 0 ? "" : $" — {p.Description}");
            });
            return $"{packs.Count} knowledge pack{(packs.Count == 1 ? "" : "s")}:\n" + string.Join("\n", lines);
        }
        var found = new List<string>();
        foreach (var pack in packs)
        {
            var facts = pack.Facts(status == "all" ? null : status);
            var index = new KnowledgeIndex(facts);
            foreach (var hit in index.Search(query, 8))
            {
                var fact = facts.FirstOrDefault(f => KnowledgeJson.StrOrNull(f, "statement") is { } s && string.Join(" ", s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) == hit.Statement);
                var id = KnowledgeJson.StrOrNull(fact, "id") ?? "?";
                var st = KnowledgeJson.Str(fact, "status");
                found.Add($"- [{pack.Slug} {id} {st}] {hit.Statement}" + (hit.Source.Length == 0 ? "" : " " + hit.Source));
            }
        }
        return found.Count == 0 ? $"Nothing in the packs matches “{query}”." : string.Join("\n", found);
    }
}

/// <summary>Add facts or a behaviour to a pack.</summary>
public sealed class KnowledgeAddTool(Func<IReadOnlyList<string>> roots, Func<string> defaultPack, string? chatId, string? model,
                                     Action? onChange = null) : IToolExecutor
{
    public const string ToolName = "knowledge_add";

    public KnowledgeAddTool(IReadOnlyList<string> roots, string defaultPack, string? chatId, string? model, Action? onChange = null)
        : this(() => roots, () => defaultPack, chatId, model, onChange) { }

    public string Name => ToolName;
    public ToolSpec Spec { get; } = new(ToolName,
        "Add to one of the user's knowledge packs, so their private models learn it (Periscope tests and compiles packs into model weights; chats read them back at once). Use it when the user asks you to remember something for their models, to teach their models what worked, or to turn a document or this conversation into knowledge. Facts must be atomic, true and self-contained (one claim, positive wording, names spelled exactly as used). A behaviour is a question with the answer the user accepted (and, optionally, the answer they rejected and why). Set confirmed=true only when the user has explicitly stated or approved the item in this conversation; otherwise items are proposed and the user confirms them later (Knowledge Packs window, or knowledge_search with status proposed). The pack is created if it doesn't exist.",
        """
        {"type":"object","properties":{
          "pack":{"type":"string","description":"Pack name or slug. Default: the user's default pack."},
          "facts":{"type":"array","items":{"type":"object","properties":{
            "statement":{"type":"string"},"subject":{"type":"string"},"relation":{"type":"string"},"object":{"type":"string"},
            "aliases":{"type":"array","items":{"type":"string"}},"kind":{"type":"string","enum":["new","update","terminology"]},
            "quote":{"type":"string","description":"Verbatim text this came from, if any."}},"required":["statement"]}},
          "behaviour":{"type":"object","properties":{
            "question":{"type":"string"},"accepted":{"type":"string"},"rejected":{"type":"string"},"feedback":{"type":"string"}},
            "required":["question","accepted"]},
          "confirmed":{"type":"boolean","description":"Only true when the user explicitly stated or approved these items."}}}
        """);

    public Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken) =>
        Task.Run(() => new ToolResult(Execute(arguments)), cancellationToken);

    internal string Execute(string arguments)
    {
        var dict = JsonArgs.Object(arguments);
        var folders = roots();
        var key = KnowledgeJson.StrOrNull(dict, "pack") is { Length: > 0 } named ? named : defaultPack();
        var confirmed = KnowledgeJson.Bool(dict, "confirmed") ?? false;
        var by = confirmed ? "user" : "teacher";
        try
        {
            var pack = KnowledgePacks.Find(key, folders) ?? KnowledgePacks.Create(key, folders, by: "vision");
            JsonObject Source()
            {
                var source = new JsonObject { ["kind"] = "chat" };
                if (chatId is not null) source["ref"] = chatId;
                if (model is not null) source["model"] = model;
                return source;
            }
            var report = new List<string>();
            if (dict["facts"] is JsonArray facts && facts.Count > 0)
            {
                var records = new List<JsonObject>();
                foreach (var item in facts)
                {
                    // Swift's `as? [[String: Any]]`: a list that isn't all objects is no list of facts.
                    if (item is not JsonObject f)
                    {
                        records.Clear();
                        break;
                    }
                    var record = (JsonObject)f.DeepClone();
                    var source = Source();
                    if (KnowledgeJson.StrOrNull(f, "quote") is { Length: > 0 } quote) source["span"] = quote;
                    record.Remove("quote");
                    record["source"] = source;
                    records.Add(record);
                }
                if (records.Count > 0)
                {
                    var stored = pack.AddFacts(records, by);
                    report.Add($"{stored.Count} fact{(stored.Count == 1 ? "" : "s")} in “{pack.Name}” ({(confirmed ? "confirmed" : "proposed — the user confirms them")}): "
                               + string.Join(", ", stored.Select(s => KnowledgeJson.StrOrNull(s, "id") ?? "?")));
                }
            }
            if (dict["behaviour"] is JsonObject b && KnowledgeJson.StrOrNull(b, "question") is { } q && KnowledgeJson.StrOrNull(b, "accepted") is { } a)
            {
                var record = new JsonObject
                {
                    ["turns"] = new JsonArray(new JsonArray("user", q)),
                    ["accepted"] = a,
                    ["source"] = Source(),
                };
                if (KnowledgeJson.StrOrNull(b, "rejected") is { Length: > 0 } r) record["rejected"] = r;
                if (KnowledgeJson.StrOrNull(b, "feedback") is { Length: > 0 } fb) record["feedback"] = fb;
                record["status"] = confirmed ? "confirmed" : "proposed";
                var stored = pack.AddBehaviours([record], confirmed ? "vision" : "teacher");
                report.Add(stored.Count == 0
                    ? $"That behaviour is already in “{pack.Name}”."
                    : $"1 behaviour added to “{pack.Name}” ({KnowledgeJson.StrOrNull(stored[0], "id") ?? "?"}).");
            }
            if (report.Count == 0) return "Error: give facts or a behaviour to add.";
            onChange?.Invoke();
            return string.Join("\n", report) + $"\nPack folder: {pack.Folder}";
        }
        catch (Exception error) when (error is KnowledgePackException or IOException or UnauthorizedAccessException)
        {
            return $"Error: {error.Message}";
        }
    }
}
