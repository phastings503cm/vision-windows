using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Vision.Core.Tests;

/// <summary>Knowledge packs: the plain files Vision and Periscope share (<c>knowledge-pack/1</c>). Ported from
/// KnowledgePacksTests.swift.</summary>
public sealed class KnowledgePacksTests : IDisposable
{
    private readonly ToolTestContext _tools = new();
    private string Root => Path.Combine(_tools.Root.Path, "packs");

    public void Dispose() => _tools.Dispose();

    private static JsonObject Obj(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Fact]
    public void CreateAddDedupeAndConfirm()
    {
        var pack = KnowledgePacks.Create("Godot 4!", [Root]);
        Assert.Equal("godot-4", pack.Slug);
        Assert.Equal(1, pack.Version);
        var mine = pack.AddFacts([Obj("""{"subject":"CharacterBody2D","relation":"replaces","object":"KinematicBody2D","statement":"In Godot 4, CharacterBody2D replaces KinematicBody2D."}""")], "user");
        Assert.Equal("confirmed", KnowledgeJson.Str(mine[0], "status")); // the user's own facts are confirmed
        // The same subject/relation/object again (any case, spacing) is the same fact.
        var again = pack.AddFacts([Obj("""{"subject":"characterbody2d ","relation":"Replaces","object":"kinematicbody2d"}""")], "teacher");
        Assert.Equal(KnowledgeJson.Str(mine[0], "id"), KnowledgeJson.Str(again[0], "id"));
        var proposed = pack.AddFacts([Obj("""{"statement":"Godot 4 uses await instead of yield."}""")], "teacher");
        Assert.Equal("proposed", KnowledgeJson.Str(proposed[0], "status")); // a teacher's facts wait for the user
        Assert.Single(pack.Facts()); // only confirmed facts count
        Assert.Equal(1, pack.Summary().ProposedFacts);
        Assert.Equal(1, pack.SetStatus("confirmed", [KnowledgeJson.Str(proposed[0], "id")]));
        Assert.Equal(2, pack.Facts().Count);
        Assert.True(pack.Version > 3); // every change bumps the version
        // Reopened from disk, everything is there.
        var reopened = KnowledgePacks.Find("Godot 4!", [Root]);
        Assert.NotNull(reopened);
        Assert.Equal(2, reopened.Facts().Count);
        Assert.Equal(reopened.Version, (reopened.Meta["history"] as JsonArray)?.Count);
        // A fact needs a statement or a full triple.
        Assert.Throws<KnowledgePackException>(() => pack.AddFacts([Obj("""{"subject":"x"}""")], "user"));
    }

    /// <summary>Periscope (Python) writes fields Vision doesn't know: they survive Vision's writes.</summary>
    [Fact]
    public void FieldsFromPeriscopeRoundTrip()
    {
        var dir = Path.Combine(Root, "from-python");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "pack.json"),
            """{"format": "knowledge-pack/1", "id": "8f2c1a7e90", "slug": "from-python", "name": "From Python", "version": 7, "teacher": {"base_url": "http://127.0.0.1:8337/v1", "model": "big"}, "history": []}""");
        File.WriteAllText(Path.Combine(dir, "facts.jsonl"),
            """{"id": "f-1", "subject": "A", "relation": "is", "object": "B", "statement": "A is B.", "status": "confirmed", "source": {"kind": "pdf", "ref": "doc.pdf", "page": 3}, "custom_note": "kept", "valid_to": "2001-01-01"}""" + "\n");
        var pack = new KnowledgePack(dir);
        Assert.Empty(pack.Facts()); // a fact past its valid_to is not served
        pack.AddFacts([Obj("""{"statement":"C is D."}""")], "user");
        var raw = File.ReadAllText(Path.Combine(dir, "facts.jsonl"));
        Assert.Contains("\"custom_note\":\"kept\"", raw);
        Assert.Contains("\"ref\":\"doc.pdf\"", raw); // slashes and text as they are, keys sorted
        var meta = File.ReadAllText(Path.Combine(dir, "pack.json"));
        Assert.Contains("\"teacher\"", meta); // pack.json keeps Periscope's teacher setting
        Assert.Contains("\"version\": 8", meta);
        Assert.DoesNotContain("\r", meta + raw);
        Assert.EndsWith("}\n", meta);
    }

    [Fact]
    public void SupersededFactsAreNotServed()
    {
        var pack = KnowledgePacks.Create("P", [Root]);
        var old = pack.AddFacts([Obj("""{"statement":"The API key header is X-Key."}""")], "user");
        pack.AddFacts([new JsonObject { ["statement"] = "The API key header is Authorization.", ["supersedes"] = new JsonArray(KnowledgeJson.Str(old[0], "id")) }], "user");
        Assert.Equal(["The API key header is Authorization."], pack.Facts().Select(f => KnowledgeJson.Str(f, "statement")));
    }

    [Fact]
    public void BehavioursDedupe()
    {
        var pack = KnowledgePacks.Create("B", [Root]);
        JsonObject Rec() => Obj("""{"turns":[["user","make the player jump"]],"accepted":"Use velocity.y = JUMP_VELOCITY."}""");
        Assert.Single(pack.AddBehaviours([Rec()]));
        Assert.Empty(pack.AddBehaviours([Rec()]));
        Assert.Equal("confirmed", KnowledgeJson.Str(pack.Behaviours()[0], "status"));
        Assert.Throws<KnowledgePackException>(() => pack.AddBehaviours([Obj("""{"turns":[["user","q"]]}""")]));
    }

    [Fact]
    public void TheSameFactByPeriscopesRule()
    {
        // Periscope's dedupe: the triple only when all three parts are there, else the statement — a partial triple must not
        // merge two different facts.
        var pack = KnowledgePacks.Create("Rule", [Root]);
        var first = pack.AddFacts([Obj("""{"subject":"Spark","statement":"The Spark has 128 GB."}""")], "user");
        var second = pack.AddFacts([Obj("""{"subject":"Spark","statement":"The Spark runs Ubuntu."}""")], "user");
        Assert.NotEqual(KnowledgeJson.Str(first[0], "id"), KnowledgeJson.Str(second[0], "id"));
        var same = pack.AddFacts([Obj("""{"statement":"the spark  has 128 gb."}""")], "user");
        Assert.Equal(KnowledgeJson.Str(first[0], "id"), KnowledgeJson.Str(same[0], "id"));
        Assert.Equal(2, pack.Facts().Count);
    }

    [Fact]
    public void RetrievalBlock()
    {
        List<JsonObject> facts =
        [
            Obj("""{"statement":"In Godot 4, CharacterBody2D replaces KinematicBody2D.","subject":"CharacterBody2D","aliases":["KinematicBody2D"],"source":{"kind":"pdf","ref":"godot.pdf","page":12}}"""),
            Obj("""{"statement":"Godot 4 uses await instead of yield.","subject":"await","source":{"kind":"note"}}"""),
            Obj("""{"statement":"The Spark has 128 GB of unified memory.","subject":"Spark"}"""),
        ];
        var index = new KnowledgeIndex(facts);
        var hits = index.Search("How do I move a KinematicBody2D in Godot 4?");
        Assert.Equal("In Godot 4, CharacterBody2D replaces KinematicBody2D.", hits[0].Statement);
        var block = index.FactsBlock("kinematicbody2d movement", packName: "Godot 4");
        Assert.StartsWith("Known facts (pack Godot 4):\n- In Godot 4, CharacterBody2D replaces KinematicBody2D. [godot.pdf p.12]", block);
        Assert.Equal("", index.FactsBlock("pasta recipes", packName: "Godot 4")); // nothing matching, nothing added
        Assert.Empty(new KnowledgeIndex([]).Search("anything"));
    }

    [Fact]
    public async Task AddToolProposesUnlessConfirmedAndMakesThePack()
    {
        var tool = new KnowledgeAddTool([Root], "My Knowledge", "chat-1", "big-model");
        var output = await _tools.Output(tool, """{"facts":[{"statement":"Our build uses Godot 4.4.","quote":"we're on Godot 4.4"}],"behaviour":{"question":"jump?","accepted":"velocity.y = JUMP_VELOCITY"}}""");
        Assert.Contains("proposed", output);
        var pack = KnowledgePacks.Find("My Knowledge", [Root]);
        Assert.NotNull(pack);
        var fact = pack.AllFacts()[0];
        Assert.Equal("proposed", KnowledgeJson.Str(fact, "status"));
        Assert.Equal("we're on Godot 4.4", KnowledgeJson.Str(fact["source"] as JsonObject, "span"));
        Assert.Equal("chat-1", KnowledgeJson.Str(fact["source"] as JsonObject, "ref"));
        Assert.False(fact.ContainsKey("quote"));
        Assert.Equal("proposed", KnowledgeJson.Str(pack.AllBehaviours()[0], "status"));
        var confirmed = await _tools.Output(tool, """{"pack":"My Knowledge","facts":[{"statement":"The game is called Moss."}],"confirmed":true}""");
        Assert.Contains("confirmed", confirmed);
        Assert.Equal(["The game is called Moss."], pack.Facts().Select(f => KnowledgeJson.Str(f, "statement")));
        Assert.StartsWith("Error", await _tools.Output(tool, "{}"));
    }

    [Fact]
    public async Task SearchToolListsAndFinds()
    {
        var search = new KnowledgeSearchTool([Root]);
        Assert.Contains("no knowledge packs", await _tools.Output(search, "{}"));
        var pack = KnowledgePacks.Create("Godot 4", [Root]);
        pack.AddFacts([Obj("""{"statement":"In Godot 4, CharacterBody2D replaces KinematicBody2D.","subject":"CharacterBody2D"}""")], "user");
        Assert.Contains("Godot 4 (godot-4): 1 confirmed facts", await _tools.Output(search, """{"query":""}"""));
        var hit = await _tools.Output(search, """{"query":"KinematicBody2D"}""");
        Assert.Contains("CharacterBody2D replaces", hit);
        Assert.Contains("confirmed]", hit); // the fact's id and status, so the user can be told which to confirm
        Assert.StartsWith("Error", await _tools.Output(search, """{"query":"x","pack":"nope"}"""));
    }

    [Fact]
    public void TheToolsReadTheFoldersWhenTheyRun()
    {
        // The app hands the tools the setting, read at each call: a folder changed in Settings applies to the next call.
        var folder = Root;
        var search = new KnowledgeSearchTool(() => [folder]);
        KnowledgePacks.Create("First", [Root]);
        Assert.Contains("First", search.Execute("{}"));
        folder = Path.Combine(_tools.Root.Path, "elsewhere");
        Assert.Contains("no knowledge packs", search.Execute("{}"));
    }

    [Fact]
    public void PacksFolderVariableListsFoldersTheWindowsWay()
    {
        var a = Path.Combine(_tools.Root.Path, "a");
        var b = Path.Combine(_tools.Root.Path, "b");
        var roots = KnowledgePacks.DefaultRoots(new Dictionary<string, string?> { [KnowledgePacks.FoldersVariable] = a + Path.PathSeparator + b });
        Assert.Equal([a, b], roots);
        var home = KnowledgePacks.DefaultRoots(new Dictionary<string, string?>());
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "KnowledgePacks"), Assert.Single(home));
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "packs"),
            KnowledgePacks.ExpandPath("~" + Path.DirectorySeparatorChar + "packs"));
    }

    [Fact]
    public void PeriscopeDiscoveryAndWeightGuard()
    {
        Directory.CreateDirectory(Root);
        var file = Path.Combine(Root, "engine.json");
        Assert.Null(PeriscopeEngine.Discover(file)); // no file, no engine
        File.WriteAllText(file, $$"""{"port": 8977, "pid": {{Environment.ProcessId}}, "data_dir": "C:\\x"}""");
        Assert.Equal(8977, PeriscopeEngine.Discover(file)?.Port);
        File.WriteAllText(file, """{"port": 8977, "pid": 2147483632}""");
        Assert.Null(PeriscopeEngine.Discover(file)); // a stale file from a stopped engine is ignored
        File.WriteAllText(file, """{"port": 99999}""");
        Assert.Null(PeriscopeEngine.Discover(file));
        Assert.True(PeriscopeEngine.ChangesWeights("POST", "/export", null));
        Assert.True(PeriscopeEngine.ChangesWeights("POST", "/strands/abc/apply", Obj("""{"mode":"merge"}""")));
        Assert.False(PeriscopeEngine.ChangesWeights("POST", "/strands/abc/apply", Obj("""{"mode":"live"}""")));
        Assert.False(PeriscopeEngine.ChangesWeights("GET", "/export", null));
        Assert.False(PeriscopeEngine.ChangesWeights("POST", "/packs/x/score", null));
        Assert.True(PeriscopeEngine.ChangesWeights("POST", "/packs/x/promote", null)); // promote writes a model
        Assert.False(PeriscopeEngine.ChangesWeights("POST", "/packs/x/compile", null)); // compile is reversible (a live strand)
    }

    [Fact]
    public void TheDiscoveryFileIsInTheProfileFolderOrWhereTheVariableSays()
    {
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".periscope", "engine.json"),
            PeriscopeEngine.DiscoveryFile(new Dictionary<string, string?>()));
        var custom = Path.Combine(Root, "other.json");
        Assert.Equal(custom, PeriscopeEngine.DiscoveryFile(new Dictionary<string, string?> { [PeriscopeEngine.DiscoveryVariable] = custom }));
    }

    [Fact]
    public async Task PeriscopeToolRefusesOddPathsAndNoEngine()
    {
        var tool = new PeriscopeTool(discover: () => null);
        Assert.StartsWith("Error", await _tools.Output(tool, """{"method":"GET","path":"http://evil/x"}"""));
        Assert.StartsWith("Error", await _tools.Output(tool, """{"method":"GET","path":"/../x"}"""));
        Assert.StartsWith("Error: method is GET or POST", await _tools.Output(tool, """{"method":"DELETE","path":"/packs"}"""));
        Assert.Contains("isn't running", await _tools.Output(tool, """{"method":"GET","path":"/status"}"""));
    }

    [Fact]
    public void SlashCommands()
    {
        Assert.Equal(new SlashCommand.Teach("The game is called Moss."), SlashCommand.Parse("/teach The game is called Moss."));
        Assert.Equal(new SlashCommand.Teach(null), SlashCommand.Parse("/teach"));
        Assert.Equal(new SlashCommand.Packs("use Godot 4"), SlashCommand.Parse("/packs use Godot 4"));
        Assert.Equal(new SlashCommand.Packs(null), SlashCommand.Parse("/knowledge"));
        Assert.Equal(new SlashCommand.Periscope("on"), SlashCommand.Parse("/periscope on"));
        Assert.Equal(new SlashCommand.Periscope(null), SlashCommand.Parse("/capture"));
        foreach (var usage in new[] { "/periscope", "/teach", "/packs", "/workshop" })
            Assert.Contains(SlashCommand.Catalog, c => c.Usage.Split(' ')[0] == usage);
    }

    [Fact]
    public void AStaleProcessIdIsNotAlive()
    {
        Assert.True(PeriscopeEngine.ProcessAlive(Environment.ProcessId));
        using var current = Process.GetCurrentProcess();
        Assert.True(PeriscopeEngine.ProcessAlive(current.Id));
        Assert.False(PeriscopeEngine.ProcessAlive(2147483632));
    }
}
