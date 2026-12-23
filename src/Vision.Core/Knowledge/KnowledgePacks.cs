using System.Text;
using System.Text.Json.Nodes;

namespace Vision.Core;

// MARK: - Knowledge packs (`knowledge-pack/1`)
//
// What the user wants their private models to know and do, kept as plain files in %USERPROFILE%\KnowledgePacks\<pack>\ —
// shared with Periscope, which tests models against a pack and compiles it into their weights where that pays
// (github.com/gnubyte/periscope, docs/knowledge-packs.md). Vision is where the user notices what worked: an answer they mark
// right becomes a behaviour, a fact they (or the chat's model, acting as teacher) state becomes a fact. Every chat can read
// the packs back right away (retrieval: the "Known facts" block), before any training.
//
// Records are kept as JSON objects, not classes, so fields Periscope (or the user) added round-trip untouched. Writes replace
// a file atomically and bump pack.json's version, as Periscope's `Pack.touch` does. Vision for macOS's KnowledgePacks.swift.

public sealed class KnowledgePackException(string message) : Exception(message)
{
    public static KnowledgePackException NotAPack(string path) => new($"Not a knowledge pack (no pack.json): {path}");
    public static KnowledgePackException NoSuchPack(string key) => new($"There's no knowledge pack named “{key}”.");
    public static KnowledgePackException Invalid(string why) => new(why);
}

public sealed class KnowledgePack
{
    public const string Format = "knowledge-pack/1";
    private readonly Lock _lock = new();

    /// <summary>The pack's folder.</summary>
    public string Folder { get; }
    public JsonObject Meta { get; private set; }

    public KnowledgePack(string folder)
    {
        Folder = folder;
        var metaPath = Path.Combine(folder, "pack.json");
        JsonObject? meta = null;
        try
        {
            if (File.Exists(metaPath)) meta = KnowledgeJson.Object(File.ReadAllText(metaPath));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            meta = null;
        }
        if (meta is null || !KnowledgeJson.Str(meta, "format").StartsWith("knowledge-pack/", StringComparison.Ordinal))
            throw KnowledgePackException.NotAPack(folder);
        Meta = meta;
    }

    private string FolderName => Path.GetFileName(Path.TrimEndingDirectorySeparator(Folder));

    public string Id => KnowledgeJson.StrOrNull(Meta, "id") ?? FolderName;
    public string Name => KnowledgeJson.StrOrNull(Meta, "name") ?? FolderName;
    public string Slug => KnowledgeJson.StrOrNull(Meta, "slug") ?? FolderName;
    public int Version => KnowledgeJson.Int(Meta, "version") ?? 1;
    public string Description => KnowledgeJson.StrOrNull(Meta, "description") ?? "";

    private string FactsFile => Path.Combine(Folder, "facts.jsonl");
    private string BehavioursFile => Path.Combine(Folder, "behaviours.jsonl");

    // MARK: Reading

    public List<JsonObject> AllFacts() => KnowledgePacks.ReadJsonl(FactsFile);
    public List<JsonObject> AllBehaviours() => KnowledgePacks.ReadJsonl(BehavioursFile);

    /// <summary>Confirmed facts valid today and not superseded — what chats and tests use. <paramref name="status"/> null
    /// takes every status.</summary>
    public List<JsonObject> Facts(string? status = "confirmed", DateTimeOffset? on = null)
    {
        var all = AllFacts();
        var superseded = all.Where(f => KnowledgeJson.StrOrNull(f, "status") == "confirmed")
            .SelectMany(f => KnowledgeJson.Strings(f["supersedes"]) ?? []).ToHashSet(StringComparer.Ordinal);
        var today = KnowledgePacks.Day(on ?? DateTimeOffset.UtcNow);
        return all.Where(f =>
        {
            if (status is not null && KnowledgeJson.StrOrNull(f, "status") != status) return false;
            if (KnowledgeJson.StrOrNull(f, "id") is { } id && superseded.Contains(id)) return false;
            if (KnowledgeJson.StrOrNull(f, "valid_from") is { } from && string.CompareOrdinal(TextUtil.Prefix(from, 10), today) > 0) return false;
            if (KnowledgeJson.StrOrNull(f, "valid_to") is { } to && string.CompareOrdinal(TextUtil.Prefix(to, 10), today) < 0) return false;
            return true;
        }).ToList();
    }

    public List<JsonObject> Behaviours(string? status = "confirmed") =>
        AllBehaviours().Where(b => status is null || KnowledgeJson.StrOrNull(b, "status") == status).ToList();

    public sealed record SummaryInfo(string Id, string Slug, string Name, string Path, int Version,
                                     int ConfirmedFacts, int ProposedFacts, int Behaviours, int Scorecards);

    public SummaryInfo Summary()
    {
        var facts = AllFacts();
        var cards = 0;
        try
        {
            var folder = Path.Combine(Folder, "scorecards");
            if (Directory.Exists(folder)) cards = Directory.GetFiles(folder, "*.json").Length;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            cards = 0;
        }
        return new SummaryInfo(Id, Slug, Name, Folder, Version,
            facts.Count(f => KnowledgeJson.StrOrNull(f, "status") == "confirmed"),
            facts.Count(f => KnowledgeJson.StrOrNull(f, "status") == "proposed"),
            AllBehaviours().Count(b => KnowledgeJson.StrOrNull(b, "status") != "rejected"),
            cards);
    }

    // MARK: Writing

    /// <summary>Add facts. One that is the same fact as one already there (<see cref="KnowledgePacks.FactKey"/>) isn't added
    /// again (the existing record comes back instead). <paramref name="by"/> "user" confirms them; anyone else (the teacher
    /// model, an extractor) proposes.</summary>
    public List<JsonObject> AddFacts(IEnumerable<JsonObject> facts, string by = "user", DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        lock (_lock)
        {
            var existing = AllFacts();
            var byKey = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var f in existing)
                if (KnowledgePacks.FactKey(f) is { Length: > 0 } key) byKey[key] = f;
            var output = new List<JsonObject>();
            var added = 0;
            foreach (var raw in facts)
            {
                var record = KnowledgePacks.NormalizeFact(raw, by, at);
                var key = KnowledgePacks.FactKey(record);
                if (key.Length > 0 && byKey.TryGetValue(key, out var same))
                {
                    output.Add(same);
                    continue;
                }
                existing.Add(record);
                if (key.Length > 0) byKey[key] = record;
                output.Add(record);
                added++;
            }
            if (added > 0)
            {
                KnowledgePacks.WriteJsonl(existing, FactsFile);
                Touch(by, $"added {added} fact{(added == 1 ? "" : "s")}", at);
            }
            return output;
        }
    }

    /// <summary>Add behaviours (an accepted answer to a conversation, optionally with the answer it replaced). The same
    /// conversation with the same answer isn't added twice.</summary>
    public List<JsonObject> AddBehaviours(IEnumerable<JsonObject> items, string by = "vision", DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        lock (_lock)
        {
            var existing = AllBehaviours();
            var seen = existing.Select(KnowledgePacks.BehaviourKey).ToHashSet(StringComparer.Ordinal);
            var output = new List<JsonObject>();
            foreach (var raw in items)
            {
                var record = KnowledgePacks.NormalizeBehaviour(raw, by, at);
                if (!seen.Add(KnowledgePacks.BehaviourKey(record))) continue;
                existing.Add(record);
                output.Add(record);
            }
            if (output.Count > 0)
            {
                KnowledgePacks.WriteJsonl(existing, BehavioursFile);
                Touch(by, $"added {output.Count} behaviour{(output.Count == 1 ? "" : "s")}", at);
            }
            return output;
        }
    }

    /// <summary>Set facts' status (confirm, reject, or back to proposed). Returns how many changed.</summary>
    public int SetStatus(string status, IEnumerable<string> ids, string by = "user", DateTimeOffset? now = null)
    {
        if (status is not ("proposed" or "confirmed" or "rejected")) throw KnowledgePackException.Invalid($"Unknown status {status}");
        var at = now ?? DateTimeOffset.UtcNow;
        var wanted = ids.ToHashSet(StringComparer.Ordinal);
        lock (_lock)
        {
            var all = AllFacts();
            var changed = 0;
            foreach (var f in all)
            {
                if (KnowledgeJson.StrOrNull(f, "id") is { } id && wanted.Contains(id) && KnowledgeJson.StrOrNull(f, "status") != status)
                {
                    f["status"] = status;
                    changed++;
                }
            }
            if (changed > 0)
            {
                KnowledgePacks.WriteJsonl(all, FactsFile);
                Touch(by, $"{status} {changed} fact{(changed == 1 ? "" : "s")}", at);
            }
            return changed;
        }
    }

    private void Touch(string by, string what, DateTimeOffset now)
    {
        var stamp = KnowledgePacks.Iso(now);
        var meta = (JsonObject)Meta.DeepClone();
        meta["version"] = Version + 1;
        meta["updated"] = stamp;
        var history = meta["history"] is JsonArray old ? old.Select(h => h?.DeepClone()).ToList() : [];
        history.Add(new JsonObject { ["at"] = stamp, ["by"] = by, ["what"] = what });
        meta["history"] = new JsonArray(history.Skip(Math.Max(0, history.Count - 200)).ToArray());
        KnowledgeJson.AtomicWrite(Path.Combine(Folder, "pack.json"), KnowledgeJson.Write(meta, indented: true) + "\n");
        Meta = meta;
    }
}

public static class KnowledgePacks
{
    /// <summary>The environment variable that names other pack folders (separated by ';' on Windows, the way Periscope's
    /// Python splits a path list there).</summary>
    public const string FoldersVariable = "KNOWLEDGE_PACKS";

    /// <summary>%USERPROFILE%\KnowledgePacks, or the folders in KNOWLEDGE_PACKS, as Periscope reads them.</summary>
    public static IReadOnlyList<string> DefaultRoots(IReadOnlyDictionary<string, string?>? environment = null)
    {
        var value = environment is not null ? environment.GetValueOrDefault(FoldersVariable) : Environment.GetEnvironmentVariable(FoldersVariable);
        if (!string.IsNullOrEmpty(value))
            return value.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(ExpandPath).ToList();
        return [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "KnowledgePacks")];
    }

    /// <summary>A folder the user typed: "~" is their profile folder, %VARIABLES% are expanded.</summary>
    public static string ExpandPath(string path)
    {
        var text = Environment.ExpandEnvironmentVariables(path.Trim());
        if (text == "~" || text.StartsWith("~/", StringComparison.Ordinal) || text.StartsWith("~\\", StringComparison.Ordinal))
            text = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + text[1..];
        return text;
    }

    /// <summary>Every pack under <paramref name="roots"/>, by folder name.</summary>
    public static List<KnowledgePack> List(IEnumerable<string> roots)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var output = new List<KnowledgePack>();
        foreach (var root in roots)
        {
            string[] dirs;
            try
            {
                dirs = Directory.Exists(root) ? Directory.GetDirectories(root) : [];
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var dir in dirs.OrderBy(d => Path.GetFileName(d), StringComparer.Ordinal))
            {
                KnowledgePack pack;
                try
                {
                    pack = new KnowledgePack(dir);
                }
                catch (KnowledgePackException)
                {
                    continue;
                }
                if (seen.Add(pack.Id)) output.Add(pack);
            }
        }
        return output;
    }

    /// <summary>A pack by id, slug, folder name or name (case ignored).</summary>
    public static KnowledgePack? Find(string key, IEnumerable<string> roots)
    {
        var k = key.Trim().ToLowerInvariant();
        var all = List(roots);
        return all.FirstOrDefault(p => new[] { p.Id, p.Slug, Path.GetFileName(Path.TrimEndingDirectorySeparator(p.Folder)) }
                   .Any(n => n.ToLowerInvariant() == k))
               ?? all.FirstOrDefault(p => p.Name.ToLowerInvariant() == k);
    }

    /// <summary>Make a pack in the first root.</summary>
    public static KnowledgePack Create(string name, IReadOnlyList<string> roots, string description = "", string by = "vision",
                                       DateTimeOffset? now = null)
    {
        if (roots.Count == 0) throw KnowledgePackException.Invalid("No folder for knowledge packs");
        var root = roots[0];
        Directory.CreateDirectory(root);
        var slug = Slugify(name);
        var dir = Path.Combine(root, slug);
        for (var n = 2; Directory.Exists(dir) || File.Exists(dir); n++) dir = Path.Combine(root, $"{slug}-{n}");
        Directory.CreateDirectory(dir);
        var stamp = Iso(now ?? DateTimeOffset.UtcNow);
        var meta = new JsonObject
        {
            ["format"] = KnowledgePack.Format, ["id"] = ShortId(), ["slug"] = Path.GetFileName(dir), ["name"] = name,
            ["description"] = description, ["created"] = stamp, ["updated"] = stamp, ["version"] = 1,
            ["languages"] = new JsonArray("en"), ["license"] = "private",
            ["history"] = new JsonArray(new JsonObject { ["at"] = stamp, ["by"] = by, ["what"] = "created" }),
        };
        KnowledgeJson.AtomicWrite(Path.Combine(dir, "pack.json"), KnowledgeJson.Write(meta, indented: true) + "\n");
        foreach (var file in new[] { "facts.jsonl", "behaviours.jsonl" }) File.WriteAllBytes(Path.Combine(dir, file), []);
        return new KnowledgePack(dir);
    }

    // MARK: Records

    private static string Trimmed(JsonObject f, string key) => KnowledgeJson.Str(f, key).Trim();

    public static JsonObject NormalizeFact(JsonObject raw, string by, DateTimeOffset now)
    {
        var f = (JsonObject)raw.DeepClone();
        if (Trimmed(f, "statement").Length == 0)
        {
            if (Trimmed(f, "subject").Length == 0 || Trimmed(f, "relation").Length == 0 || Trimmed(f, "object").Length == 0)
                throw KnowledgePackException.Invalid("A fact needs a statement, or a subject, relation and object");
            f["statement"] = $"{Trimmed(f, "subject")} {Trimmed(f, "relation")} {Trimmed(f, "object")}.";
        }
        foreach (var k in new[] { "subject", "relation", "object" })
            if (!f.ContainsKey(k)) f[k] = "";
        var confirmedBy = by is "user" or "me";
        if (!f.ContainsKey("id")) f["id"] = "f-" + ShortId();
        if (!f.ContainsKey("aliases")) f["aliases"] = new JsonArray();
        if (!f.ContainsKey("kind")) f["kind"] = "new";
        if (KnowledgeJson.Str(f, "kind") is not ("new" or "update" or "terminology"))
            throw KnowledgePackException.Invalid("A fact's kind is new, update or terminology");
        if (!f.ContainsKey("source")) f["source"] = new JsonObject { ["kind"] = "note" };
        foreach (var k in new[] { "valid_from", "valid_to" })
            if (!f.ContainsKey(k)) f[k] = null;
        if (!f.ContainsKey("supersedes")) f["supersedes"] = new JsonArray();
        if (!f.ContainsKey("confidence")) f["confidence"] = confirmedBy ? 1.0 : 0.8;
        if (!f.ContainsKey("status")) f["status"] = confirmedBy ? "confirmed" : "proposed";
        if (KnowledgeJson.Str(f, "status") is not ("proposed" or "confirmed" or "rejected"))
            throw KnowledgePackException.Invalid("A fact's status is proposed, confirmed or rejected");
        if (!f.ContainsKey("added_by")) f["added_by"] = by;
        if (!f.ContainsKey("created")) f["created"] = Iso(now);
        if (!f.ContainsKey("tags")) f["tags"] = new JsonArray();
        return f;
    }

    public static JsonObject NormalizeBehaviour(JsonObject raw, string by, DateTimeOffset now)
    {
        var b = (JsonObject)raw.DeepClone();
        if (KnowledgeJson.StrOrNull(b, "accepted") is not { } accepted || accepted.Trim().Length == 0)
            throw KnowledgePackException.Invalid("A behaviour needs an accepted answer");
        var turns = new JsonArray();
        if (b["turns"] is JsonArray pairs)
        {
            foreach (var pair in pairs)
            {
                if (pair is not JsonArray two || two.Count != 2) continue;
                turns.Add(new JsonArray(KnowledgeJson.Describe(two[0]), KnowledgeJson.Describe(two[1])));
            }
        }
        if (turns.Count == 0) throw KnowledgePackException.Invalid("A behaviour needs the conversation before the answer");
        b["turns"] = turns;
        if (!b.ContainsKey("id")) b["id"] = "b-" + ShortId();
        foreach (var k in new[] { "system", "rejected", "feedback" })
            if (!b.ContainsKey(k)) b[k] = null;
        if (!b.ContainsKey("weight")) b["weight"] = 1.0;
        if (!b.ContainsKey("source")) b["source"] = new JsonObject { ["kind"] = "note" };
        if (!b.ContainsKey("status")) b["status"] = by is "user" or "me" or "vision" ? "confirmed" : "proposed";
        if (!b.ContainsKey("added_by")) b["added_by"] = by;
        if (!b.ContainsKey("created")) b["created"] = Iso(now);
        if (!b.ContainsKey("tags")) b["tags"] = new JsonArray();
        return b;
    }

    /// <summary>What makes two facts the same fact (as Periscope's <c>fact_key</c>): subject, relation and object, normalised,
    /// when all three are there; otherwise the normalised statement ("s:…"); "" when a fact has neither.</summary>
    public static string FactKey(JsonObject f)
    {
        var parts = new[] { "subject", "relation", "object" }.Select(k => Norm(KnowledgeJson.Str(f, k))).ToArray();
        if (parts.All(p => p.Length > 0)) return string.Join("|", parts);
        var statement = Norm(KnowledgeJson.Str(f, "statement"));
        return statement.Length == 0 ? "" : "s:" + statement;
    }

    internal static string BehaviourKey(JsonObject b)
    {
        var turns = b["turns"] is JsonArray pairs
            ? string.Join("\u0002", pairs.Select(p => KnowledgeJson.Strings(p) is { } pair ? string.Join("\u0001", pair) : ""))
            : "";
        return turns + "\u0003" + Norm(KnowledgeJson.Str(b, "accepted"));
    }

    internal static string Norm(string s) =>
        string.Join(" ", s.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public static string Slugify(string name)
    {
        var output = new StringBuilder();
        var dash = false;
        foreach (var ch in name.ToLowerInvariant())
        {
            if (char.IsAscii(ch) && char.IsLetterOrDigit(ch))
            {
                output.Append(ch);
                dash = false;
            }
            else if (!dash && output.Length > 0)
            {
                output.Append('-');
                dash = true;
            }
        }
        var slug = output.ToString().TrimEnd('-');
        return slug.Length == 0 ? "pack" : TextUtil.Prefix(slug, 60);
    }

    internal static string ShortId() => Guid.NewGuid().ToString("N")[..10];

    internal static string Iso(DateTimeOffset date) => KnowledgeJson.Iso(date);

    internal static string Day(DateTimeOffset date) => Iso(date)[..10];

    // MARK: Files

    public static List<JsonObject> ReadJsonl(string path)
    {
        string text;
        try
        {
            if (!File.Exists(path)) return [];
            text = File.ReadAllText(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
        return text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Select(KnowledgeJson.Object).OfType<JsonObject>().ToList();
    }

    internal static void WriteJsonl(IEnumerable<JsonObject> records, string path)
    {
        var text = new StringBuilder();
        foreach (var r in records) text.Append(KnowledgeJson.Write(r)).Append('\n');
        KnowledgeJson.AtomicWrite(path, text.ToString());
    }
}

// MARK: - Retrieval (mirrors Periscope's packs/retrieval.py exactly: same words, scores and block)

/// <summary>BM25 over a pack's facts (statement, subject, aliases and object together), plus a boost when the question names
/// a fact's subject or an alias as a run of words: 0.5 × the summed idf of the best such name. Identical to Periscope's
/// <c>FactIndex</c>, so a chat and Periscope's "retrieval" scorecard condition show a model the same facts.</summary>
public sealed class KnowledgeIndex
{
    private sealed record Doc(string Statement, string Source, Dictionary<string, int> Terms, int Length, List<List<string>> Names);

    private readonly List<Doc> _docs = [];
    private readonly Dictionary<string, double> _idf = new(StringComparer.Ordinal);
    private readonly double _avgLength;
    private const double K1 = 1.5, B = 0.75, Boost = 0.5;

    internal static readonly HashSet<string> Stopwords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "are", "as", "at", "be", "by", "can", "do", "does", "for", "from", "how", "i", "in", "is", "it", "its",
        "of", "on", "or", "s", "t", "that", "the", "this", "to", "was", "were", "what", "when", "where", "which", "who", "why",
        "will", "with", "you", "your",
    };

    /// <summary>NFKC, lowercase, runs of letters and digits ("_" and punctuation split words), stopwords dropped.</summary>
    public static List<string> Tokens(string text)
    {
        var normalized = text.IsNormalized(NormalizationForm.FormKC) ? text : text.Normalize(NormalizationForm.FormKC);
        var lowered = normalized.ToLowerInvariant();
        var output = new List<string>();
        var word = new StringBuilder();
        foreach (var rune in lowered.EnumerateRunes())
        {
            if (Rune.IsLetter(rune) || Rune.IsNumber(rune))
            {
                word.Append(rune.ToString());
                continue;
            }
            Flush();
        }
        Flush();
        return output;

        void Flush()
        {
            if (word.Length == 0) return;
            var token = word.ToString();
            word.Clear();
            if (!Stopwords.Contains(token)) output.Add(token);
        }
    }

    private static string Collapse(string s) => string.Join(" ", s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public KnowledgeIndex(IEnumerable<JsonObject> facts)
    {
        var df = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var f in facts)
        {
            var statement = KnowledgeJson.Str(f, "statement");
            var aliases = KnowledgeJson.Strings(f["aliases"])
                          ?? (KnowledgeJson.StrOrNull(f, "aliases") is { } one ? [one] : []);
            var subject = KnowledgeJson.Str(f, "subject");
            var text = string.Join(" ", new[] { statement, subject }.Concat(aliases).Append(KnowledgeJson.Str(f, "object")).Where(s => s.Length > 0));
            var tokens = Tokens(text);
            var tf = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var t in tokens) tf[t] = tf.GetValueOrDefault(t) + 1;
            foreach (var t in tokens.Distinct(StringComparer.Ordinal)) df[t] = df.GetValueOrDefault(t) + 1;
            var names = new[] { subject }.Concat(aliases).Where(n => n.Trim().Length > 0).Select(Tokens).Where(n => n.Count > 0).ToList();
            _docs.Add(new Doc(Collapse(statement), Cite(f["source"] as JsonObject), tf, tokens.Count, names));
        }
        double n = _docs.Count;
        foreach (var (term, count) in df) _idf[term] = Math.Log(1 + (n - count + 0.5) / (count + 0.5));
        _avgLength = _docs.Count == 0 ? 0 : (double)_docs.Sum(d => d.Length) / n;
    }

    /// <summary>"[ref p.12]", "[ref]" or "" — where a fact came from (page 0 counts as a page).</summary>
    internal static string Cite(JsonObject? source)
    {
        if (source is null) return "";
        var reference = source.TryGetPropertyValue("ref", out var refNode) ? Collapse(KnowledgeJson.Describe(refNode)) : "";
        if (reference.Length == 0) return "";
        if (source.TryGetPropertyValue("page", out var page) && page is not null)
        {
            var p = KnowledgeJson.Describe(page).Trim();
            if (p.Length > 0) return $"[{reference} p.{p}]";
        }
        return $"[{reference}]";
    }

    private static bool ContainsRun(List<string> haystack, List<string> needle)
    {
        if (needle.Count == 0 || needle.Count > haystack.Count) return false;
        for (var start = 0; start <= haystack.Count - needle.Count; start++)
        {
            var match = true;
            for (var i = 0; i < needle.Count && match; i++) match = haystack[start + i] == needle[i];
            if (match) return true;
        }
        return false;
    }

    private double Score(List<string> q, Doc d)
    {
        var norm = K1 * (1 - B + B * (_avgLength > 0 ? d.Length / _avgLength : 0));
        var s = 0.0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in q)
        {
            if (!seen.Add(t)) continue;
            if (!d.Terms.TryGetValue(t, out var tf) || tf <= 0) continue;
            s += _idf.GetValueOrDefault(t) * tf * (K1 + 1) / (tf + norm);
        }
        if (Boost > 0 && s > 0)
        {
            var best = 0.0;
            foreach (var name in d.Names)
            {
                if (!ContainsRun(q, name)) continue;
                var sum = 0.0;
                foreach (var word in name) sum += _idf.GetValueOrDefault(word);
                best = Math.Max(best, sum);
            }
            s += Boost * best;
        }
        return s;
    }

    public sealed record Hit(double Score, string Statement, string Source);

    /// <summary>The best-matching facts: (score, statement, citation), best first; ties keep the facts' order.</summary>
    public List<Hit> Search(string query, int k = 5, double minScore = 0.0)
    {
        var q = Tokens(query);
        if (k <= 0 || q.Count == 0 || _docs.Count == 0) return [];
        var scored = new List<(double Score, int Index)>();
        for (var i = 0; i < _docs.Count; i++)
        {
            var s = Score(q, _docs[i]);
            if (s > minScore) scored.Add((s, i));
        }
        scored.Sort((a, b) => a.Score != b.Score ? b.Score.CompareTo(a.Score) : a.Index.CompareTo(b.Index));
        return scored.Take(k).Select(h => new Hit(h.Score, _docs[h.Index].Statement, _docs[h.Index].Source)).ToList();
    }

    /// <summary>The block put in front of a question — exactly Periscope's <c>facts_block</c>: "Known facts (pack &lt;name&gt;):"
    /// (or "Known facts:" with no name), then "- &lt;statement&gt; [&lt;ref&gt; p.&lt;page&gt;]" per fact, best first, joined with
    /// "\n", no trailing newline; "" when nothing matches.</summary>
    public string FactsBlock(string query, int k = 6, string? packName = null)
    {
        // Facts with an empty statement are passed over and the next best takes their place (Periscope's top_facts).
        var hits = Search(query, _docs.Count).Where(h => h.Statement.Length > 0).Take(k).ToList();
        if (hits.Count == 0) return "";
        var name = Collapse(packName ?? "");
        var header = name.Length == 0 ? "Known facts:" : $"Known facts (pack {name}):";
        return string.Join("\n", new[] { header }.Concat(hits.Select(h => "- " + h.Statement + (h.Source.Length == 0 ? "" : " " + h.Source))));
    }
}
