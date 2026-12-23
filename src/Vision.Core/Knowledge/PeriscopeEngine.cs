using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace Vision.Core;

// MARK: - Periscope: where its engine listens, and what a call to it asks first
//
// Periscope (github.com/gnubyte/periscope) is a separate program the user runs: its Python engine serves an HTTP API on
// 127.0.0.1 and announces itself in %USERPROFILE%\.periscope\engine.json (Path.home() / ".periscope", as on a Mac). The
// periscope tool finds it there and checks each call before it goes: changing a model's weights, sending the user's data off
// this PC, deleting what a paid cloud run made, or handing over a credential. Vision for macOS's PeriscopeEngine, with the
// same questions word for word.

public static class PeriscopeEngine
{
    public sealed record Info(int Port, int Pid, string? DataDir);

    /// <summary>Points the discovery file elsewhere (tests; a second Periscope).</summary>
    public const string DiscoveryVariable = "PERISCOPE_DISCOVERY";

    /// <summary>%USERPROFILE%\.periscope\engine.json, or the file PERISCOPE_DISCOVERY names.</summary>
    public static string DiscoveryFile(IReadOnlyDictionary<string, string?>? environment = null)
    {
        var custom = environment is not null ? environment.GetValueOrDefault(DiscoveryVariable) : Environment.GetEnvironmentVariable(DiscoveryVariable);
        if (!string.IsNullOrEmpty(custom)) return KnowledgePacks.ExpandPath(custom);
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".periscope", "engine.json");
    }

    /// <summary>The engine's port, when the file is there and its process is alive.</summary>
    public static Info? Discover(string? file = null)
    {
        var path = file ?? DiscoveryFile();
        JsonObject? obj;
        try
        {
            if (!File.Exists(path)) return null;
            obj = KnowledgeJson.Object(File.ReadAllText(path));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        if (KnowledgeJson.Int(obj, "port") is not { } port || port <= 0 || port >= 65536) return null;
        var pid = KnowledgeJson.Int(obj, "pid") ?? 0;
        if (pid > 0 && !ProcessAlive(pid)) return null; // a stale file from a stopped engine
        return new Info(port, pid, KnowledgeJson.StrOrNull(obj, "data_dir"));
    }

    /// <summary>Whether a process with this id runs (one of another account's counts: it is there, just not ours).</summary>
    internal static bool ProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            try
            {
                return !process.HasExited;
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
            {
                return true; // there, but we may not look at it
            }
        }
        catch (ArgumentException)
        {
            return false; // no such process
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Calls that change a model's weights or write a model: they ask first outside full access.</summary>
    internal static bool ChangesWeights(string method, string path, JsonObject? body)
    {
        if (method != "POST") return false;
        if (path is "/edits" or "/export" or "/transplant/build") return true;
        if (path.StartsWith("/packs/", StringComparison.Ordinal) && path.EndsWith("/promote", StringComparison.Ordinal)) return true;
        if (path.StartsWith("/strands/", StringComparison.Ordinal) && path.EndsWith("/apply", StringComparison.Ordinal))
            return KnowledgeJson.StrOrNull(body, "mode") == "merge";
        // A variant build trains, merges and writes a new GGUF; a rebuild does it on a new base model.
        if (path == "/variants/build") return true;
        if (path.StartsWith("/variants/", StringComparison.Ordinal) && path.EndsWith("/rebuild", StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>A yes/no field of a request body, read on the safe side of how Periscope reads it. Periscope's <c>_flag</c> takes
    /// true, 1, "true", "yes", "on" and "1" as yes (models often send scalars as text), so a check that only saw a JSON true
    /// would let <c>"allow_hosted": "true"</c> through without a question. Here anything that isn't plainly no counts as yes:
    /// only false, 0, "false", "no", "off", "0" (any case, spaces trimmed), null (Periscope reads it as left out) and a missing
    /// key are no.</summary>
    internal static bool SaysYes(JsonNode? value)
    {
        switch (value)
        {
            case null:
                return false;
            case JsonValue v when v.TryGetValue<string>(out var text):
                return text.Trim().ToLowerInvariant() is not ("false" or "no" or "off" or "0");
            case JsonValue v when v.GetValueKind() is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False:
                return v.GetValue<bool>();
            case JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.Number:
                return !double.TryParse(v.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number)
                       || number != 0;
            case JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.Null:
                return false;
            default:
                return true; // a list or an object: not a plain no
        }
    }

    private static JsonNode? Field(JsonObject? body, string key) => body is not null && body.TryGetPropertyValue(key, out var node) ? node : null;

    /// <summary>Book pages leaving this machine: an import that lets a hosted (non-local) reader see them.</summary>
    internal static bool SendsBookPagesOut(string method, string path, JsonObject? body)
    {
        if (method != "POST" || !path.StartsWith("/packs/", StringComparison.Ordinal) || !path.EndsWith("/import/book", StringComparison.Ordinal))
            return false;
        return SaysYes(Field(body, "allow_hosted"));
    }

    /// <summary>The path as the engine routes it: query dropped, percent-escapes decoded (the engine's router matches the decoded
    /// path), empty segments and a trailing slash removed (the engine redirects "/x/" to "/x"). Every check here runs on this
    /// form, so "/lora/cloud/submit/" or "/lora/cloud/%73ubmit" can't slip past the question. On Windows the request goes out
    /// through System.Uri, which turns "\" into "/" and drops "." and ".." segments (written plainly or as %2E) before Periscope
    /// sees the path: "/lora/cloud/./submit" and "/lora/cloud\submit" arrive as "/lora/cloud/submit", so they are read as it.</summary>
    internal static string RoutePath(string path)
    {
        var p = path;
        var cut = p.IndexOfAny(['?', '#']);
        if (cut >= 0) p = p[..cut];
        var url = "http://127.0.0.1" + (p.StartsWith('/') ? "" : "/") + p;
        p = Uri.TryCreate(url, UriKind.Absolute, out var sent) ? sent.AbsolutePath : p.Replace('\\', '/');
        try
        {
            p = Uri.UnescapeDataString(p);
        }
        catch (UriFormatException)
        {
            // Kept as it is.
        }
        return "/" + string.Join("/", p.Split('/', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>The user's data leaving this machine through one call, and what to ask before it goes.</summary>
    internal sealed record DataLeaving
    {
        /// <summary>Who receives it: "Together AI", "the machine at gpu.example.com (over SSH)", "a hosted reader model".</summary>
        public required string Destination { get; init; }
        /// <summary>The question put to the user.</summary>
        public required string Question { get; init; }
        /// <summary>What the tool answers when the user says no.</summary>
        public required string Declined { get; init; }
        /// <summary>Cloud training only: a second, separate question when the call also agrees to send text from books the user
        /// owns (consent.private_data_ok), as Periscope's CLI wants --allow-private-data on top of the upload yes.</summary>
        public string? BookTextQuestion { get; init; }
        public string? BookTextDeclined { get; init; }
    }

    /// <summary>Calls that send the user's data to someone else: book pages read by a hosted (non-local) reader; text from books
    /// the user owns going to a model outside their machines through any other call that says allow_hosted (a score, a
    /// benchmark, a LoRA eval: for a pack built from books, Periscope answers 403 to those against a model outside the user's
    /// machines unless allow_hosted is set); and a LoRA recipe's training data uploaded to a cloud training provider (POST
    /// /lora/cloud/submit, which the tool also checks against Periscope's own plan before asking: see
    /// <see cref="CloudConsentProblem"/>). allow_hosted counts as set the way Periscope reads it, text included
    /// (<see cref="SaysYes"/>). Null when nothing leaves. Periscope enforces its own consent too; this question is the user's
    /// yes, so the model can't give it for them. Outside full access, that is: under full access every question is answered
    /// yes without reaching the user, so there the chat is the only place they say yes, and the tool's description says so.</summary>
    internal static DataLeaving? SendsDataOffMachine(string method, string path, JsonObject? body)
    {
        var route = RoutePath(path);
        if (SendsBookPagesOut(method, route, body))
        {
            return new DataLeaving
            {
                Destination = "a hosted reader model",
                Question = $"Periscope: {route} — pages of your book will be sent to a hosted (non-local) reader model.",
                Declined = "Error: the user declined sending book pages to a hosted reader. Import with the local reader (leave allow_hosted out) instead.",
            };
        }
        if (method == "POST" && route == "/lora/cloud/submit") return CloudSubmission(body);
        if (method == "POST" && SaysYes(Field(body, "allow_hosted")))
        {
            var hosts = UrlHosts(body ?? []);
            var named = hosts.Count == 0 ? "" : $" (this call names {string.Join(", ", hosts)})";
            return new DataLeaving
            {
                Destination = hosts.Count == 0 ? "a hosted model" : string.Join(", ", hosts),
                Question = $"Periscope: POST {route} — allow_hosted: text from books you own (facts, test "
                           + $"questions) may go to a model outside your machines{named}.",
                Declined = "Error: the user declined sending text from their books to a hosted model. Leave "
                           + "allow_hosted out: use a model on their own machines, or leave the book packs out.",
            };
        }
        return null;
    }

    /// <summary>What a cloud submission (POST /lora/cloud/submit) sends, to whom, and the questions to ask. <paramref name="plan"/>
    /// is Periscope's own answer to POST /lora/cloud/plan for the same recipe, provider and options, which the tool asks for
    /// itself before asking the user: the question quotes that plan's consent text, never the text in the model's request
    /// (Periscope doesn't check that text, and it records it as what the user agreed to), and the second question is asked
    /// when that plan says the data holds text from books the user owns, naming the books. Without a plan the question names
    /// the destination only, and the book question follows the request's private_data_ok.</summary>
    internal static DataLeaving CloudSubmission(JsonObject? body, JsonObject? plan = null)
    {
        var provider = CloudProvider(body);
        var destination = CloudDestination(provider, body);
        var consent = Field(body, "consent") as JsonObject ?? [];
        var planned = Field(plan, "consent") as JsonObject;
        var question = new StringBuilder("Periscope: POST /lora/cloud/submit — uploads your training data");
        if (KnowledgeJson.StrOrNull(body, "recipe") is { Length: > 0 } recipe) question.Append($" (recipe {recipe})");
        question.Append($" to {destination}, a third party, to train a LoRA there.");
        if (KnowledgeJson.StrOrNull(planned, "text") is { Length: > 0 } said)
        {
            const int limit = 1500;
            var shown = said.Length > limit
                ? TextUtil.Prefix(said, limit) + $" … ({said.Length - limit} more characters: the whole sentence is in the plan)"
                : said;
            question.Append($" Periscope's plan says: “{shown}”");
        }
        else
        {
            question.Append(" It stays there until you run forget.");
        }
        var books = planned is not null ? SaysYes(Field(planned, "private_data")) : SaysYes(Field(consent, "private_data_ok"));
        string? bookQuestion = null, bookDeclined = null;
        if (books)
        {
            var titles = (Field(planned, "private_books") as JsonArray ?? [])
                .Select(t => t is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>().Where(s => s.Length > 0).ToList();
            var which = titles.Count == 0 ? "" : $": {string.Join("; ", titles)}";
            bookQuestion = "Periscope: POST /lora/cloud/submit — the training data includes text from books "
                           + $"you own (personal copies, for your private use){which}. Send that text to {destination} too? This "
                           + "is a second, separate yes.";
            bookDeclined = "Error: the user agreed to the upload but not to sending text from books they own "
                           + $"to {destination}. Nothing was sent. Don't set consent.private_data_ok; offer a recipe made without "
                           + "the book packs, or training on their own machines.";
        }
        return new DataLeaving
        {
            Destination = destination,
            Question = question.ToString(),
            Declined = $"Error: the user declined uploading their training data to {destination}. Don't retry and "
                       + "don't send it another way; ask what they'd like instead (training on their own machines uploads nothing).",
            BookTextQuestion = bookQuestion,
            BookTextDeclined = bookDeclined,
        };
    }

    /// <summary>The body for POST /lora/cloud/plan that matches a submission: its recipe, provider and options, which are all
    /// Periscope's plan reads.</summary>
    internal static JsonObject CloudPlanBody(JsonObject? body)
    {
        var plan = new JsonObject();
        foreach (var key in new[] { "recipe", "provider", "options" })
            if (body is not null && body.TryGetPropertyValue(key, out var value)) plan[key] = value?.DeepClone();
        return plan;
    }

    /// <summary>Why a cloud submission can't go ahead as sent, checked against Periscope's own plan for it, or null when it can.
    /// When this answers, nothing is asked and nothing is sent. The consent must be the plan's consent block: it names this
    /// provider, carries the plan's <c>binding</c> (the exact files, where they go, the settings and the endpoint, which
    /// Periscope checks again at submit), its text (if any) is the plan's sentence, and it says uploads_ok, plus
    /// private_data_ok when the plan says the data holds text from books the user owns. A bare consent ({provider, uploads_ok},
    /// which Periscope takes from its command line) is refused here: through this tool the user agrees to a plan they were
    /// shown.</summary>
    internal static string? CloudConsentProblem(JsonObject body, JsonObject plan)
    {
        var provider = CloudProvider(body);
        var destination = CloudDestination(provider, body);
        var planned = Field(plan, "consent") as JsonObject ?? [];
        var planText = KnowledgeJson.Str(planned, "text");
        var showPlan = planText.Length == 0 ? "" : $" Periscope's plan says: “{planText}”";
        if (!SaysYes(Field(plan, "supported")))
        {
            var why = KnowledgeJson.StrOrNull(plan, "why") is { } reason ? (reason.Length == 0 ? "" : $": {reason}") : "";
            return $"Error: nothing was sent. Periscope's plan says this recipe can't be trained at {destination}{why}.";
        }
        if (Field(body, "consent") is not JsonObject consent)
        {
            return "Error: nothing was sent. Send the plan's consent block back as consent: POST /lora/cloud/plan with "
                   + "the same recipe, provider and options, show the user its consent.text word for word, and once they "
                   + "say yes, send its consent block with uploads_ok: true." + showPlan;
        }
        if (Field(consent, "binding") is not JsonObject)
        {
            return "Error: nothing was sent. The consent isn't the plan's consent block: it has no binding (what ties it "
                   + "to the exact files, destination and settings the user was shown). POST /lora/cloud/plan with the same "
                   + "recipe, provider and options, show the user its consent.text word for word, and send its consent "
                   + "block back unchanged except uploads_ok and private_data_ok." + showPlan;
        }
        if (KnowledgeJson.StrOrNull(consent, "provider") is { } named && named != provider)
        {
            return $"Error: nothing was sent. The consent names “{named}”, not “{provider}”: consent is given to one "
                   + $"provider at a time. Plan with {provider} and send that plan's consent block.";
        }
        if (KnowledgeJson.StrOrNull(consent, "text") is { Length: > 0 } text && WithoutStamps(text) != WithoutStamps(planText))
        {
            return "Error: nothing was sent. The consent's text isn't the sentence in Periscope's plan. Show the user "
                   + "the plan's consent.text word for word and send its consent block back unchanged except uploads_ok "
                   + "and private_data_ok." + showPlan;
        }
        if (!SaysYes(Field(consent, "uploads_ok")))
        {
            return "Error: nothing was sent. consent.uploads_ok isn't true: set it only after the user said yes in "
                   + $"this chat to uploading to {destination}." + showPlan;
        }
        if (SaysYes(Field(planned, "private_data")) && !SaysYes(Field(consent, "private_data_ok")))
        {
            return "Error: nothing was sent. Periscope's plan says the training data holds text from books the user "
                   + $"owns. Sending it to {destination} needs consent.private_data_ok: true, a second, separate yes "
                   + "they give in this chat; otherwise offer a recipe made without the book packs, or training on "
                   + "their own machines." + showPlan;
        }
        return null;
    }

    /// <summary>The consent the tool sends once the user agreed: the request's consent block (its binding and file list, which
    /// Periscope checks against its own plan at submit) with the plan's sentence as its text, so the sentence Periscope records
    /// as agreed to is the one the user was shown, and the answers as plain true / false.</summary>
    internal static JsonObject AgreedConsent(JsonObject body, JsonObject plan, bool bookText)
    {
        // A copy taken before anything is written into it, so the body it came from is never changed underneath.
        var consent = Field(body, "consent") is JsonObject given ? (JsonObject)given.DeepClone() : [];
        if (KnowledgeJson.StrOrNull(Field(plan, "consent") as JsonObject, "text") is { Length: > 0 } text) consent["text"] = text;
        consent["provider"] = CloudProvider(body);
        consent["uploads_ok"] = true;
        consent["private_data_ok"] = bookText;
        return consent;
    }

    /// <summary>A consent sentence with its time stamps replaced by "&lt;time&gt;", for comparing the sentence the model was given
    /// with a fresh plan's: a provider that names each upload afresh (a Fireworks dataset name ends in the time, in base 36)
    /// gives every plan a new name. Periscope's own rule (cloud_train._is_stamp): a run of ASCII letters and digits that is a
    /// Unix time within 30 days of <paramref name="now"/>, written in base 36 (6 lower-case characters) or decimal (10
    /// digits).</summary>
    internal static string WithoutStamps(string text, DateTimeOffset? now = null)
    {
        var seconds = (double)(now ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds() / 1000;
        bool IsStamp(string token)
        {
            long? value = null;
            if (token.Length == 6 && token == token.ToLowerInvariant()) value = Base36(token);
            else if (token.Length == 10 && token.All(c => c is >= '0' and <= '9')) value = long.Parse(token, System.Globalization.CultureInfo.InvariantCulture);
            return value is { } v && Math.Abs(v - seconds) <= 30 * 86_400;
        }
        var output = new StringBuilder();
        var word = new StringBuilder();
        foreach (var ch in text)
        {
            if (char.IsAscii(ch) && char.IsLetterOrDigit(ch))
            {
                word.Append(ch);
                continue;
            }
            Flush();
            output.Append(ch);
        }
        Flush();
        return output.ToString();

        void Flush()
        {
            if (word.Length == 0) return;
            var token = word.ToString();
            output.Append(IsStamp(token) ? "<time>" : token);
            word.Clear();
        }
    }

    private static long? Base36(string token)
    {
        long value = 0;
        foreach (var c in token)
        {
            int digit = c switch
            {
                >= '0' and <= '9' => c - '0',
                >= 'a' and <= 'z' => c - 'a' + 10,
                _ => -1,
            };
            if (digit < 0) return null;
            value = value * 36 + digit;
        }
        return value;
    }

    /// <summary>The trained results a forget would delete at the provider, and what to ask first; null when it deletes only the
    /// uploaded data, which forget is for. POST /lora/cloud/jobs/{id}/forget with delete_adapter (hf-jobs: the adapter
    /// repository), forget_model (fireworks: the trained model) or forget_job (fireworks: the job) deletes what the paid run
    /// made, and before fetch that run is lost. An hf-jobs job forgotten with delete_adapter left out follows the choice it was
    /// submitted with (Periscope's forget route), so that asks too; delete_adapter: false keeps the repository and asks
    /// nothing.</summary>
    internal static (string Question, string Declined)? DeletesCloudResults(string method, string path, JsonObject? body)
    {
        var route = RoutePath(path);
        var parts = route.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (method != "POST" || parts.Length != 5 || parts[0] != "lora" || parts[1] != "cloud" || parts[2] != "jobs" || parts[4] != "forget")
            return null;
        var id = parts[3];
        var what = new List<string>();
        if (SaysYes(Field(body, "delete_adapter"))) what.Add("the adapter's repository (delete_adapter)");
        if (SaysYes(Field(body, "forget_model"))) what.Add("the trained model (forget_model)");
        if (SaysYes(Field(body, "forget_job"))) what.Add("the job itself (forget_job)");
        var fetch = $"POST /lora/cloud/jobs/{id}/fetch";
        const string declined = "Error: the user declined deleting the trained results at the provider. Nothing was deleted. Fetch "
                                + "the adapter first, or forget with delete_adapter, forget_model and forget_job set to false, which deletes "
                                + "only the uploaded data.";
        if (what.Count > 0)
        {
            return ($"Periscope: POST {route} — besides the uploaded data, this deletes at the provider what the paid "
                    + $"training run made: {string.Join(", ", what)}. This can't be undone: fetch the adapter first "
                    + $"({fetch}), or the run is lost.", declined);
        }
        var unset = Field(body, "delete_adapter") is null;
        if (!id.StartsWith("hf-jobs-", StringComparison.Ordinal) || !unset) return null;
        return ($"Periscope: POST {route} — deletes the uploaded data at Hugging Face, and, if this job was submitted "
                + "with delete_adapter, the trained adapter's repository too (send delete_adapter: false to keep it). If "
                + $"so, fetch the adapter first ({fetch}), or the paid run is lost: this can't be undone.", declined);
    }

    /// <summary>The hosts of the endpoints a body names (keys ending in "url", at the top level or one level down), for the
    /// question about book text going to a hosted model.</summary>
    internal static List<string> UrlHosts(JsonObject body)
    {
        var values = new List<string>();
        foreach (var (key, value) in body.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (key.ToLowerInvariant().EndsWith("url", StringComparison.Ordinal) && value is JsonValue v && v.TryGetValue<string>(out var text))
                values.Add(text);
            if (value is JsonObject inner)
            {
                foreach (var (k, innerValue) in inner.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    if (k.ToLowerInvariant().EndsWith("url", StringComparison.Ordinal) && innerValue is JsonValue iv && iv.TryGetValue<string>(out var t))
                        values.Add(t);
                }
            }
        }
        var hosts = new List<string>();
        foreach (var text in values.Where(t => t.Length > 0))
        {
            var host = Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.Host : text;
            if (!hosts.Contains(host)) hosts.Add(host);
        }
        return hosts;
    }

    /// <summary>The provider a cloud submission names ("" when it names none).</summary>
    internal static string CloudProvider(JsonObject? body) => KnowledgeJson.Str(body, "provider").Trim();

    /// <summary>Who a cloud submission sends the data to, in the user's words.</summary>
    internal static string CloudDestination(string provider, JsonObject? body)
    {
        switch (provider)
        {
            case "hf-jobs": return "Hugging Face (Hugging Face Jobs)";
            case "together": return "Together AI";
            case "fireworks": return "Fireworks AI";
            case "ssh":
            {
                // The box is named in options (the CLI's --host), or in the provider settings.
                var host = new[] { "options", "provider_cfg", "provider_options" }
                    .Select(k => Field(body, k) as JsonObject).OfType<JsonObject>()
                    .Select(o => KnowledgeJson.StrOrNull(o, "host")).FirstOrDefault(h => !string.IsNullOrEmpty(h))
                    ?? "a machine the call doesn't name";
                return $"the machine at {host} (over SSH; whoever runs it can read its disks)";
            }
            default: return $"the provider “{provider}”";
        }
    }

    /// <summary>Calls that carry credentials. The model never handles API keys, tokens or passwords: the user enters them in
    /// Periscope (<c>python -m periscope.packs lora cloud login PROVIDER</c>), so the tool refuses these outright: /lora/cloud/login
    /// (and anything under /lora/cloud named login or credentials), and any /lora/cloud body with a key named like a credential.
    /// Returns why, or null.</summary>
    internal static string? HandlesSecrets(string method, string path, JsonObject? body)
    {
        var parts = RoutePath(path).ToLowerInvariant().Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts[0] != "lora" || parts[1] != "cloud") return null;
        if (parts.Contains("login") || parts.Contains("credentials") || parts.Contains("logout"))
            return $"{RoutePath(path)} takes the user's API keys";
        if (body is not null && SecretKey(body) is { } key) return $"the body carries a credential (“{key}”)";
        return null;
    }

    /// <summary>The first object key, at any depth, named like a credential (<see cref="NamesCredential"/>).</summary>
    internal static string? SecretKey(JsonNode? value)
    {
        switch (value)
        {
            case JsonObject dict:
                foreach (var (key, inner) in dict.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    if (NamesCredential(key)) return key;
                    if (SecretKey(inner) is { } found) return found;
                }
                break;
            case JsonArray list:
                foreach (var inner in list)
                    if (SecretKey(inner) is { } found) return found;
                break;
        }
        return null;
    }

    /// <summary>Whether a key's name says it holds a credential, judged by its whole words (<see cref="NameWords"/>), not by what
    /// it contains: a word TOKEN, SECRET(S), PASSWORD(S), PASSWD, PASSPHRASE, CREDENTIAL(S), CREDS, APIKEY, AUTH or
    /// AUTHORIZATION; the words API KEY, ACCESS KEY or PRIVATE KEY in a row; or FIREWORKS_ACCOUNT_ID, which Periscope's Fireworks
    /// provider reads as a credential. So HF_TOKEN, TOGETHER_API_KEY, apiKey, client_secret and creds are credentials, and
    /// max_tokens, price_per_million_tokens (a Fireworks option) and max_context_length are not.</summary>
    internal static bool NamesCredential(string key)
    {
        var words = NameWords(key);
        string[] alone = ["TOKEN", "SECRET", "SECRETS", "PASSWORD", "PASSWORDS", "PASSWD", "PASSPHRASE", "CREDENTIAL", "CREDENTIALS",
                          "CREDS", "APIKEY", "AUTH", "AUTHORIZATION"];
        if (words.Any(alone.Contains)) return true;
        string[] pairs = ["API KEY", "ACCESS KEY", "PRIVATE KEY"];
        for (var i = 0; i + 1 < words.Count; i++)
            if (pairs.Contains(words[i] + " " + words[i + 1])) return true;
        return string.Join("_", words) == "FIREWORKS_ACCOUNT_ID";
    }

    /// <summary>A key's words, upper-cased: split at anything that isn't a letter or a digit, and at camelCase humps ("hfToken" →
    /// HF, TOKEN; "APIKey" → API, KEY; "price_per_million_tokens" → PRICE, PER, MILLION, TOKENS).</summary>
    internal static List<string> NameWords(string key)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        for (var i = 0; i < key.Length; i++)
        {
            var ch = key[i];
            if (!char.IsLetterOrDigit(ch))
            {
                if (word.Length > 0)
                {
                    words.Add(word.ToString());
                    word.Clear();
                }
                continue;
            }
            if (char.IsUpper(ch) && word.Length > 0)
            {
                var last = word[^1];
                var nextIsLower = i + 1 < key.Length && char.IsLower(key[i + 1]);
                if (char.IsLower(last) || char.IsDigit(last) || (char.IsUpper(last) && nextIsLower))
                {
                    words.Add(word.ToString());
                    word.Clear();
                }
            }
            word.Append(ch);
        }
        if (word.Length > 0) words.Add(word.ToString());
        return words.Select(w => w.ToUpperInvariant()).ToList();
    }
}
