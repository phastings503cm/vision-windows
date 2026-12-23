using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

namespace Vision.Core;

// MARK: - The periscope tool
//
// Calls the local Periscope engine's HTTP API for the chat's model: test the user's private models against a knowledge pack,
// build tests, train and apply strands, build variants, run Godot as the judge, train a LoRA elsewhere. Every check in
// PeriscopeEngine runs first: keys never pass through it, data that would leave this PC (book pages for a hosted reader, book
// text to a hosted model, a cloud training upload) asks the user, a cloud upload is checked against Periscope's own plan and
// its question quotes that plan, deleting what a paid run made asks, and so does anything that changes a model's weights.
// Vision for macOS's PeriscopeTool, with Windows' paths.

public sealed class PeriscopeTool : IToolExecutor
{
    public const string ToolName = "periscope";

    /// <summary>Sends one request to the engine (port, method, path, JSON body) and returns its status and bytes. The real one
    /// is <see cref="Http"/>; tests pass a stand-in engine.</summary>
    public delegate Task<(int Status, byte[] Data)> Transport(int port, string method, string path, byte[]? body, CancellationToken cancellationToken);

    private readonly Func<PeriscopeEngine.Info?> _discover;
    private readonly Transport _transport;

    /// <summary>How long a job is polled between looks while the tool waits for it (two seconds).</summary>
    internal TimeSpan JobPoll { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>The longest a call may wait for its job (the <c>wait</c> argument), in seconds.</summary>
    public const int MaxWait = 900;

    /// <summary>The seconds a call asked to wait for its job, within 0–<see cref="MaxWait"/>.</summary>
    internal static int WaitSeconds(JsonObject args) => Math.Min(MaxWait, Math.Max(0, KnowledgeJson.Int(args, "wait") ?? 0));

    /// <summary>The engine's time limit for a periscope call: the usual one, with the time the call asked to wait for its job on
    /// top, so a long wait (up to 15 minutes) isn't cut off at the usual five while the job is still running. Other tools keep
    /// <paramref name="timeout"/>.</summary>
    public static TimeSpan Watchdog(string toolName, string arguments, TimeSpan timeout)
    {
        if (toolName != ToolName || timeout == Timeout.InfiniteTimeSpan) return timeout;
        return timeout + TimeSpan.FromSeconds(WaitSeconds(JsonArgs.Object(arguments)));
    }

    public PeriscopeTool(Func<PeriscopeEngine.Info?>? discover = null, Transport? transport = null)
    {
        _discover = discover ?? (() => PeriscopeEngine.Discover());
        _transport = transport ?? Http;
    }

    public string Name => ToolName;

    public static readonly ToolSpec Specification = new(ToolName,
        """
        Drive Periscope, the user's local tool for opening up their private models (GGUF): test them against a knowledge pack, build tests, train and apply strands (small weight changes), freeze parts, edit weights and export a new model. Calls go to the Periscope engine on this PC (http://127.0.0.1, found automatically). Useful calls:
        GET /status · GET /models · POST /load {name|path} · GET /structure
        GET /packs · GET /packs/{pack} · GET /packs/{pack}/facts?status=proposed · POST /packs/{pack}/facts/confirm {ids}
        POST /packs/{pack}/tests {} (job: builds held-out test questions with the teacher) · POST /packs/{pack}/score {target_url, model, conditions:["closed","retrieval"]} (job) · GET /packs/{pack}/scorecards
        POST /packs/{pack}/compile {steps} (job: trains the pack into the loaded model, then scores base vs compiled; the result has a verdict) · POST /packs/{pack}/promote {name} (job: merges it into the weights and exports a new GGUF to Ollama — only when the verdict says it helped)
        POST /packs/{pack}/import/pdf {paths:[…]} (job) · POST /packs/{pack}/import/capture {path} · GET /v1/models (the loaded model, and <model>@compiled while a strand is live)
        GET /teacher · POST /teacher {base_url, model}
        GET /strands · POST /strands/build {name, captures:[paths], sources:[ids], steps} (job) · POST /strands/{id}/try {prompt} · POST /strands/{id}/apply {mode:"live"|"off"|"merge"}
        POST /trace {prompt} · POST /project {frozen:{"L12.H3":"zero"}} (freeze parts) · POST /export {name} (writes a GGUF and registers it with Ollama)
        GET /fingerprint?path=… · GET /jobs/{id}
        Variants (the user's own version of a model file, rebuilt from packs): POST /variants/inspect {model_path} (can it be trained here: into the weights, as an adapter next to a large model, or retrieval only, and why) · POST /variants/plan {model_path, packs:[…]} · POST /variants/explain {plan} · POST /variants/build {name, model_path, packs, register} (job) · GET /variants · GET /variants/{slug} · POST /variants/{slug}/rebuild {model_path} (job: a newer base model)
        Godot as the judge: GET /godot · POST /godot/install (job) · GET /godot/tasks · POST /godot/check {code} · POST /packs/{pack}/godot/verify (job) · POST /packs/{pack}/godot/loop {task, n, generator:{base_url, model}} (job) · POST /packs/seed/godot-docs {version:"4.8-stable"} (job)
        More Godot knowledge (all jobs): POST /packs/seed/godot-manual {version, pages} (the manual's best practices) · POST /packs/seed/godot-demos {version, demos:"curated"|"all"|[names], pack} (the official demo projects) · POST /packs/seed/game-feel {confirm, with_references} ("Game feel & 3Cs") · POST /packs/{pack}/godot/references {tasks} (the suite's reference answers as confirmed behaviours) · POST /packs/{pack}/lint {write} (job: lints every script in a pack and records the findings in it unless write:false) · GET /packs/game-feel/checklist?topic=camera&format=text (a game-feel review checklist). Code checks: POST /godot/check {code, strict:"typed"|"all"} (adds Godot's warnings) · POST /godot/lint {code} (findings: line, rule, severity, message, hint)
        Godot benchmark (how good is a model at Godot, and does context fix it?): POST /godot/bench {target_url, model, tasks, n, conditions:["closed","rules","retrieval","rules+retrieval"], packs, thinking} (job: a godot-bench/1 report) · GET /godot/bench (past reports) · GET /godot/bench/{id} · GET /godot/bench/compare?a=ID&b=ID · POST /godot/run {task, code} (one task's checks on a script)
        Books the user owns: POST /packs/{pack}/import/book {paths:[…]} (job; EPUB, PDF or page photos; DRM-protected books are refused; read by a local model unless allow_hosted:true, which only the user can agree to)
        Private LoRA (training on other machines, when inspect or the plan says this PC can't or would take too long: Qwen4 on the user's Spark on the GGUF they serve, route gguf; GLM-5.3-Flash on rented GPUs; benchmark first): POST /packs/training-export {packs, out, prefs} (job) · POST /lora/recipe {model:"qwen4"|"glm"|"auto", packs, out, base_gguf, base_hf, route} (job: a recipe folder to copy to the trainer) · GET /lora/recipes · GET /lora/recipes/{slug} · POST /lora/eval {url, model, adapter_url, adapter_model | toggle_lora:true, packs, recipe, godot, n} (job: base vs adapter, keep or not; one model at a time: save_base_report:true, then against_report:"latest"). Converting, fusing, merging and EXL3 run on the Spark (CLI only). allow_hosted in any call (true, or "true", "yes", 1: Periscope takes them all) sends text from the user's books to a model outside their machines: only they can agree. Outside full access Vision asks them; under full access nobody is asked, so get their yes in this chat first
        Cloud training (uploads the recipe's data to a provider): GET /lora/cloud/providers · GET /lora/cloud/providers/{name}?check=true (does the key work) · POST /lora/cloud/plan {recipe, provider, options} (uploads nothing; show its consent.text word for word) · POST /lora/cloud/submit {recipe, provider, options, consent} (the same options, and the plan's consent block unchanged except uploads_ok and private_data_ok. Vision plans again itself and shows the user Periscope's own consent.text; a consent without the plan's binding, or with other text, is refused. Outside full access the user is asked here, and again for book text; under full access nobody is asked, so get their yes in this chat first) · GET /lora/cloud/jobs · GET /lora/cloud/jobs/{id}?logs=200 · POST /lora/cloud/jobs/{id}/fetch (job; next_steps) · POST /lora/cloud/jobs/{id}/cancel · POST /lora/cloud/jobs/{id}/forget {delete_adapter, forget_model, forget_job} (deletes the uploads; those switches also delete what the paid run made, so fetch first: the user is asked). Keys never go through this tool: /lora/cloud/login is refused; the user saves them in Periscope
        Jobs return {id, done:false}: pass wait (seconds) to wait for them here, or poll GET /jobs/{id}. The model-workshop skill walks through all of this.
        """,
        """{"type":"object","properties":{"method":{"type":"string","enum":["GET","POST"]},"path":{"type":"string","description":"e.g. /packs or /packs/godot-4/score"},"body":{"type":"object","description":"JSON body for POST."},"wait":{"type":"integer","description":"Seconds to wait for a job to finish (max 900)."}},"required":["method","path"]}""");

    public ToolSpec Spec => Specification;

    /// <summary>What the tool says when no engine announces itself.</summary>
    public const string NotRunning =
        "Error: Periscope isn't running. Open the Periscope app (or run `python -m periscope` in its engine folder); it announces itself in %USERPROFILE%\\.periscope\\engine.json.";

    private static string NewId() => $"periscope-{Guid.NewGuid()}";

    public async Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken) =>
        new(await RunAsync(arguments, context.RequestPermission, cancellationToken).ConfigureAwait(false));

    internal async Task<string> RunAsync(string arguments, PermissionGate ask, CancellationToken cancellationToken)
    {
        var dict = JsonArgs.Object(arguments);
        // One question to the user. A call given up on while they thought (Stop, or the time limit) asks nothing more and
        // sends nothing: its answer can't reach the model any more.
        async Task<bool> Ask(string question)
        {
            var yes = await ask(NewId(), ToolName, question).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return yes;
        }
        var method = (KnowledgeJson.StrOrNull(dict, "method") ?? "GET").ToUpperInvariant();
        var path = KnowledgeJson.StrOrNull(dict, "path") ?? "";
        if (method is not ("GET" or "POST")) return "Error: method is GET or POST.";
        if (!path.StartsWith('/') || path.Contains("://", StringComparison.Ordinal) || path.Contains("..", StringComparison.Ordinal))
            return "Error: path must start with / (e.g. /packs).";
        var body = dict["body"] is JsonObject given ? (JsonObject)given.DeepClone() : null;
        // Keys are the user's to type into Periscope; refused whether or not Periscope is running.
        if (PeriscopeEngine.HandlesSecrets(method, path, body) is { } why)
        {
            return $"Error: refused: {why}. API keys, tokens and passwords never go through this tool. "
                   + "Ask the user to add the key in Periscope themselves (the Workshop: Private LoRA, Train in the cloud, "
                   + "Add key…; or in a terminal, from Periscope's engine folder: `python -m periscope.packs lora cloud login PROVIDER`), "
                   + "then carry on with POST /lora/cloud/plan.";
        }
        if (_discover() is not { } engine) return NotRunning;
        var route = PeriscopeEngine.RoutePath(path);
        if (method == "POST" && route == "/lora/cloud/submit" && PeriscopeEngine.CloudProvider(body).Length == 0)
        {
            return "Error: name the provider in the body (\"provider\": \"hf-jobs\", \"together\", \"fireworks\" or \"ssh\"), "
                   + "the same one you planned with; consent covers one provider only.";
        }
        if (method == "POST" && route == "/lora/cloud/submit")
        {
            // The user agrees to Periscope's plan, not to the model's account of it: plan the same upload here (it uploads
            // nothing), check the consent against that plan, quote that plan's sentence, and send it as the consent's text, so
            // what Periscope records as agreed to is what the user was shown.
            JsonObject plan;
            try
            {
                var answer = await CallAsync(engine.Port, "POST", "/lora/cloud/plan", PeriscopeEngine.CloudPlanBody(body), cancellationToken).ConfigureAwait(false);
                if (answer.Status >= 400 || answer.Json is not JsonObject json)
                {
                    return "Error: nothing was sent. Periscope couldn't plan this upload (POST /lora/cloud/plan "
                           + "with the same recipe, provider and options), so there is nothing to show the user. "
                           + $"Its answer: {Render(answer, 4_000)}";
                }
                plan = json;
            }
            catch (Exception error) when (error is HttpRequestException or IOException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                return $"Error: nothing was sent. Periscope didn't answer the plan for this upload ({error.Message}).";
            }
            if (PeriscopeEngine.CloudConsentProblem(body ?? [], plan) is { } problem) return problem;
            var leaving = PeriscopeEngine.CloudSubmission(body, plan);
            if (!await Ask(leaving.Question)) return leaving.Declined;
            var bookText = false;
            if (leaving.BookTextQuestion is { } second)
            {
                bookText = await Ask(second);
                if (!bookText) return leaving.BookTextDeclined ?? leaving.Declined;
            }
            body ??= [];
            body["consent"] = PeriscopeEngine.AgreedConsent(body, plan, bookText);
        }
        else if (PeriscopeEngine.SendsDataOffMachine(method, path, body) is { } leaving)
        {
            if (!await Ask(leaving.Question)) return leaving.Declined;
            if (leaving.BookTextQuestion is { } second && !await Ask(second))
                return leaving.BookTextDeclined ?? leaving.Declined;
        }
        if (PeriscopeEngine.DeletesCloudResults(method, path, body) is { } deleting
            && !await Ask(deleting.Question))
            return deleting.Declined;
        if (PeriscopeEngine.ChangesWeights(method, route, body)
            && !await Ask($"Periscope: {method} {path} — this changes a model's weights or writes a new model file."))
            return "Error: the user declined. Don't retry; ask what they'd like instead.";
        try
        {
            var result = await CallAsync(engine.Port, method, path, body, cancellationToken).ConfigureAwait(false);
            // A job: wait for it when asked.
            var wait = WaitSeconds(dict);
            if (wait > 0 && result.Json is JsonObject job && KnowledgeJson.StrOrNull(job, "id") is { } id && KnowledgeJson.Bool(job, "done") == false)
            {
                var deadline = DateTime.UtcNow.AddSeconds(wait);
                while (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(JobPoll, cancellationToken).ConfigureAwait(false);
                    result = await CallAsync(engine.Port, "GET", $"/jobs/{id}", null, cancellationToken).ConfigureAwait(false);
                    if (result.Json is JsonObject polled && KnowledgeJson.Bool(polled, "done") == true) break;
                }
            }
            return Render(result, 12_000);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return $"Error: Periscope didn't answer ({error.Message}).";
        }
    }

    internal sealed record Response(int Status, JsonNode? Json, string Text);

    private async Task<Response> CallAsync(int port, string method, string path, JsonObject? body, CancellationToken cancellationToken)
    {
        var json = method == "POST" ? Encoding.UTF8.GetBytes((body ?? []).ToJsonString()) : null;
        var (status, data) = await _transport(port, method, path, json, cancellationToken).ConfigureAwait(false);
        var text = Encoding.UTF8.GetString(data);
        JsonNode? parsed = null;
        try
        {
            // Like JSONSerialization without fragments: an object or a list, or nothing.
            parsed = JsonNode.Parse(text) is { } node and (JsonObject or JsonArray) ? node : null;
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or ArgumentException or InvalidOperationException)
        {
            parsed = null;
        }
        return new Response(status, parsed, text);
    }

    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(600) };

    /// <summary>The engine over HTTP on this machine.</summary>
    public static readonly Transport Http = async (port, method, path, body, cancellationToken) =>
    {
        using var request = new HttpRequestMessage(method == "POST" ? HttpMethod.Post : HttpMethod.Get, $"http://127.0.0.1:{port}{path}");
        if (method == "POST")
        {
            request.Content = new ByteArrayContent(body ?? "{}"u8.ToArray());
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        }
        using var response = await Client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var data = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        return ((int)response.StatusCode, data);
    };

    internal static string Render(Response r, int limit)
    {
        var text = r.Json is { } json ? KnowledgeJson.Write(json, indented: true) : r.Text;
        if (text.Length > limit) text = TextUtil.Prefix(text, limit) + $"\n… [{text.Length - limit} more characters]";
        return r.Status >= 400 ? $"Error (HTTP {r.Status}): {text}" : text;
    }
}
