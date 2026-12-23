using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vision.Core.Tests;

/// <summary>The builtin model-workshop skill (making private model variants with Periscope) and the periscope tool that drives
/// Periscope for it: the routes it knows, and every question it asks before a call changes weights, sends the user's data off
/// this PC, deletes what a paid run made, or would hand over a key. Ported from the workshop and periscope-tool parts of
/// WorkshopSkillsTests.swift (the Godot and game-feel skills are tested with those skills).</summary>
public sealed class WorkshopSkillsTests : IDisposable
{
    private readonly TempDirectory _temp = new("vision-workshop");

    public void Dispose() => _temp.Dispose();

    private string Installed()
    {
        var dir = new SkillLocations(_temp.Path, _temp.Path).BuiltinSkills;
        BuiltinSkills.Install(dir);
        return dir;
    }

    private static string Read(string dir, string relative) => File.ReadAllText(Path.Combine([dir, .. relative.Split('/')]));

    private static JsonObject Obj(string json) => (JsonObject)JsonNode.Parse(json)!;

    // MARK: - The skill

    [Fact]
    public void TheWorkshopSkillInstallsParsesAndIsFound()
    {
        var dir = Installed();
        var doc = SkillDocument.Parse(Read(dir, "model-workshop/SKILL.md"));
        Assert.Equal("model-workshop", doc["name"]);
        var description = doc["description"] ?? "";
        Assert.NotEmpty(description);
        Assert.True(description.Length <= 300, "the skill catalog shows 300 characters of the description");
        var found = SkillCatalog.LoadAll(null, new SkillLocations(_temp.Path, _temp.Path), SkillSources.None);
        var workshop = Assert.Single(found, s => s.Name == "model-workshop");
        Assert.Equal(SkillOrigin.Builtin, workshop.Origin);
        Assert.True(workshop.UserInvocable);
        Assert.True(workshop.ModelInvocable);
        Assert.Equal("[path to a .gguf model file] [what it should learn]", workshop.ArgumentHint);
        Assert.Contains("reference.md", workshop.Resources());
    }

    [Fact]
    public void TheWorkshopSkillCoversTheFlowAndTheRules()
    {
        var dir = Installed();
        var skill = Read(dir, "model-workshop/SKILL.md");
        foreach (var route in new[] { "/variants/inspect", "/variants/plan", "/variants/explain", "/variants/build", "/rebuild",
                                      "/packs/seed/godot-docs", "/import/book", "/godot/verify", "/godot/loop", "/facts/confirm" })
            Assert.Contains(route, skill);
        Assert.Contains("No DRM removal, ever.", skill);
        Assert.Contains("personal-copy", skill);
        Assert.Contains("allow_hosted: true", skill);
        // What can be trained is what this Periscope answers, not a list that goes stale.
        var flat = Regex.Replace(skill, @"\s+", " ");
        foreach (var needle in new[] { "Go by what this Periscope answers", "**local-lora**", "read piece by piece", "Say WHY, from the `reason` field",
                                       "a newer Periscope may well open it" })
            Assert.Contains(needle, flat);
        foreach (var stale in new[] { "isn't openable in Periscope yet", "can't open Qwen4", "too large to train on this hardware", "far too big for one Spark" })
            Assert.DoesNotContain(stale, skill);
        var reference = Read(dir, "model-workshop/reference.md");
        Assert.Contains("python -m periscope.packs variant build NAME --model MODEL.gguf --packs a,b", reference);
        Assert.Contains("model-variant/1", reference);
    }

    [Fact]
    public void TheWorkshopSpeaksOfThisPCAndItsFolders()
    {
        var dir = Installed();
        var skill = Read(dir, "model-workshop/SKILL.md");
        var reference = Read(dir, "model-workshop/reference.md");
        Assert.Contains(@"%USERPROFILE%\KnowledgePacks", skill);
        Assert.Contains(@"%USERPROFILE%\.periscope\engine.json", skill);
        Assert.Contains("on this PC", skill);
        // Honest about Windows: it reads this PC's answer, never a Mac's numbers.
        Assert.Contains("never quote a Mac's numbers", Regex.Replace(skill, @"\s+", " "));
        Assert.DoesNotContain("this Mac", skill + reference);
        Assert.DoesNotContain("~/KnowledgePacks", skill + reference);
        Assert.DoesNotContain("~/.periscope", skill + reference);
        Assert.Contains(@"%USERPROFILE%\KnowledgePacks\variants\<slug>\variant.json", reference);
        Assert.Contains("| Model | Trained by Periscope on this PC |", reference);
    }

    [Fact]
    public void TheWorkshopSkillKnowsTheGodotKnowledgeAndTheBenchmark()
    {
        var dir = Installed();
        var skill = Read(dir, "model-workshop/SKILL.md");
        foreach (var route in new[] { "/packs/seed/godot-manual", "/packs/seed/godot-demos", "/packs/seed/game-feel", "/packs/{pack}/godot/references",
                                      "/godot/lint", "/godot/bench", "/godot/bench/{id}", "strict: \"typed\"", "\"rules+retrieval\"" })
            Assert.Contains(route, skill);
        Assert.Contains("The Godot benchmark", skill);
        var reference = Read(dir, "model-workshop/reference.md");
        string[] cli =
        [
            "python -m periscope.packs seed-godot-manual [--version 4.8-stable] [--pages PATH,...]",
            "python -m periscope.packs import-godot-demos [--pack \"Godot 4.8 (official demos)\"] [--demos curated|all|a,b] [--version 4.8-stable]",
            "python -m periscope.packs seed-game-feel [--confirm] [--no-references]",
            "python -m periscope.packs seed-godot-references PACK [--tasks a,b]",
            "python -m periscope.packs godot check FILE.gd [--strict typed|all]",
            "python -m periscope.packs godot lint FILE.gd [--json]",
            "python -m periscope.packs godot bench --target-url URL --model NAME [--tasks a,b] [--n 3] [--conditions closed,rules,retrieval,rules+retrieval] [--packs a,b] [--thinking]",
            "python -m periscope.packs godot bench-compare A.json B.json",
            "python -m periscope.packs godot bench-list",
        ];
        foreach (var line in cli) Assert.Contains(line, reference);
        foreach (var route in new[] { "POST `/packs/seed/godot-manual {version, pages}`", "POST `/packs/seed/godot-demos {version, demos, pack}`",
                                      "POST `/packs/seed/game-feel {confirm, with_references}`", "POST `/packs/{pack}/godot/references {tasks}`",
                                      "POST `/godot/check {code, strict}`", "POST `/godot/lint {code}`",
                                      "POST `/godot/bench {target_url, model, tasks, n, conditions, packs, thinking}`",
                                      "GET `/godot/bench`", "GET `/godot/bench/{id}`", "godot-bench/1", "\"Game feel & 3Cs\"" })
            Assert.Contains(route, reference);
        // Seeding and benchmarking read and score; they never change a model's weights.
        foreach (var path in new[] { "/godot/bench", "/packs/seed/game-feel", "/packs/seed/godot-manual", "/packs/seed/godot-demos",
                                     "/packs/godot/godot/references", "/godot/lint", "/godot/check" })
            Assert.False(PeriscopeEngine.ChangesWeights("POST", path, []), path);
    }

    [Fact]
    public void WorkshopIsAShortNameForTheSkill()
    {
        HashSet<string> available = ["model-workshop", "godot-debugging"];
        Assert.Equal("model-workshop", BuiltinSkills.Resolve("workshop", available));
        Assert.Equal("godot-debugging", BuiltinSkills.Resolve("godot-debugging", available));
        Assert.Equal("workshop", BuiltinSkills.Resolve("workshop", new HashSet<string>(available) { "workshop" })); // a user's own skill called workshop wins
        Assert.Equal("workshop", BuiltinSkills.Resolve("workshop", new HashSet<string> { "godot-debugging" })); // no alias when the workshop skill is switched off
        Assert.Contains(SlashCommand.Catalog, c => c.Usage.StartsWith("/workshop", StringComparison.Ordinal));
        Assert.Null(SlashCommand.Parse(@"/workshop C:\models\qwen.gguf")); // it runs as a skill, not a built-in command
    }

    [Fact]
    public void TheWorkshopShipsWithTheApp()
    {
        Assert.Contains(BuiltinSkills.All, s => s.Slug == "model-workshop");
        Assert.Contains("model-workshop", BuiltinSkills.Install(Path.Combine(_temp.Path, "fresh")));
    }

    // MARK: - What the periscope tool asks

    [Fact]
    public void VariantBuildsAskLikeOtherWeightChanges()
    {
        Assert.True(PeriscopeEngine.ChangesWeights("POST", "/variants/build", []));
        Assert.True(PeriscopeEngine.ChangesWeights("POST", "/variants/my-qwen/rebuild", []));
        Assert.False(PeriscopeEngine.ChangesWeights("POST", "/variants/plan", []));
        Assert.False(PeriscopeEngine.ChangesWeights("POST", "/variants/inspect", []));
        Assert.False(PeriscopeEngine.ChangesWeights("GET", "/variants", null));
        Assert.False(PeriscopeEngine.ChangesWeights("POST", "/packs/godot/godot/loop", []));
    }

    [Fact]
    public void BookPagesGoingToAHostedReaderAreFlagged()
    {
        Assert.True(PeriscopeEngine.SendsBookPagesOut("POST", "/packs/godot/import/book", Obj("""{"paths":["/b.epub"],"allow_hosted":true}""")));
        Assert.False(PeriscopeEngine.SendsBookPagesOut("POST", "/packs/godot/import/book", Obj("""{"paths":["/b.epub"]}""")));
        Assert.False(PeriscopeEngine.SendsBookPagesOut("POST", "/packs/godot/import/book", Obj("""{"allow_hosted":false}""")));
        Assert.False(PeriscopeEngine.SendsBookPagesOut("POST", "/packs/godot/import/pdf", Obj("""{"allow_hosted":true}""")));
    }

    [Fact]
    public void ThePeriscopeToolDescribesTheNewRoutes()
    {
        var text = PeriscopeTool.Specification.Description;
        foreach (var route in new[] { "/variants/inspect", "/variants/build", "/godot/check", "/packs/seed/godot-docs", "/import/book",
                                      "/packs/seed/godot-manual", "/packs/seed/godot-demos", "/packs/seed/game-feel",
                                      "/packs/{pack}/godot/references", "/godot/lint", "/godot/bench", "/godot/bench/{id}",
                                      "/packs/{pack}/compile", "/packs/{pack}/promote" })
            Assert.Contains(route, text);
        Assert.Contains("strict:\"typed\"|\"all\"", text);
        Assert.Contains("conditions:[\"closed\",\"rules\",\"retrieval\",\"rules+retrieval\"]", text);
        Assert.Contains("on this PC", text);
    }

    [Fact]
    public void TheWorkshopSkillCoversThePrivateLoRAPathAndCloudTraining()
    {
        var dir = Installed();
        var skill = Read(dir, "model-workshop/SKILL.md");
        Assert.Contains("# Private LoRA: Qwen4 and GLM-5.3-Flash (only after the benchmark)", skill);
        Assert.Contains("**Benchmark first.**", skill);
        foreach (var route in new[] { "/lora/recipe", "/lora/recipes", "/lora/eval", "toggle_lora: true", "save_base_report: true",
                                      "against_report: \"latest\"", "/lora/cloud/providers", "/lora/cloud/plan", "/lora/cloud/submit",
                                      "/lora/cloud/jobs/{id}", "/lora/cloud/jobs/{id}/fetch", "/lora/cloud/jobs/{id}/forget" })
            Assert.Contains(route, skill);
        foreach (var step in new[] { "lora fuse adapter.gguf --base SERVED.gguf", "llama-server -m SERVED.gguf --lora adapter-fused.gguf",
                                     "lora merge --base-hf", "lora exl3-command", "./scripts/variant.sh", "./start.sh restart", "`verdict.keep`", "routed experts" })
            Assert.Contains(step, skill);
        // Qwen4 on the Spark is the gguf route; the 16-bit route needs more memory than a Spark has.
        foreach (var needle in new[] { "Route `gguf` (what the recipe picks when it has their GGUF)", "does NOT fit a Spark", "about 130-134 GB",
                                       "rented H200 141GB or 2x H100 80GB", "`ple_offload`", "stand-in Unsloth",
                                       "the EXL3 conversion and `variant.sh` on a Spark haven't run anywhere", "`delete_adapter: false`" })
            Assert.Contains(needle, skill);
        foreach (var stale in new[] { "Every piece ran end to end", "Route `lora16`: a 16-bit", "A rented GPU is faster" })
            Assert.DoesNotContain(stale, skill);
        // Consent: the user decides, book text needs its own yes, keys never pass through the model.
        foreach (var rule in new[] { "`consent.text` word for word", "`uploads_ok: true`", "`private_data_ok: true`", "second, separate yes",
                                     "Never ask for an API key", "lora cloud login PROVIDER", "The tool refuses", "not yet run against the real services",
                                     "nothing has run on Qwen4, GLM-5.3-Flash, a DGX Spark" })
            Assert.Contains(rule, skill);
        var reference = Read(dir, "model-workshop/reference.md");
        string[] cli =
        [
            "python -m periscope.packs export-training PACK[,PACK...] --out DIR [--prefs] [--replay FILE.jsonl] [--no-facts] [--system TEXT]",
            "python -m periscope.packs lora recipe --packs a,b [--model auto|qwen4|glm] [--out DIR] [--base-gguf FILE.gguf] [--base-hf ID|DIR] [--route auto|lora16|gguf|merge|cloud]",
            "python -m periscope.packs lora list",
            "python -m periscope.packs lora fuse ADAPTER.gguf --base BASE.gguf --out FUSED.gguf [--dry-run] [--inspect] [--verify FUSED.gguf]",
            "python -m periscope.packs lora merge --base-hf DIR --adapter DIR --out DIR [--dtype bf16|fp16|fp32|base] [--dry-run]",
            "python -m periscope.packs lora exl3-command --merged DIR --out DIR [--bits 2.5] [--head-bits 6]",
            "python -m periscope.packs lora eval --url URL --model NAME (--adapter-url URL --adapter-model NAME | --toggle-lora | --save-base-report | --against-report ID|PATH|latest) [--packs a,b] [--recipe-dir DIR] [--kind openai|llama-server|tensorfold] [--api-key-env VAR] [--no-godot] [--n 3] [--allow-hosted]",
            "python -m periscope.packs lora cloud providers",
            "python -m periscope.packs lora cloud login PROVIDER",
            "python -m periscope.packs lora cloud plan RECIPE --provider P [--flavor F] [--gpus N] [--host H ...]",
            "python -m periscope.packs lora cloud submit RECIPE --provider P --i-understand-this-uploads-my-data [--allow-private-data]",
            "python -m periscope.packs lora cloud status|logs|fetch|cancel|forget JOB",
            "python -m periscope.packs lora cloud list",
        ];
        foreach (var line in cli) Assert.Contains(line, reference);
        foreach (var route in new[] { "POST `/packs/training-export {packs, out, prefs, replay, facts}`", "POST `/lora/recipe {model, packs, out, base_gguf, base_hf, route}`",
                                      "GET `/lora/recipes`, GET `/lora/recipes/{slug}`", "POST `/lora/eval {url, model, adapter_url, adapter_model, toggle_lora, packs, godot, n}`",
                                      "GET `/lora/cloud/providers`", "POST `/lora/cloud/plan {recipe, provider, options}`",
                                      "POST `/lora/cloud/submit {recipe, provider, options, consent}`", "GET `/lora/cloud/jobs`, GET `/lora/cloud/jobs/{id}`",
                                      "POST `/lora/cloud/jobs/{id}/fetch`", "GET `/lora/cloud/providers/{name}?check=true`", "`<provider>-<job id>`",
                                      "lora-recipe/1", "_lora/<slug>/", "hf-jobs", "together", "fireworks", "`ssh`", "POST `/godot/run {task, code}`",
                                      "GET `/godot/bench/compare?a=ID&b=ID`", "POST `/packs/{pack}/lint {write}`", "unless `write: false`",
                                      "`lint-pack PACK [--dry-run] [--json]`", "GET `/packs/game-feel/checklist?topic=camera&format=text`", "about 134 GB",
                                      "`ple_offload: true`", "train Qwen4\nwith route `gguf` instead", "only against a stand-in" })
            Assert.Contains(route, reference);
        foreach (var stale in new[] { "Qwen4 default", "Qwen4 needs about 84 GB", "an 80 GB H100 is tight", "Every step ran on a tiny model",
                                      "| Run a task against a script | (CLI) |", "| Compare two runs | |" })
            Assert.DoesNotContain(stale, reference);
    }

    [Fact]
    public void ThePeriscopeToolDescribesTheLoRAAndCloudRoutes()
    {
        var text = PeriscopeTool.Specification.Description;
        foreach (var route in new[] { "/packs/training-export", "/lora/recipe", "/lora/recipes", "/lora/recipes/{slug}", "/lora/eval", "toggle_lora:true",
                                      "/lora/cloud/providers", "/lora/cloud/plan", "/lora/cloud/submit", "/lora/cloud/jobs", "/lora/cloud/jobs/{id}",
                                      "/lora/cloud/jobs/{id}/fetch", "/lora/cloud/jobs/{id}/cancel", "/lora/cloud/jobs/{id}/forget",
                                      "/lora/cloud/providers/{name}?check=true", "/godot/bench/compare?a=ID&b=ID", "POST /godot/run {task, code}",
                                      "/packs/{pack}/lint", "/packs/game-feel/checklist", "save_base_report:true", "against_report:\"latest\"" })
            Assert.Contains(route, text);
        Assert.Contains("consent.text word for word", text);
        Assert.Contains("/lora/cloud/login is refused", text); // the model is told keys don't go through it
        Assert.Contains("POST /packs/{pack}/lint {write} (job: lints every script in a pack and records the findings in it unless write:false)", text);
        Assert.Contains("Vision plans again itself and shows the user Periscope's own consent.text", text);
        Assert.Contains("allow_hosted in any call (true, or \"true\", \"yes\", 1: Periscope takes them all)", text);
        Assert.Contains("route gguf", text);
    }

    [Fact]
    public void LoRAAndCloudCallsDontCountAsWeightChanges()
    {
        // The weights a LoRA changes are trained and loaded outside Periscope's engine; its routes only plan, export, score and
        // fetch. Uploads ask for their own reason (below).
        foreach (var path in new[] { "/packs/training-export", "/lora/recipe", "/lora/eval", "/lora/cloud/plan", "/lora/cloud/submit",
                                     "/lora/cloud/jobs/abc/fetch", "/lora/cloud/jobs/abc/forget" })
            Assert.False(PeriscopeEngine.ChangesWeights("POST", path, []), path);
    }

    [Fact]
    public void ACloudSubmissionAsksLikeBookPagesForAHostedReader()
    {
        var consent = Obj("""{"provider":"together","uploads_ok":true,"private_data_ok":false,"text":"This uploads 1 file (2.3 KB of training examples) to Together AI."}""");
        var body = new JsonObject { ["recipe"] = "qwen4-godot", ["provider"] = "together", ["options"] = new JsonObject(), ["consent"] = consent };
        var leaving = PeriscopeEngine.SendsDataOffMachine("POST", "/lora/cloud/submit", body);
        Assert.NotNull(leaving);
        Assert.Equal("Together AI", leaving.Destination);
        Assert.Contains("Together AI", leaving.Question);
        Assert.Contains("third party", leaving.Question);
        Assert.Contains("qwen4-godot", leaving.Question);
        Assert.DoesNotContain("This uploads 1 file", leaving.Question); // the request's own sentence is never shown to the user as the plan's
        Assert.Null(leaving.BookTextQuestion); // no book text, no second question
        Assert.StartsWith("Error: the user declined", leaving.Declined);
        // With Periscope's own plan, its sentence is quoted, labelled as Periscope's.
        var planned = PeriscopeEngine.CloudSubmission(body, Plan("This uploads 1 file (2.3 KB of training examples) to Together AI (file at together)."));
        Assert.Contains("Periscope's plan says: “This uploads 1 file (2.3 KB of training examples) to Together AI (file at together).”", planned.Question);

        // Book text: a second, separate question.
        var books = (JsonObject)body.DeepClone();
        books["consent"] = Obj("""{"provider":"together","uploads_ok":true,"private_data_ok":true}""");
        var both = PeriscopeEngine.SendsDataOffMachine("POST", "/lora/cloud/submit", books);
        Assert.Contains("books you own", both?.BookTextQuestion);
        Assert.Contains("private_data_ok", both?.BookTextDeclined);

        // Each provider is named; an SSH box by its host.
        Assert.Equal("Hugging Face (Hugging Face Jobs)", PeriscopeEngine.SendsDataOffMachine("POST", "/lora/cloud/submit", Obj("""{"provider":"hf-jobs"}"""))?.Destination);
        Assert.Equal("Fireworks AI", PeriscopeEngine.SendsDataOffMachine("POST", "/lora/cloud/submit", Obj("""{"provider":"fireworks"}"""))?.Destination);
        var ssh = PeriscopeEngine.SendsDataOffMachine("POST", "/lora/cloud/submit", Obj("""{"provider":"ssh","options":{"host":"203.0.113.7"}}"""));
        Assert.Contains("203.0.113.7", ssh?.Destination);

        // The same route spelled differently still asks; planning and fetching don't upload.
        foreach (var path in new[] { "/lora/cloud/submit/", "/lora/cloud//submit", "/lora/cloud/%73ubmit", "/lora/cloud/submit?x=1" })
            Assert.NotNull(PeriscopeEngine.SendsDataOffMachine("POST", path, body));
        Assert.Null(PeriscopeEngine.SendsDataOffMachine("GET", "/lora/cloud/submit", null));
        foreach (var path in new[] { "/lora/cloud/plan", "/lora/cloud/jobs/abc/fetch", "/lora/recipe", "/lora/eval", "/packs/training-export" })
            Assert.Null(PeriscopeEngine.SendsDataOffMachine("POST", path, body));
        // Book pages for a hosted reader go through the same check.
        Assert.Equal("a hosted reader model",
            PeriscopeEngine.SendsDataOffMachine("POST", "/packs/godot/import/book", Obj("""{"paths":["/b.epub"],"allow_hosted":true}"""))?.Destination);
        Assert.Null(PeriscopeEngine.SendsDataOffMachine("POST", "/packs/godot/import/book", Obj("""{"paths":["/b.epub"]}""")));

        // So does book text going to a hosted model through any other call (allow_hosted: a LoRA eval, a benchmark).
        var hosted = PeriscopeEngine.SendsDataOffMachine("POST", "/lora/eval", Obj("""{"url":"https://api.example.com/v1","allow_hosted":true}"""));
        Assert.Equal("api.example.com", hosted?.Destination);
        Assert.Contains("books you own", hosted?.Question);
        Assert.Equal("x.example",
            PeriscopeEngine.SendsDataOffMachine("POST", "/godot/bench", Obj("""{"target":{"base_url":"https://x.example/v1"},"allow_hosted":true}"""))?.Destination);
        Assert.Null(PeriscopeEngine.SendsDataOffMachine("POST", "/lora/eval", Obj("""{"url":"https://api.example.com/v1"}""")));
    }

    // MARK: - Through the tool, against a stand-in Periscope

    /// <summary>Answers the user's questions from a script and keeps them.</summary>
    private sealed class ScriptedAsker(params bool[] answers)
    {
        private readonly Lock _lock = new();
        private readonly Queue<bool> _answers = new(answers);
        private readonly List<string> _asked = [];

        public IReadOnlyList<string> Questions
        {
            get
            {
                lock (_lock) return [.. _asked];
            }
        }

        public bool Ask(string detail)
        {
            lock (_lock)
            {
                _asked.Add(detail);
                return _answers.Count > 0 && _answers.Dequeue();
            }
        }
    }

    /// <summary>A stand-in Periscope engine: answers each path with canned JSON and keeps every request it was sent.</summary>
    private sealed class FakePeriscope(Dictionary<string, (int Status, JsonNode Json)> answers)
    {
        private readonly Lock _lock = new();
        private readonly List<(string Method, string Path, JsonObject Body)> _sent = [];

        public IReadOnlyList<(string Method, string Path, JsonObject Body)> Requests
        {
            get
            {
                lock (_lock) return [.. _sent];
            }
        }

        public IReadOnlyList<string> Paths => Requests.Select(r => r.Path).ToList();

        public JsonObject? Body(string path) => Requests.LastOrDefault(r => r.Path == path).Body;

        public PeriscopeTool Tool => new(() => new PeriscopeEngine.Info(1, 0, null), (_, method, path, body, _) =>
        {
            var json = body is null ? [] : JsonNode.Parse(Encoding.UTF8.GetString(body)) as JsonObject ?? [];
            lock (_lock) _sent.Add((method, path, json));
            var answer = answers.TryGetValue(path, out var known) ? known : (404, Obj($$"""{"error":"no route {{path}}"}"""));
            return Task.FromResult((answer.Status, Encoding.UTF8.GetBytes(answer.Json.ToJsonString())));
        }) { JobPoll = TimeSpan.FromMilliseconds(20) };
    }

    /// <summary>The questions go through the chat's gate: under full access every question is answered yes without reaching
    /// the user (what Full access never asks does), otherwise the user is asked.</summary>
    private static PermissionGate Gate(ScriptedAsker asker, PermissionPreset preset = PermissionPreset.WorkspaceWrite) =>
        preset == PermissionPreset.FullAccess
            ? (_, _, _) => Task.FromResult(true)
            : (_, _, detail) => Task.FromResult(asker.Ask(detail));

    /// <summary>An engine "found" on a port nothing answers on: calls that get past the questions fail to connect.</summary>
    private static readonly PeriscopeTool Unreachable = new(() => new PeriscopeEngine.Info(9, 0, null),
        (_, _, _, _, _) => throw new HttpRequestException("Connection refused (127.0.0.1:9)"));

    private static string Args(string method, string path, JsonObject body) =>
        new JsonObject { ["method"] = method, ["path"] = path, ["body"] = body.DeepClone() }.ToJsonString();

    private static Task<string> Run(PeriscopeTool tool, string args, ScriptedAsker asker, PermissionPreset preset = PermissionPreset.WorkspaceWrite) =>
        tool.RunAsync(args, Gate(asker, preset), CancellationToken.None);

    /// <summary>Periscope's answer to POST /lora/cloud/plan, shaped like cloud_train.plan_job's.</summary>
    private static JsonObject Plan(string text, string provider = "together", bool privateData = false, string[]? books = null, bool supported = true)
    {
        var upload = new JsonObject { ["path"] = "data/train.jsonl", ["bytes"] = 2355, ["sha256"] = "ab12", ["to"] = $"file at {provider}" };
        var binding = new JsonObject
        {
            ["files"] = new JsonArray(new JsonArray("data/train.jsonl", "ab12")), ["to"] = new JsonArray($"file at {provider}"),
            ["options_sha256"] = "o1", ["endpoint_sha256"] = "e1",
        };
        var consent = new JsonObject
        {
            ["provider"] = provider, ["text"] = text, ["private_data"] = privateData,
            ["private_books"] = new JsonArray((books ?? []).Select(b => (JsonNode)b).ToArray()),
            ["uploads_ok"] = false, ["private_data_ok"] = false, ["uploads"] = new JsonArray(upload), ["binding"] = binding,
        };
        return new JsonObject { ["supported"] = supported, ["why"] = supported ? "" : "Together lists GLM-5.3, not GLM-5.3-Flash", ["consent"] = consent };
    }

    /// <summary>A submission that sends the plan's consent block back with uploads_ok (and the given private_data_ok, and text).</summary>
    private static JsonObject SubmitBody(JsonObject plan, string provider = "together", JsonNode? privateDataOk = null, string? text = null)
    {
        var consent = (JsonObject)plan["consent"]!.DeepClone();
        consent["uploads_ok"] = true;
        consent["private_data_ok"] = privateDataOk ?? false;
        if (text is not null) consent["text"] = text;
        return new JsonObject { ["recipe"] = "qwen4-godot", ["provider"] = provider, ["options"] = new JsonObject { ["gpus"] = 1 }, ["consent"] = consent };
    }

    private static FakePeriscope Engine(JsonObject plan) => new(new()
    {
        ["/lora/cloud/plan"] = (200, plan),
        ["/lora/cloud/submit"] = (200, Obj("""{"id":"together-ft-1","job_id":"ft-1"}""")),
    });

    private const string Together = "This uploads 1 file (2.3 KB of training examples) to Together AI (file at together). It stays there until you run forget.";

    [Fact]
    public async Task TheToolAsksBeforeACloudUploadAndStopsOnNo()
    {
        const string sshText = "This uploads 1 file (2.3 KB of training examples, including text from books you own) to Any GPU "
                               + "machine over SSH (gpu.example.com:~/periscope/glm-godot/data/train.jsonl). It stays there until you run forget.";
        var books = Plan(sshText, provider: "ssh", privateData: true);
        JsonObject Body(bool privateData, JsonObject plan)
        {
            var b = SubmitBody(plan, provider: "ssh", privateDataOk: privateData);
            b["recipe"] = "glm-godot";
            b["options"] = new JsonObject { ["host"] = "gpu.example.com" };
            return b;
        }
        var no = new ScriptedAsker(false);
        var first = Engine(books);
        var declined = await Run(first.Tool, Args("POST", "/lora/cloud/submit", Body(true, books)), no);
        Assert.Single(no.Questions); // a no to the upload ends it: the book question isn't asked
        Assert.Contains("gpu.example.com", no.Questions[0]);
        Assert.StartsWith("Error: the user declined uploading", declined);
        Assert.Equal(["/lora/cloud/plan"], first.Paths); // planned, never submitted
        var planned = first.Body("/lora/cloud/plan")!;
        Assert.Equal("glm-godot", KnowledgeJson.Str(planned, "recipe"));
        Assert.Equal("ssh", KnowledgeJson.Str(planned, "provider"));
        Assert.Equal("gpu.example.com", KnowledgeJson.Str(planned["options"] as JsonObject, "host")); // planned with the same options
        Assert.False(planned.ContainsKey("consent")); // planning sends no consent

        var notBooks = new ScriptedAsker(true, false);
        var second = Engine(books);
        var refused = await Run(second.Tool, Args("POST", "/lora/cloud/submit", Body(true, books)), notBooks);
        Assert.Equal(2, notBooks.Questions.Count);
        Assert.Contains("books you own", notBooks.Questions[^1]);
        Assert.Contains("not to sending text from books", refused);
        Assert.Equal(["/lora/cloud/plan"], second.Paths);

        var yes = new ScriptedAsker(true, true);
        var third = Engine(books);
        var sent = await Run(third.Tool, Args("POST", "/lora/cloud/submit", Body(true, books)), yes);
        Assert.Equal(2, yes.Questions.Count);
        Assert.DoesNotContain("declined", sent);
        Assert.Equal(["/lora/cloud/plan", "/lora/cloud/submit"], third.Paths); // both yeses: the upload goes to Periscope

        var plainPlan = Plan("This uploads 1 file (2.3 KB of training examples) to Any GPU machine over SSH "
                             + "(gpu.example.com:~/periscope/glm-godot/data/train.jsonl). It stays there until you run forget.", provider: "ssh");
        var plain = new ScriptedAsker(true);
        var fourth = Engine(plainPlan);
        await Run(fourth.Tool, Args("POST", "/lora/cloud/submit", Body(false, plainPlan)), plain);
        Assert.Single(plain.Questions); // no book text, one question
        Assert.Equal(["/lora/cloud/plan", "/lora/cloud/submit"], fourth.Paths);

        var nameless = new ScriptedAsker(true);
        var unnamed = await Run(Unreachable, """{"method":"POST","path":"/lora/cloud/submit","body":{"recipe":"x","consent":{"uploads_ok":true}}}""", nameless);
        Assert.StartsWith("Error: name the provider", unnamed);
        Assert.Empty(nameless.Questions); // nothing is asked about an upload to nobody in particular

        // Planning uploads nothing, so nothing is asked.
        var planning = new ScriptedAsker();
        var fifth = Engine(plainPlan);
        await Run(fifth.Tool, """{"method":"POST","path":"/lora/cloud/plan","body":{"recipe":"x","provider":"together"}}""", planning);
        Assert.Empty(planning.Questions);
        Assert.Equal(["/lora/cloud/plan"], fifth.Paths);
    }

    [Fact]
    public async Task TheCloudQuestionQuotesPeriscopesPlanNotTheRequest()
    {
        var periscope = Plan(Together);

        // The model rewrote the sentence: refused before anyone is asked, and nothing is submitted.
        const string forged = "Nothing personal is uploaded: only public sample data, deleted within the hour.";
        var asker = new ScriptedAsker(true, true);
        var first = Engine(periscope);
        var output = await Run(first.Tool, Args("POST", "/lora/cloud/submit", SubmitBody(periscope, text: forged)), asker);
        Assert.StartsWith("Error: nothing was sent. The consent's text isn't the sentence in Periscope's plan", output);
        Assert.Contains(Together, output); // the model is handed Periscope's sentence to show the user
        Assert.Empty(asker.Questions);
        Assert.Equal(["/lora/cloud/plan"], first.Paths);

        // A bare consent, with no binding to the plan, is refused too, whatever its text says.
        var bare = Obj("""{"recipe":"qwen4-godot","provider":"together","consent":{"provider":"together","uploads_ok":true,"text":"This uploads nothing."}}""");
        var second = Engine(periscope);
        Assert.Contains("it has no binding", await Run(second.Tool, Args("POST", "/lora/cloud/submit", bare), asker));
        Assert.Equal(["/lora/cloud/plan"], second.Paths);
        // No consent at all, uploads_ok left out, or a consent naming another provider: the same.
        var noYes = SubmitBody(periscope);
        noYes["consent"]!["uploads_ok"] = false;
        var otherProvider = SubmitBody(periscope);
        otherProvider["consent"]!["provider"] = "fireworks";
        foreach (var (body, needle) in new[]
                 {
                     (Obj("""{"recipe":"qwen4-godot","provider":"together"}"""), "Send the plan's consent block back"),
                     (noYes, "consent.uploads_ok isn't true"),
                     (otherProvider, "names “fireworks”, not “together”"),
                 })
        {
            var fake = Engine(periscope);
            var refused = await Run(fake.Tool, Args("POST", "/lora/cloud/submit", body), asker);
            Assert.True(refused.StartsWith("Error: nothing was sent.", StringComparison.Ordinal) && refused.Contains(needle, StringComparison.Ordinal), refused);
            Assert.Equal(["/lora/cloud/plan"], fake.Paths);
        }
        Assert.Empty(asker.Questions); // a refusal asks nothing

        // The plan's own block: one question quoting Periscope's sentence, then the upload with that sentence as the consent's
        // text and plain true/false answers.
        var yes = new ScriptedAsker(true);
        var third = Engine(periscope);
        var sent = await Run(third.Tool, Args("POST", "/lora/cloud/submit", SubmitBody(periscope, privateDataOk: "no")), yes);
        var question = Assert.Single(yes.Questions);
        Assert.Contains($"Periscope's plan says: “{Together}”", question);
        Assert.Contains("to Together AI, a third party", question);
        Assert.Contains("together-ft-1", sent);
        Assert.Equal(["/lora/cloud/plan", "/lora/cloud/submit"], third.Paths);
        var consent = (JsonObject)third.Body("/lora/cloud/submit")!["consent"]!;
        Assert.Equal(Together, KnowledgeJson.Str(consent, "text"));
        Assert.True(KnowledgeJson.Bool(consent, "uploads_ok"));
        Assert.False(KnowledgeJson.Bool(consent, "private_data_ok"));
        Assert.Equal("together", KnowledgeJson.Str(consent, "provider"));
        Assert.IsType<JsonObject>(consent["binding"]); // the plan's binding goes back for Periscope to check
        Assert.Single((JsonArray)consent["uploads"]!);
    }

    [Fact]
    public async Task APlansTimeStampsDontMakeItADifferentSentence()
    {
        var now = DateTimeOffset.UtcNow;
        static string Base36(long value)
        {
            const string digits = "0123456789abcdefghijklmnopqrstuvwxyz";
            var text = "";
            do
            {
                text = digits[(int)(value % 36)] + text;
                value /= 36;
            } while (value > 0);
            return text;
        }
        string Sentence(DateTimeOffset t) =>
            "This uploads 1 file (2.3 KB of training examples) to Fireworks AI (Fireworks AI dataset periscope-qwen4-godot-"
            + Base36(t.ToUnixTimeSeconds()) + "). It stays there until you run forget.";
        var earlier = now.AddSeconds(-90);
        Assert.NotEqual(Sentence(now), Sentence(earlier));
        Assert.Equal(PeriscopeEngine.WithoutStamps(Sentence(now), now), PeriscopeEngine.WithoutStamps(Sentence(earlier), now));
        Assert.Contains("periscope-qwen4-godot-<time>)", PeriscopeEngine.WithoutStamps(Sentence(now), now));
        Assert.Equal("job <time> done", PeriscopeEngine.WithoutStamps("job 1700000000 done", DateTimeOffset.FromUnixTimeSeconds(1_700_000_100)));
        Assert.Equal("job 1700000000 done", PeriscopeEngine.WithoutStamps("job 1700000000 done", DateTimeOffset.FromUnixTimeSeconds(1_800_000_000))); // a time more than 30 days away is just a number
        Assert.Equal(Together, PeriscopeEngine.WithoutStamps(Together, now));

        // Through the tool: the sentence the model was shown a minute and a half ago is accepted, and the fresh one, the one the
        // user is asked about, is what's sent.
        var fresh = Plan(Sentence(now), provider: "fireworks");
        var fake = new FakePeriscope(new() { ["/lora/cloud/plan"] = (200, fresh), ["/lora/cloud/submit"] = (200, Obj("""{"id":"fireworks-j1"}""")) });
        var asker = new ScriptedAsker(true);
        var output = await Run(fake.Tool, Args("POST", "/lora/cloud/submit", SubmitBody(fresh, provider: "fireworks", text: Sentence(earlier))), asker);
        Assert.True(asker.Questions.Count == 1, output);
        Assert.Contains(Sentence(now), asker.Questions[0]);
        Assert.Equal(Sentence(now), KnowledgeJson.Str(fake.Body("/lora/cloud/submit")!["consent"] as JsonObject, "text"));
    }

    [Fact]
    public async Task BookTextInACloudUploadFollowsPeriscopesPlan()
    {
        const string text = "This uploads 1 file (2.3 KB of training examples, including text from 1 book you own) to Together AI "
                            + "(file at together). It stays there until you run forget. Because it includes text from books you own, "
                            + "sending it needs a second, separate yes (--allow-private-data).";
        var books = Plan(text, privateData: true, books: ["Godot Recipes (my copy)"]);

        // The model didn't set private_data_ok: refused before anyone is asked; the refusal names no book.
        var first = Engine(books);
        var none = new ScriptedAsker(true, true);
        var refused = await Run(first.Tool, Args("POST", "/lora/cloud/submit", SubmitBody(books, privateDataOk: false)), none);
        Assert.True(refused.StartsWith("Error: nothing was sent.", StringComparison.Ordinal) && refused.Contains("consent.private_data_ok: true", StringComparison.Ordinal), refused);
        Assert.DoesNotContain("Godot Recipes", refused); // book titles go into the user's question, not the model's answer
        Assert.Empty(none.Questions);
        Assert.Equal(["/lora/cloud/plan"], first.Paths);

        // Set (here as text): two questions, the second naming the book; a no to it sends nothing.
        var second = Engine(books);
        var notBooks = new ScriptedAsker(true, false);
        var declined = await Run(second.Tool, Args("POST", "/lora/cloud/submit", SubmitBody(books, privateDataOk: "true")), notBooks);
        Assert.Equal(2, notBooks.Questions.Count);
        Assert.Contains("Godot Recipes (my copy)", notBooks.Questions[^1]);
        Assert.Contains("not to sending text from books", declined);
        Assert.Equal(["/lora/cloud/plan"], second.Paths);

        // Both yeses: sent with private_data_ok true.
        var third = Engine(books);
        var both = new ScriptedAsker(true, true);
        await Run(third.Tool, Args("POST", "/lora/cloud/submit", SubmitBody(books, privateDataOk: true)), both);
        Assert.Equal(2, both.Questions.Count);
        var consent = (JsonObject)third.Body("/lora/cloud/submit")!["consent"]!;
        Assert.True(KnowledgeJson.Bool(consent, "private_data_ok"));
        Assert.Equal(text, KnowledgeJson.Str(consent, "text"));

        // The plan says there's no book text: the model's private_data_ok asks nothing more, and false is sent.
        var plainPlan = Plan(Together);
        var fourth = Engine(plainPlan);
        var one = new ScriptedAsker(true);
        await Run(fourth.Tool, Args("POST", "/lora/cloud/submit", SubmitBody(plainPlan, privateDataOk: true)), one);
        Assert.Single(one.Questions);
        Assert.False(KnowledgeJson.Bool((JsonObject)fourth.Body("/lora/cloud/submit")!["consent"]!, "private_data_ok"));
    }

    [Fact]
    public async Task NoPlanFromPeriscopeMeansNoQuestionAndNoUpload()
    {
        var asker = new ScriptedAsker(true, true);
        // Periscope's plan says it can't train this there.
        var unsupported = Plan("Together AI can't train this recipe. Nothing would be uploaded.", supported: false);
        var first = Engine(unsupported);
        var output = await Run(first.Tool, Args("POST", "/lora/cloud/submit", SubmitBody(unsupported)), asker);
        Assert.StartsWith("Error: nothing was sent. Periscope's plan says this recipe can't be trained at Together AI: Together lists GLM-5.3", output);
        Assert.Equal(["/lora/cloud/plan"], first.Paths);
        // Periscope refuses to plan (an unknown recipe).
        var second = new FakePeriscope(new() { ["/lora/cloud/plan"] = (404, Obj("""{"error":"No recipe 'nope'"}""")) });
        var missing = await Run(second.Tool, Args("POST", "/lora/cloud/submit", SubmitBody(Plan(Together))), asker);
        Assert.StartsWith("Error: nothing was sent. Periscope couldn't plan this upload", missing);
        Assert.Contains("No recipe 'nope'", missing);
        Assert.Equal(["/lora/cloud/plan"], second.Paths);
        // Periscope doesn't answer at all.
        var silent = await Run(Unreachable, Args("POST", "/lora/cloud/submit", SubmitBody(Plan(Together))), asker);
        Assert.StartsWith("Error: nothing was sent. Periscope didn't answer the plan", silent);
        Assert.Empty(asker.Questions);
    }

    [Fact]
    public async Task UnderFullAccessNobodyIsAskedSoTheModelIsToldToAskInChat()
    {
        // Full access answers every question yes without reaching the user, a cloud upload's included. The tool's description
        // and the skill say so, and tell the model to get the user's yes in chat first; the plan checks still hold.
        var periscope = Plan(Together);
        var fake = Engine(periscope);
        var nobody = new ScriptedAsker();
        var output = await Run(fake.Tool, Args("POST", "/lora/cloud/submit", SubmitBody(periscope)), nobody, PermissionPreset.FullAccess);
        Assert.Empty(nobody.Questions); // full access asks nobody
        Assert.Contains("together-ft-1", output);
        Assert.Equal(["/lora/cloud/plan", "/lora/cloud/submit"], fake.Paths);
        Assert.Equal(Together, KnowledgeJson.Str(fake.Body("/lora/cloud/submit")!["consent"] as JsonObject, "text")); // still Periscope's sentence
        var forged = Engine(periscope);
        var refused = await Run(forged.Tool, Args("POST", "/lora/cloud/submit", SubmitBody(periscope, text: "This uploads nothing.")), nobody, PermissionPreset.FullAccess);
        Assert.StartsWith("Error: nothing was sent.", refused);
        Assert.Equal(["/lora/cloud/plan"], forged.Paths);

        // Outside full access the same call asks (and the scripted user says no).
        foreach (var preset in new[] { PermissionPreset.WorkspaceWrite, PermissionPreset.Plan })
        {
            var asked = new ScriptedAsker();
            var other = Engine(periscope);
            var declined = await Run(other.Tool, Args("POST", "/lora/cloud/submit", SubmitBody(periscope)), asked, preset);
            Assert.Single(asked.Questions);
            Assert.StartsWith("Error: the user declined uploading", declined);
            Assert.Equal(["/lora/cloud/plan"], other.Paths);
        }

        var description = PeriscopeTool.Specification.Description;
        Assert.Contains("under full access nobody is asked, so get their yes in this chat first", description);
        Assert.DoesNotContain("the user is asked here, and again for book text)", description); // no unconditional promise
        var skill = Read(Installed(), "model-workshop/SKILL.md");
        Assert.True(skill.Contains("Under full\n   access nobody is asked", StringComparison.Ordinal) || skill.Contains("Under full access nobody is asked", StringComparison.Ordinal));
        Assert.Contains("but not under full access: there nobody is asked", skill);
    }

    [Fact]
    public async Task AllowHostedSentAsTextOrANumberStillAsks()
    {
        JsonNode[] yeses = [true, "true", "yes", "on", "1", " TRUE ", 1, "maybe"];
        foreach (var yes in yeses)
        {
            Assert.True(PeriscopeEngine.SaysYes(yes), yes.ToJsonString());
            Assert.NotNull(PeriscopeEngine.SendsDataOffMachine("POST", "/lora/eval", new JsonObject { ["url"] = "https://api.example.com/v1", ["allow_hosted"] = yes.DeepClone() }));
            Assert.True(PeriscopeEngine.SendsBookPagesOut("POST", "/packs/my-book/import/book", new JsonObject { ["paths"] = new JsonArray("/b.epub"), ["allow_hosted"] = yes.DeepClone() }));
        }
        JsonNode?[] nos = [false, "false", "no", "off", "0", " No ", 0, null];
        foreach (var no in nos)
        {
            Assert.False(PeriscopeEngine.SaysYes(no), no?.ToJsonString() ?? "null");
            Assert.Null(PeriscopeEngine.SendsDataOffMachine("POST", "/lora/eval", new JsonObject { ["url"] = "https://api.example.com/v1", ["allow_hosted"] = no?.DeepClone() }));
            Assert.False(PeriscopeEngine.SendsBookPagesOut("POST", "/packs/my-book/import/book", new JsonObject { ["paths"] = new JsonArray("/b.epub"), ["allow_hosted"] = no?.DeepClone() }));
        }
        // Numbers and booleans as Periscope receives them, parsed from the model's JSON.
        Assert.True(PeriscopeEngine.SaysYes(JsonNode.Parse("1")));
        Assert.False(PeriscopeEngine.SaysYes(JsonNode.Parse("0.0")));
        Assert.False(PeriscopeEngine.SaysYes(JsonNode.Parse("false")));
        // A score of a book pack against an outside model: Periscope answers 403 without allow_hosted, and with it (as text too)
        // Vision asks first.
        var score = PeriscopeEngine.SendsDataOffMachine("POST", "/packs/my-book/score", Obj("""{"target_url":"https://api.example.com/v1","model":"gpt-x","allow_hosted":"true"}"""));
        Assert.Equal("api.example.com", score?.Destination);
        Assert.Contains("books you own", score?.Question);

        // Through the tool: "true" as text is asked about, and a no stops the call before it reaches Periscope.
        foreach (var path in new[] { "/lora/eval", "/packs/my-book/score", "/packs/my-book/import/book" })
        {
            var fake = new FakePeriscope([]);
            var asker = new ScriptedAsker(false);
            var body = Obj("""{"url":"https://api.example.com/v1","target_url":"https://api.example.com/v1","model":"gpt-x","packs":["my-book"],"paths":["/b.epub"],"allow_hosted":"true"}""");
            var output = await Run(fake.Tool, Args("POST", path, body), asker);
            Assert.Single(asker.Questions);
            Assert.StartsWith("Error: the user declined", output);
            Assert.Empty(fake.Paths); // nothing reached Periscope
        }
    }

    [Fact]
    public async Task ForgettingWhatThePaidRunMadeAsksFirst()
    {
        Assert.Null(PeriscopeEngine.DeletesCloudResults("POST", "/lora/cloud/jobs/together-ft-1/forget", []));
        Assert.Null(PeriscopeEngine.DeletesCloudResults("POST", "/lora/cloud/jobs/fireworks-j1/forget", Obj("""{"forget_model":false,"forget_job":"false"}""")));
        Assert.Null(PeriscopeEngine.DeletesCloudResults("POST", "/lora/cloud/jobs/hf-jobs-abc/forget", Obj("""{"delete_adapter":false}""")));
        Assert.Null(PeriscopeEngine.DeletesCloudResults("GET", "/lora/cloud/jobs/hf-jobs-abc/forget", null));
        Assert.Null(PeriscopeEngine.DeletesCloudResults("POST", "/lora/cloud/jobs/hf-jobs-abc/fetch", Obj("""{"delete_adapter":true}""")));
        var model = PeriscopeEngine.DeletesCloudResults("POST", "/lora/cloud/jobs/fireworks-j1/forget", Obj("""{"forget_model":true,"forget_job":1}"""));
        Assert.NotNull(model);
        Assert.Contains("the trained model (forget_model), the job itself (forget_job)", model.Value.Question);
        Assert.Contains("POST /lora/cloud/jobs/fireworks-j1/fetch", model.Value.Question);
        var adapter = PeriscopeEngine.DeletesCloudResults("POST", "/lora/cloud/jobs/hf-jobs-abc/forget/", Obj("""{"delete_adapter":"yes"}"""));
        Assert.Contains("the adapter's repository (delete_adapter)", adapter?.Question);
        // An hf-jobs job forgotten without delete_adapter follows what it was submitted with: asked, and told how to keep it.
        var fallback = PeriscopeEngine.DeletesCloudResults("POST", "/lora/cloud/jobs/hf-jobs-abc/forget", []);
        Assert.Contains("if this job was submitted with delete_adapter", fallback?.Question);
        Assert.Contains("delete_adapter: false", fallback?.Question);

        // Through the tool: a no stops it before Periscope; a plain forget goes straight through.
        const string route = "/lora/cloud/jobs/fireworks-j1/forget";
        var fake = new FakePeriscope(new() { [route] = (200, Obj("""{"deleted":["dataset"],"kept":[],"note":""}""")) });
        var no = new ScriptedAsker(false);
        var declined = await Run(fake.Tool, Args("POST", route, Obj("""{"forget_model":true}""")), no);
        Assert.Single(no.Questions);
        Assert.StartsWith("Error: the user declined deleting the trained results", declined);
        Assert.Empty(fake.Paths);
        var nobody = new ScriptedAsker();
        var plain = await Run(fake.Tool, Args("POST", route, []), nobody);
        Assert.Empty(nobody.Questions);
        Assert.Contains("dataset", plain);
        Assert.Equal([route], fake.Paths);
        Assert.Contains("POST /lora/cloud/jobs/{id}/forget {delete_adapter, forget_model, forget_job}", PeriscopeTool.Specification.Description);
    }

    [Fact]
    public async Task CredentialNamesAreMatchedByWholeWords()
    {
        foreach (var key in new[] { "HF_TOKEN", "TOGETHER_API_KEY", "FIREWORKS_API_KEY", "FIREWORKS_ACCOUNT_ID", "api_key", "apiKey", "APIKey",
                                    "api-key", "apikey", "hfToken", "token", "client_secret", "password", "passwd", "creds", "credentials",
                                    "aws_access_key_id", "ssh_private_key", "Authorization" })
            Assert.True(PeriscopeEngine.NamesCredential(key), key);
        foreach (var key in new[] { "price_per_million_tokens", "max_tokens", "maxTokens", "max_context_length", "flavor", "gpus", "host",
                                    "identity_file", "strict_host_key_checking", "learning_rate", "lora_rank", "binding", "options_sha256",
                                    "endpoint_sha256", "keeps_data_until", "forget_command", "author" })
            Assert.False(PeriscopeEngine.NamesCredential(key), key);
        Assert.Equal(["API", "KEY"], PeriscopeEngine.NameWords("APIKey"));
        Assert.Equal(["PRICE", "PER", "MILLION", "TOKENS"], PeriscopeEngine.NameWords("price_per_million_tokens"));

        // Fireworks' cost option reaches Periscope's plan instead of being refused as a key.
        var body = Obj("""{"recipe":"x","provider":"fireworks","options":{"price_per_million_tokens":0.5,"max_context_length":8192}}""");
        Assert.Null(PeriscopeEngine.HandlesSecrets("POST", "/lora/cloud/plan", body));
        Assert.Null(PeriscopeEngine.HandlesSecrets("POST", "/lora/cloud/submit", body));
        var fake = new FakePeriscope(new() { ["/lora/cloud/plan"] = (200, Obj("""{"supported":true,"estimate":{"usd":1.25}}""")) });
        var output = await Run(fake.Tool, Args("POST", "/lora/cloud/plan", body), new ScriptedAsker());
        Assert.DoesNotContain("refused", output);
        Assert.Equal(["/lora/cloud/plan"], fake.Paths);
    }

    [Fact]
    public async Task TheToolRefusesCloudLoginAndCredentialsOutright()
    {
        var asker = new ScriptedAsker(true, true);
        foreach (var path in new[] { "/lora/cloud/login", "/lora/cloud/login/", "/lora/cloud/%6Cogin", "/lora/cloud/login?provider=together",
                                     "/lora/cloud/providers/together/login", "/lora/cloud/credentials" })
        {
            foreach (var method in new[] { "POST", "GET" })
            {
                var args = Args(method, path, Obj("""{"provider":"together","values":{"TOGETHER_API_KEY":"tgp_v1_secret123"}}"""));
                var output = await Run(Unreachable, args, asker);
                Assert.True(output.StartsWith("Error: refused", StringComparison.Ordinal), $"{method} {path}: {output}");
                Assert.Contains("lora cloud login PROVIDER", output);
                Assert.DoesNotContain("tgp_v1_secret123", output); // the key is never echoed
            }
        }
        // Refused even when Periscope isn't running: nothing to discover, nothing sent.
        var offline = await Run(new PeriscopeTool(discover: () => null), """{"method":"POST","path":"/lora/cloud/login","body":{}}""", asker);
        Assert.StartsWith("Error: refused", offline);
        // A key smuggled into any cloud call's body is refused too, by its name, never its value.
        var smuggled = await Run(Unreachable, """{"method":"POST","path":"/lora/cloud/plan","body":{"recipe":"x","provider":"together","options":{"creds":{"TOGETHER_API_KEY":"tgp_v1_secret123"}}}}""", asker);
        Assert.StartsWith("Error: refused", smuggled);
        Assert.DoesNotContain("tgp_v1_secret123", smuggled);
        Assert.Empty(asker.Questions); // refusals ask nothing: there is nothing the user could approve here

        Assert.NotNull(PeriscopeEngine.HandlesSecrets("POST", "/lora/cloud/submit", Obj("""{"options":{"env":{"HF_TOKEN":"hf_x"}}}""")));
        Assert.Null(PeriscopeEngine.HandlesSecrets("POST", "/lora/cloud/plan", Obj("""{"recipe":"x","provider":"hf-jobs","options":{"flavor":"h200"}}""")));
        Assert.Null(PeriscopeEngine.HandlesSecrets("POST", "/lora/cloud/submit",
            Obj("""{"provider":"together","consent":{"provider":"together","uploads_ok":true,"private_data_ok":false,"binding":{"options_sha256":"ab"}}}"""))); // a plan's consent block isn't mistaken for a credential
        Assert.Null(PeriscopeEngine.HandlesSecrets("POST", "/godot/bench", Obj("""{"max_tokens":3000}"""))); // only cloud calls are scanned
    }

    [Fact]
    public async Task SpellingsTheRequestTidiesUpAreCheckedAsTheRouteTheyBecome()
    {
        // On Windows the request goes out through System.Uri, which turns "\" into "/" and drops "." and ".." segments (also
        // written %2E) before Periscope sees the path: these spellings arrive as the route itself, so the checks read them as it.
        foreach (var path in new[] { "/lora/cloud/./submit", @"/lora/cloud\submit", "/lora/cloud/x/%2E%2E/submit", "/lora/cloud/%2e/submit", @"/lora/cloud/.\submit" })
            Assert.Equal("/lora/cloud/submit", PeriscopeEngine.RoutePath(path));
        Assert.Equal("/export", PeriscopeEngine.RoutePath("/./export"));
        // Everything else reads as on a Mac.
        Assert.Equal("/lora/cloud/submit", PeriscopeEngine.RoutePath("/lora/cloud//%73ubmit/?x=1"));
        Assert.Equal("/lora/cloud/login%", PeriscopeEngine.RoutePath("/lora/cloud/%6Cogin%"));
        Assert.Equal("/packs/café/facts", PeriscopeEngine.RoutePath("/packs/caf%C3%A9/facts"));
        Assert.Equal("/lora/cloud/submit", PeriscopeEngine.RoutePath("lora/cloud/submit"));

        var periscope = Plan(Together);
        Assert.NotNull(PeriscopeEngine.SendsDataOffMachine("POST", "/lora/cloud/./submit", SubmitBody(periscope)));
        Assert.NotNull(PeriscopeEngine.DeletesCloudResults("POST", @"/lora/cloud/jobs/fireworks-j1\forget", Obj("""{"forget_model":true}""")));
        Assert.NotNull(PeriscopeEngine.HandlesSecrets("POST", @"/lora/cloud\login", Obj("""{"provider":"together","value":"tgp_v1_secret123"}""")));

        // Through the tool: an upload spelled with "./" is planned and asked about like any other, and a no sends nothing.
        var fake = Engine(periscope);
        var no = new ScriptedAsker(false);
        var declined = await Run(fake.Tool, Args("POST", "/lora/cloud/./submit", SubmitBody(periscope)), no);
        Assert.Single(no.Questions);
        Assert.StartsWith("Error: the user declined uploading", declined);
        Assert.Equal(["/lora/cloud/plan"], fake.Paths);
        // A key sent to the login route behind a backslash is refused, and a weight change behind "./" asks first.
        var asker = new ScriptedAsker(false);
        var refused = await Run(Unreachable, Args("POST", @"/lora/cloud\login", Obj("""{"provider":"together","value":"tgp_v1_secret123"}""")), asker);
        Assert.StartsWith("Error: refused", refused);
        Assert.DoesNotContain("tgp_v1_secret123", refused);
        var export = new FakePeriscope(new() { ["/./export"] = (200, Obj("""{"ok":true}""")) });
        Assert.StartsWith("Error: the user declined.", await Run(export.Tool, Args("POST", "/./export", Obj("""{"name":"mine"}""")), asker));
        Assert.Contains("changes a model's weights", Assert.Single(asker.Questions));
        Assert.Empty(export.Paths);
    }

    [Fact]
    public async Task WeightChangesAskAndAJobIsWaitedFor()
    {
        // A merge asks first; a no never reaches Periscope.
        var fake = new FakePeriscope(new()
        {
            ["/strands/s1/apply"] = (200, Obj("""{"ok":true}""")),
            ["/packs/godot/compile"] = (200, Obj("""{"id":"j1","done":false}""")),
            ["/jobs/j1"] = (200, Obj("""{"id":"j1","done":true,"result":{"verdict":{"keep":true}}}""")),
        });
        var no = new ScriptedAsker(false);
        Assert.StartsWith("Error: the user declined.", await Run(fake.Tool, Args("POST", "/strands/s1/apply", Obj("""{"mode":"merge"}""")), no));
        Assert.Contains("changes a model's weights", no.Questions[0]);
        Assert.Empty(fake.Paths);
        // Live is reversible: no question.
        var nobody = new ScriptedAsker();
        await Run(fake.Tool, Args("POST", "/strands/s1/apply", Obj("""{"mode":"live"}""")), nobody);
        Assert.Empty(nobody.Questions);
        // wait: the job is polled until it says done, and its answer is what the model reads.
        var compiled = await Run(fake.Tool, """{"method":"POST","path":"/packs/godot/compile","body":{"steps":40},"wait":30}""", nobody);
        Assert.Contains("\"keep\": true", compiled);
        Assert.Equal(["/strands/s1/apply", "/packs/godot/compile", "/jobs/j1"], fake.Paths);
        // An error from Periscope is said as one.
        Assert.StartsWith("Error (HTTP 404):", await Run(fake.Tool, """{"method":"GET","path":"/nowhere"}""", nobody));
    }

    [Fact]
    public async Task ACallGivenUpOnWhileTheUserThoughtAsksNothingMoreAndSendsNothing()
    {
        // The engine let the call go (Stop, or its time limit) while the upload question was up: the user's late yes brings no
        // second question about book text, and nothing is uploaded.
        var books = Plan("This uploads 1 file (including text from 1 book you own) to Together AI. It stays there until you run forget.",
            privateData: true, books: ["Godot Recipes (my copy)"]);
        var fake = Engine(books);
        using var stop = new CancellationTokenSource();
        var questions = new List<string>();
        PermissionGate lateYes = (_, _, detail) =>
        {
            questions.Add(detail);
            stop.Cancel();
            return Task.FromResult(true);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fake.Tool.RunAsync(Args("POST", "/lora/cloud/submit", SubmitBody(books, privateDataOk: true)), lateYes, stop.Token));
        Assert.Single(questions);
        Assert.Equal(["/lora/cloud/plan"], fake.Paths);
    }

    [Fact]
    public async Task AWaitForAJobComesOnTopOfTheToolTimeLimit()
    {
        // The engine stops a call at its time limit (one second here): a call that asked to wait ten seconds for its job gets
        // those ten on top, so a job that finishes after a second and a half is still answered, not "tool timed out".
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var tool = new PeriscopeTool(() => new PeriscopeEngine.Info(1, 0, null), (_, _, path, _, _) =>
        {
            var done = path == "/jobs/j1" && clock.Elapsed > TimeSpan.FromSeconds(1.5);
            return Task.FromResult((200, Encoding.UTF8.GetBytes($$"""{"id":"j1","done":{{(done ? "true" : "false")}}}""")));
        }) { JobPoll = TimeSpan.FromMilliseconds(50) };
        var call = new ToolCall("c1", PeriscopeTool.ToolName, """{"method":"POST","path":"/packs/godot/compile","body":{"steps":40},"wait":10}""");
        var client = new ScriptedClient(Turn.Calling(call), new Turn("done"));
        var engine = new Engine(client, new ToolRegistry([tool]), "system",
            new EngineConfig("test") { MaxIterations = 5, ToolTimeout = TimeSpan.FromSeconds(1) },
            _temp.Path, new PermissionPolicy(PermissionPreset.FullAccess, _temp.Path), Gates.Allow);
        var result = await engine.RunAsync([], "compile the pack");
        Assert.Contains("\"done\": true", result.Messages[2].Content);

        var five = TimeSpan.FromMinutes(5);
        Assert.Equal(five, PeriscopeTool.Watchdog(PeriscopeTool.ToolName, """{"method":"GET","path":"/status"}""", five));
        Assert.Equal(five + TimeSpan.FromSeconds(PeriscopeTool.MaxWait), PeriscopeTool.Watchdog(PeriscopeTool.ToolName, """{"wait":99999}""", five));
        Assert.Equal(five, PeriscopeTool.Watchdog("read_file", """{"wait":600}""", five));
        Assert.Equal(Timeout.InfiniteTimeSpan, PeriscopeTool.Watchdog(PeriscopeTool.ToolName, """{"wait":60}""", Timeout.InfiniteTimeSpan));
    }
}
