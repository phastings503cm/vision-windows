using System.Text;
using System.Text.Json.Nodes;

namespace Vision.Core;

// MARK: - The harness's self-tools
//
// The model can look at — and manage — the harness itself: the credential vault, its own chat histories, and the
// memory. These are the same stores the UI drives, so anything done here shows up in the app (and the other way
// round). The vault tools are the exception in one direction: values the user hands over in chat land in the vault and
// are then scrubbed from every tool result from then on.
//
// The same tools, the same names and the same words as Vision for macOS (SelfTools.swift).

// MARK: Vault CRUD

/// <summary>`vault_add`: store a credential. The usual flow is the user pasting a value (or pointing at a file to
/// import); from then on the agent only ever writes the placeholder handle and never sees the value again.</summary>
public sealed class VaultAddTool(CredentialVault vault, Action? onChange = null) : IToolExecutor
{
    public const string ToolName = "vault_add";
    public string Name => ToolName;
    public ToolSpec Spec { get; } = new(ToolName,
        "Add a credential to the user's vault (encrypted, under the app's data folder): an API key, token or password. " +
        "After this the value is substituted only where the placeholder handle (double braces around vault: and the name) " +
        "is written, and scrubbed from results. Use when the user gives you a secret to keep (paste, file to import, " +
        "migration) — never ask for a secret that is already in the vault.",
        """
        {"type":"object","properties":{
            "name":{"type":"string","description":"The handle for the placeholder: letters, digits, _ - or . (e.g. OPENAI_API_KEY)."},
            "value":{"type":"string","description":"The secret itself."},
            "kind":{"type":"string","enum":["apiKey","token","password","other"]},
            "description":{"type":"string","description":"What it is / where it's used."},
            "tags":{"type":"array","items":{"type":"string"}},
            "username":{"type":"string","description":"Account or login it belongs to, if any."},
            "url":{"type":"string","description":"Where it's used, e.g. https://api.openai.com."},
            "access":{"type":"string","enum":["allowed","ask","never"],"description":"May the agent use it freely (default), ask first, or never."}
        },"required":["name","value"]}
        """);

    public CredentialVault Vault { get; } = vault;

    public Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var args = JsonArgs.Object(arguments);
        var name = (JsonArgs.String(args, "name") ?? "").Trim();
        if (name.Length == 0) return Task.FromResult<ToolResult>("Error: name is required (e.g. OPENAI_API_KEY).");
        var value = JsonArgs.String(args, "value");
        if (string.IsNullOrEmpty(value)) return Task.FromResult<ToolResult>("Error: value is required.");
        var kind = Kind(JsonArgs.String(args, "kind"));
        var access = Access(JsonArgs.String(args, "access"));
        var tags = (args["tags"] as JsonArray)?.Select(t => t?.ToString() ?? "").Where(t => t.Length > 0);
        try
        {
            var entry = Vault.Add(name, value, kind, JsonArgs.String(args, "description") ?? "", tags,
                JsonArgs.String(args, "username"), JsonArgs.String(args, "url"), access);
            onChange?.Invoke();
            var handle = entry.Placeholder;
            return Task.FromResult<ToolResult>(
                $"Stored {handle} ({entry.Kind.Label()}{(access == VaultAccess.Ask ? ", asks the user first" : "")}). " +
                $"Refer to it as {handle} — the value is hidden from you and scrubbed from results.");
        }
        catch (VaultException error)
        {
            return Task.FromResult<ToolResult>("Error: " + error.Message);
        }
    }

    internal static VaultKind Kind(string? raw) => raw?.ToLowerInvariant() switch
    {
        "token" => VaultKind.Token,
        "password" => VaultKind.Password,
        "other" => VaultKind.Other,
        _ => VaultKind.ApiKey,
    };

    internal static VaultAccess Access(string? raw) => raw?.ToLowerInvariant() switch
    {
        "ask" => VaultAccess.Ask,
        "never" => VaultAccess.Never,
        _ => VaultAccess.Allowed,
    };
}

/// <summary>`vault_update`: change a credential's details, and optionally rotate its value. Found by name.</summary>
public sealed class VaultUpdateTool(CredentialVault vault, Action? onChange = null) : IToolExecutor
{
    public const string ToolName = "vault_update";
    public string Name => ToolName;
    public ToolSpec Spec { get; } = new(ToolName,
        "Update a vault credential's description, tags, username, url, access level or value. Only what you pass changes.",
        """
        {"type":"object","properties":{
            "name":{"type":"string","description":"Which credential (its placeholder handle)."},
            "value":{"type":"string","description":"A new secret value (rotation). Optional."},
            "description":{"type":"string"},"tags":{"type":"array","items":{"type":"string"}},
            "username":{"type":"string"},"url":{"type":"string"},
            "access":{"type":"string","enum":["allowed","ask","never"]}
        },"required":["name"]}
        """);

    public CredentialVault Vault { get; } = vault;

    public Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var args = JsonArgs.Object(arguments);
        var name = JsonArgs.String(args, "name");
        if (name is null || Vault.Entry(name) is not { } entry)
            return Task.FromResult<ToolResult>("Error: no credential with that name (vault_search lists them).");
        var updated = entry;
        if (JsonArgs.String(args, "description") is { } description) updated = updated with { Description = description };
        if (args["tags"] is JsonArray tags)
            updated = updated with { Tags = tags.Select(t => t?.ToString() ?? "").Where(t => t.Length > 0).ToList() };
        if (JsonArgs.String(args, "username") is { } username) updated = updated with { Username = username };
        if (JsonArgs.String(args, "url") is { } url) updated = updated with { Url = url };
        if (JsonArgs.String(args, "access") is { } access) updated = updated with { Access = VaultAddTool.Access(access) };
        try
        {
            Vault.Update(updated, JsonArgs.String(args, "value"));
            onChange?.Invoke();
            return Task.FromResult<ToolResult>($"Updated {entry.Name}.");
        }
        catch (VaultException error)
        {
            return Task.FromResult<ToolResult>("Error: " + error.Message);
        }
    }
}

/// <summary>`vault_delete`: remove a credential, by name. Only when the user asks.</summary>
public sealed class VaultDeleteTool(CredentialVault vault, Action? onChange = null) : IToolExecutor
{
    public const string ToolName = "vault_delete";
    public string Name => ToolName;
    public ToolSpec Spec { get; } = new(ToolName,
        "Delete a credential from the vault, by name. Only when the user asks — this cannot be undone.",
        """{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}""");

    public CredentialVault Vault { get; } = vault;

    public Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var name = JsonArgs.String(JsonArgs.Object(arguments), "name");
        if (name is null || Vault.Entry(name) is not { } entry)
            return Task.FromResult<ToolResult>("Error: no credential with that name.");
        try
        {
            Vault.Delete(entry.Id);
            onChange?.Invoke();
            return Task.FromResult<ToolResult>($"Deleted {entry.Name}.");
        }
        catch (VaultException error)
        {
            return Task.FromResult<ToolResult>("Error: " + error.Message);
        }
    }
}

// MARK: Chats

/// <summary>`chat_search`: full-text search across every chat's transcript — what the user said, what the model
/// answered, what tools printed. The way to answer "when did we talk about X?" without asking.</summary>
public sealed class ChatSearchTool(ConversationLog? log = null, int limit = 12, string? directory = null) : IToolExecutor
{
    public const string ToolName = "chat_search";
    public string Name => ToolName;
    public ToolSpec Spec { get; } = new(ToolName,
        "Search all chat histories (every chat's transcript on disk) for words — finds the chats where something was " +
        "discussed, with matching snippets. Use to recall a decision, a path, a name from another conversation.",
        """
        {"type":"object","properties":{
            "query":{"type":"string","description":"Words to match; every word must appear."},
            "limit":{"type":"integer","description":"Max matches (default 12)."}
        },"required":["query"]}
        """);

    /// <summary>The conversations folder, used when no <see cref="ConversationLog"/> was handed in.</summary>
    public string Directory { get; } = directory ?? Path.Combine(AppPaths.Root, "conversations");
    public int DefaultLimit { get; } = limit;

    public Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var args = JsonArgs.Object(arguments);
        var query = (JsonArgs.String(args, "query") ?? "").Trim();
        if (query.Length == 0) return Task.FromResult<ToolResult>("Error: query is required.");
        var words = query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var cap = Math.Max(1, JsonArgs.Int(args, "limit", DefaultLimit));
        var chats = log is not null ? log.List().Select(s => (s.Id, s.Title, s.UpdatedAt)) : ReadFromDisk();
        var hits = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var searched = 0;
        foreach (var (id, title, updated) in chats.OrderByDescending(c => c.UpdatedAt))
        {
            searched++;
            var rows = log is not null
                ? log.LoadItems(id).Select(r => (r.Kind, r.Text, r.Output)).ToList()
                : ReadItemsFromDisk(id);
            foreach (var row in rows)
            {
                foreach (var text in new[] { row.Text, row.Output }.Where(t => !string.IsNullOrEmpty(t)))
                {
                    var lower = text!.ToLowerInvariant();
                    if (!words.All(lower.Contains)) continue;
                    var snippet = Snippet(text, words);
                    if (!seen.Add(id + "\u0000" + snippet)) break;
                    hits.Add($"{title} ({id[..Math.Min(8, id.Length)]}) · [{row.Kind}]{" · " + updated.LocalDateTime.ToString("yyyy-MM-dd HH:mm")}\n  {snippet}");
                    break;
                }
                if (hits.Count >= cap * 4) break;
            }
            if (hits.Count >= cap * 4) break;
        }
        if (hits.Count == 0)
            return Task.FromResult<ToolResult>($"No chat mentions “{query}” ({searched} chats searched).");
        var output = new StringBuilder(string.Join("\n", hits.Take(cap)));
        output.Append("\nOpen a chat by its title in the sidebar; read_chat reads an adjacent conversation by id.");
        return Task.FromResult<ToolResult>(output.ToString());
    }

    /// <summary>A line that carries every word, else a window around the first.</summary>
    internal static string Snippet(string text, IReadOnlyList<string> words)
    {
        foreach (var line in text.Split('\n'))
        {
            var lower = line.ToLowerInvariant();
            if (words.All(lower.Contains))
            {
                var trimmed = line.Trim();
                return trimmed.Length > 240 ? trimmed[..240] : trimmed;
            }
        }
        var index = text.ToLowerInvariant().IndexOf(words[0], StringComparison.Ordinal);
        if (index < 0) return text.Length > 240 ? text[..240] : text;
        var start = Math.Max(0, index - 60);
        var slice = text[start..];
        return slice.Length > 240 ? slice[..240] : slice;
    }

    private List<(string Id, string Title, DateTimeOffset UpdatedAt)> ReadFromDisk()
    {
        var list = new List<(string, string, DateTimeOffset)>();
        if (!System.IO.Directory.Exists(Directory)) return list;
        foreach (var file in System.IO.Directory.GetFiles(Directory, "*.json"))
        {
            var id = Path.GetFileNameWithoutExtension(file);
            var title = id;
            DateTimeOffset updated = File.GetLastWriteTimeUtc(file);
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
                if (doc.RootElement.TryGetProperty("session", out var session))
                {
                    if (session.TryGetProperty("title", out var t) && t.GetString() is { Length: > 0 } name) title = name;
                    if (session.TryGetProperty("updatedAt", out var u) && u.TryGetDateTimeOffset(out var when)) updated = when;
                }
            }
            catch (Exception error) when (error is System.Text.Json.JsonException or IOException) { }
            list.Add((id, title, updated));
        }
        return list;
    }

    private List<(string Kind, string? Text, string? Output)> ReadItemsFromDisk(string id)
    {
        var rows = new List<(string, string?, string?)>();
        var file = Path.Combine(Directory, id + ".json");
        if (!File.Exists(file)) return rows;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
            if (!doc.RootElement.TryGetProperty("items", out var items)) return rows;
            foreach (var item in items.EnumerateArray())
            {
                rows.Add((item.TryGetProperty("kind", out var k) ? k.GetString() ?? "text" : "text",
                          item.TryGetProperty("text", out var t) ? t.GetString() : null,
                          item.TryGetProperty("output", out var o) ? o.GetString() : null));
            }
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or IOException) { }
        return rows;
    }
}

// MARK: Introspection

/// <summary>`harness_info`: what the harness itself is — version, data folder, memory, the vault, prompt history —
/// so the model can answer "what do you have?" and act on it without guessing paths.</summary>
public sealed class HarnessInfoTool(CredentialVault vault, HarnessMemory memory, Func<int>? promptCount = null,
                                    Func<string, string?>? extra = null) : IToolExecutor
{
    public const string ToolName = "harness_info";
    public string Name => ToolName;
    public ToolSpec Spec { get; } = new(ToolName,
        "Introspect the harness itself: app version and data folder, harness memory file paths, credential vault " +
        "count, prompt-history count, and the chat transcripts folder. Use to see what the harness has before " +
        "importing, migrating or reporting.",
        """{"type":"object","properties":{}}""");

    public CredentialVault Vault { get; } = vault;
    public HarnessMemory Memory { get; } = memory;

    public Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var credentials = Vault.All.Count;
        var lines = new List<string>
        {
            "App: Vision for Windows (C#, .NET) running in this PC's app folder.",
            "Data folder: " + AppPaths.Root,
            "Chat transcripts: " + Path.Combine(AppPaths.Root, "conversations"),
            $"Memory: durable {Memory.MemoryFile}; daily logs {Memory.MemoryDirectory}\\",
            $"Vault: {credentials} credential{(credentials == 1 ? "" : "s")} — vault_search lists them; vault_add/_update/_delete manage them.",
        };
        if (promptCount?.Invoke() is { } prompts && prompts >= 0)
            lines.Add($"Prompt history: {prompts} record{(prompts == 1 ? "" : "s")} (all modes).");
        if (extra?.Invoke("automations") is { Length: > 0 } automations) lines.Add("Automations: " + automations);
        return Task.FromResult<ToolResult>(string.Join("\n", lines));
    }
}

// MARK: Memory import

/// <summary>`import_memory`: pull memories from another install — OpenClaw's `~/.openclaw/memory/`, a Vision
/// backup's MEMORY.md + memory/, or any `MEMORY.md` — into this harness's general memory, where every mode and every
/// chat reads it.</summary>
public sealed class ImportMemoryTool(HarnessMemory memory) : IToolExecutor
{
    public const string ToolName = "import_memory";
    public string Name => ToolName;
    public ToolSpec Spec { get; } = new(ToolName,
        "Import memories from another agent install into this harness's general memory (available in every chat). " +
        "Point at a folder or file: a MEMORY.md, a memory/ directory of daily logs, OpenClaw's ~/.openclaw/memory, or " +
        "a Vision data folder or backup. Lines are deduplicated; durable=true puts them in MEMORY.md (default), " +
        "false into dated daily logs.",
        """
        {"type":"object","properties":{
            "path":{"type":"string","description":"A file or folder to import from."},
            "durable":{"type":"boolean","description":"true = durable MEMORY.md (default); false = daily logs.","default":true}
        },"required":["path"]}
        """);

    public HarnessMemory Memory { get; } = memory;

    public Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var args = JsonArgs.Object(arguments);
        var raw = JsonArgs.String(args, "path");
        if (string.IsNullOrWhiteSpace(raw)) return Task.FromResult<ToolResult>("Error: path is required (a folder or a .md file).");
        // Paths the model writes are relative to the project folder, like every other file tool.
        var path = raw.StartsWith("~", StringComparison.Ordinal)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), raw.TrimStart('~', '/', '\\'))
            : context.Policy.Resolve(raw).Path;
        var durable = JsonArgs.Bool(args, "durable", true);
        if (!File.Exists(path) && !Directory.Exists(path))
            return Task.FromResult<ToolResult>($"Error: nothing exists at {path}.");
        var result = Memory.ImportMemories(path, durable);
        if (result.FilesRead == 0)
            return Task.FromResult<ToolResult>($"Error: no readable .md files under {path}.");
        return Task.FromResult<ToolResult>(
            $"Imported {result.LinesAdded} new line{(result.LinesAdded == 1 ? "" : "s")} from {result.FilesRead} " +
            $"file{(result.FilesRead == 1 ? "" : "s")} ({result.LinesSkipped} already known) into " +
            $"{(durable ? "durable MEMORY.md" : "the daily logs")}. Written to {result.Target}.");
    }
}
