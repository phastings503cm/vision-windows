using System.Text.Json.Nodes;

namespace Vision.Core.Tests;

/// <summary>Vision's retrieval must show a model exactly what Periscope's does (packs/retrieval.py): these cases were produced
/// by Periscope's <c>facts_block</c> and are checked character for character. Ported from KnowledgeRetrievalParityTests.swift,
/// golden data unchanged.</summary>
public sealed class KnowledgeRetrievalParityTests
{
    private const string Golden = """
        {"facts": [{"statement": "In Godot 4, CharacterBody2D replaces KinematicBody2D.", "subject": "CharacterBody2D", "aliases": ["KinematicBody2D"], "object": "KinematicBody2D", "source": {"kind": "pdf", "ref": "godot.pdf", "page": 12}}, {"statement": "Godot 4 uses await instead of yield.", "subject": "await", "object": "yield", "source": {"kind": "note"}}, {"statement": "The DGX Spark has 128 GB of unified memory.", "subject": "DGX Spark", "aliases": ["Spark"], "source": {"kind": "chat", "ref": "chat-7"}}, {"statement": "move_and_slide() takes no arguments in Godot 4.", "subject": "move_and_slide", "source": {"ref": "notes.md", "page": 0}}, {"statement": "Qwen4  35B-A3B has\n40 layers.", "subject": "Qwen4", "aliases": "Qwen 4"}, {"statement": "   ", "subject": "Godot", "aliases": ["Godot 4", "KinematicBody2D"], "source": {"ref": "empty.md"}}], "cases": [["How do I move a KinematicBody2D in Godot 4?", "Known facts (pack Godot 4):\n- In Godot 4, CharacterBody2D replaces KinematicBody2D. [godot.pdf p.12]\n- move_and_slide() takes no arguments in Godot 4. [notes.md p.0]\n- Godot 4 uses await instead of yield.\n- Qwen4 35B-A3B has 40 layers."], ["how much memory does a DGX Spark have", "Known facts (pack Godot 4):\n- The DGX Spark has 128 GB of unified memory. [chat-7]"], ["why does move_and_slide(velocity) fail?", "Known facts (pack Godot 4):\n- move_and_slide() takes no arguments in Godot 4. [notes.md p.0]"], ["tell me about qwen 4", "Known facts (pack Godot 4):\n- Qwen4 35B-A3B has 40 layers.\n- In Godot 4, CharacterBody2D replaces KinematicBody2D. [godot.pdf p.12]\n- Godot 4 uses await instead of yield.\n- move_and_slide() takes no arguments in Godot 4. [notes.md p.0]"], ["pasta recipes", ""], ["Godot", "Known facts (pack Godot 4):\n- In Godot 4, CharacterBody2D replaces KinematicBody2D. [godot.pdf p.12]\n- Godot 4 uses await instead of yield.\n- move_and_slide() takes no arguments in Godot 4. [notes.md p.0]"], ["Spark", "Known facts (pack Godot 4):\n- The DGX Spark has 128 GB of unified memory. [chat-7]"], ["Ünïcödé ＫｉｎｅｍａｔｉｃＢｏｄｙ２Ｄ", "Known facts (pack Godot 4):\n- In Godot 4, CharacterBody2D replaces KinematicBody2D. [godot.pdf p.12]"]]}
        """;

    [Fact]
    public void BlocksMatchPeriscopeExactly()
    {
        var golden = (JsonObject)JsonNode.Parse(Golden)!;
        var facts = ((JsonArray)golden["facts"]!).Select(f => (JsonObject)f!).ToList();
        var cases = ((JsonArray)golden["cases"]!).Select(c => ((JsonArray)c!).Select(s => (string)s!).ToList()).ToList();
        var index = new KnowledgeIndex(facts);
        Assert.Equal(8, cases.Count);
        foreach (var c in cases) Assert.True(c[1] == index.FactsBlock(c[0], 6, "Godot  4"), $"query: {c[0]}\nexpected:\n{c[1]}\ngot:\n{index.FactsBlock(c[0], 6, "Godot  4")}");
    }

    [Fact]
    public void TheWordsArePeriscopesWords()
    {
        // NFKC first (fullwidth letters are letters), "_" and punctuation split words, stopwords go.
        Assert.Equal(["move", "slide", "velocity", "fail"], KnowledgeIndex.Tokens("why does move_and_slide(velocity) fail?"));
        Assert.Equal(["kinematicbody2d"], KnowledgeIndex.Tokens("ＫｉｎｅｍａｔｉｃＢｏｄｙ２Ｄ"));
        Assert.Empty(KnowledgeIndex.Tokens("what is the"));
    }
}

/// <summary>The same fact, by Periscope's rule: the triple when all three parts are there, else the statement.</summary>
public sealed class KnowledgeFactKeyTests
{
    [Fact]
    public void FactKeyMatchesPeriscope()
    {
        Assert.Equal("a|is|b", KnowledgePacks.FactKey(new JsonObject { ["subject"] = "A", ["relation"] = "is", ["object"] = "B" }));
        Assert.Equal("s:a is big.", KnowledgePacks.FactKey(new JsonObject { ["subject"] = "A", ["statement"] = "A is  big." }));
        Assert.Equal("", KnowledgePacks.FactKey([]));
    }
}
