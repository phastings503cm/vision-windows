using System.IO;
using System.Text.Json.Nodes;
using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>Teaching from a chat (Vision for macOS 0.24): an answer goes into the default pack with the question it answered;
/// /teach adds a fact or has the model propose them; /packs lists, makes and picks packs; every turn gets the facts that match
/// its message; the model gets the knowledge tools, and the periscope tool while Periscope runs; /workshop runs the Model
/// Workshop. Ported from KnowledgeTransportTests.swift, with the host behaviour the Mac covers by hand.</summary>
public sealed class KnowledgeHostTests : RunControlHarness
{
    private string Packs => Path.Combine(Dir, "packs");

    private void UsePacks(AppConfig config) => config.KnowledgeFolder = Packs;

    private static List<string> Notes(SessionVM vm) => Texts(vm, MessageRole.Notice);

    [Fact]
    public void TurnsBeforeAnAnswer()
    {
        List<LlmMessage> transcript =
        [
            LlmMessage.User("make the player jump"),
            LlmMessage.Assistant("", [new ToolCall("1", "read_file", "{}")]),
            LlmMessage.ToolOutput("1", "read_file", "extends CharacterBody2D"),
            LlmMessage.Assistant("Use velocity.y = JUMP_VELOCITY."),
            LlmMessage.User("thanks"),
        ];
        var turns = AgentHost.TurnsBefore(" Use velocity.y = JUMP_VELOCITY. ", transcript);
        Assert.NotNull(turns);
        var turn = Assert.Single(turns); // tool steps are left out; the question is kept
        Assert.Equal(["user", "make the player jump"], turn);
        Assert.Null(AgentHost.TurnsBefore("something never said", transcript));
        // Picture messages a tool produced aren't the person's words.
        List<LlmMessage> pictures =
        [
            LlmMessage.User("what's on screen?"),
            new(Vision.Core.MessageRole.User, "[1 image(s) captured by screenshot]") { ImageSource = "screenshot" },
            LlmMessage.Assistant("A login form."),
        ];
        Assert.Equal(["user", "what's on screen?"], Assert.Single(AgentHost.TurnsBefore("A login form.", pictures)!));
    }

    [Fact]
    public void TeachAnswerAddsABehaviourToTheDefaultPack() => Run(async host =>
    {
        var vm = Chat(host);
        vm.AppendMessage(MessageRole.User, "how do I jump?");
        vm.AppendMessage(MessageRole.Assistant, "Set velocity.y, then move_and_slide().");
        var note = await host.TeachAnswerAsync("Set velocity.y, then move_and_slide().", vm.Id);
        Assert.StartsWith("Taught", note);
        Assert.Contains("Knowledge Packs (Ctrl+Shift+J)", note);
        var pack = KnowledgePacks.Find(AppConfig.DefaultKnowledgePack, host.Config.KnowledgeRoots);
        Assert.NotNull(pack);
        var behaviour = Assert.Single(pack.Behaviours());
        Assert.Equal("Set velocity.y, then move_and_slide().", KnowledgeJson.Str(behaviour, "accepted"));
        Assert.Equal("""[["user","how do I jump?"]]""", behaviour["turns"]!.ToJsonString());
        Assert.Equal(vm.Id, KnowledgeJson.Str(behaviour["source"] as JsonObject, "ref"));
        Assert.Contains(note, Notes(vm));
        // Twice is once.
        Assert.Contains("already", await host.TeachAnswerAsync("Set velocity.y, then move_and_slide().", vm.Id));
        // An answer the chat never gave adds nothing.
        Assert.StartsWith("Couldn't find the question", await host.TeachAnswerAsync("never said", vm.Id));
    }, UsePacks);

    [Fact]
    public void TeachCommandAddsAConfirmedFact() => Run(async host =>
    {
        var vm = Chat(host);
        host.Send("/teach The game is called Moss.", vm.Id);
        await WaitUntil("the fact is taught", () => Notes(vm).Any(n => n.StartsWith("Taught", StringComparison.Ordinal)));
        var pack = KnowledgePacks.Find(AppConfig.DefaultKnowledgePack, host.Config.KnowledgeRoots);
        Assert.Equal(["The game is called Moss."], pack!.Facts().Select(f => KnowledgeJson.Str(f, "statement")));
        Assert.Empty(Server.Seen); // a fact is added without asking the model
    }, UsePacks);

    [Fact]
    public void ChatsGetMatchingFacts() => Run(host =>
    {
        var pack = KnowledgePacks.Create("Game", host.Config.KnowledgeRoots);
        pack.AddFacts([new JsonObject { ["statement"] = "The game is called Moss.", ["subject"] = "game" }], "user");
        pack.AddFacts([new JsonObject { ["statement"] = "Proposed only: the studio is Fern.", ["subject"] = "studio" }], "teacher");
        var block = host.KnowledgeContext("what is the game called?");
        Assert.Contains("Known facts (pack Game):\n- The game is called Moss.", block);
        Assert.StartsWith(AgentHost.KnowledgeHeader, block);
        Assert.EndsWith("\n\n---\n\n", block);
        Assert.DoesNotContain("Fern", host.KnowledgeContext("who is the studio?")); // proposed facts aren't served
        Assert.Equal("", host.KnowledgeContext("(Automatic — not from the user.) game"));
        host.Config.KnowledgeInChats = false;
        Assert.Equal("", host.KnowledgeContext("what is the game called?"));
        return Task.CompletedTask;
    }, UsePacks);

    [Fact]
    public void TheModelSeesTheMatchingFactsAndTheChatShowsWhatWasTyped() => Run(async host =>
    {
        var pack = KnowledgePacks.Create("Game", host.Config.KnowledgeRoots);
        pack.AddFacts([new JsonObject { ["statement"] = "The game is called Moss.", ["subject"] = "game" }], "user");
        var vm = Chat(host);
        host.Send("what is the game called?", vm.Id);
        await WaitUntil("the turn ends", () => Server.Seen.Count >= 1 && !vm.Running);
        var sent = Server.Seen[0].LastUser;
        Assert.Contains("Known facts (pack Game):\n- The game is called Moss.", sent);
        Assert.EndsWith("what is the game called?", sent.TrimEnd());
        Assert.Equal("what is the game called?", Texts(vm, MessageRole.User).Single());
    }, UsePacks);

    [Fact]
    public void TheModelGetsTheKnowledgeToolsAndPeriscopeWhileItRuns() => Run(async host =>
    {
        var running = false;
        host.PeriscopeRunning = () => running;
        var vm = Chat(host);
        host.Send("hello", vm.Id);
        await WaitUntil("the first turn ends", () => Server.Seen.Count >= 1 && !vm.Running);
        var tools = Server.Seen[^1].ToolNames ?? [];
        Assert.Contains(KnowledgeSearchTool.ToolName, tools);
        Assert.Contains(KnowledgeAddTool.ToolName, tools);
        Assert.DoesNotContain(PeriscopeTool.ToolName, tools);
        // Periscope started: the next turn has its tool.
        running = true;
        host.Send("again", vm.Id);
        await WaitUntil("the second turn ends", () => Server.Seen.Count >= 2 && !vm.Running);
        Assert.Contains(PeriscopeTool.ToolName, Server.Seen[^1].ToolNames ?? []);
    }, UsePacks);

    [Fact]
    public void PlanOnlyChatsCanReadThePacksButNotAddToThem() => Run(async host =>
    {
        var vm = host.NewSession(Project(), PermissionPreset.Plan);
        host.Send("hello", vm.Id);
        await WaitUntil("the turn ends", () => Server.Seen.Count >= 1 && !vm.Running);
        var tools = Server.Seen[^1].ToolNames ?? [];
        Assert.Contains(KnowledgeSearchTool.ToolName, tools);
        Assert.DoesNotContain(KnowledgeAddTool.ToolName, tools);
    }, UsePacks);

    [Fact]
    public void ABareTeachHasTheModelProposeWhatToKeep() => Run(async host =>
    {
        var vm = Chat(host);
        host.Send("/teach", vm.Id);
        await WaitUntil("the teacher turn ends", () => Server.Seen.Count >= 1 && !vm.Running);
        var sent = Server.Seen[0].LastUser;
        Assert.StartsWith("(Automatic — from the user's /teach.)", sent);
        Assert.Contains($"knowledge_add to the pack “{AppConfig.DefaultKnowledgePack}”", sent);
        Assert.Contains("Knowledge Packs (Ctrl+Shift+J)", sent);
        Assert.Equal("/teach", Texts(vm, MessageRole.User).Single());
    }, UsePacks);

    [Fact]
    public void PacksAreListedMadeAndPicked() => Run(async host =>
    {
        var opened = 0;
        host.OpenKnowledgePacks = () => opened++;
        var vm = Chat(host);
        host.Send("/packs", vm.Id);
        await WaitUntil("the empty list", () => Notes(vm).Any(n => n.StartsWith("No knowledge packs yet", StringComparison.Ordinal)));
        Assert.Equal(0, opened); // nothing to show yet

        host.Send("/packs new Godot 4", vm.Id);
        await WaitUntil("the new pack", () => Notes(vm).Any(n => n.StartsWith("Made the knowledge pack “Godot 4”", StringComparison.Ordinal)));
        Assert.Equal("Godot 4", host.Config.KnowledgeDefaultPack); // a new pack is the one /teach adds to

        KnowledgePacks.Create("Moss", host.Config.KnowledgeRoots);
        host.Send("/packs use moss", vm.Id);
        await WaitUntil("the default moves", () => host.Config.KnowledgeDefaultPack == "Moss");
        host.Send("/packs use nothing-like-it", vm.Id);
        await WaitUntil("no such pack", () => Notes(vm).Any(n => n.StartsWith("There's no pack named “nothing-like-it”", StringComparison.Ordinal)));

        host.Send("/packs", vm.Id);
        await WaitUntil("the list", () => Notes(vm).Any(n => n.StartsWith("Your knowledge packs", StringComparison.Ordinal)));
        var list = Notes(vm).Last(n => n.StartsWith("Your knowledge packs", StringComparison.Ordinal));
        Assert.Contains("- **Moss**: 0 facts, 0 behaviours ← default", list);
        Assert.Contains("- **Godot 4**", list);
        Assert.Equal(1, opened); // a bare /packs opens the window when there are packs
        host.Send("/packs show", vm.Id);
        Assert.Equal(2, opened);
        Assert.Empty(Server.Seen);
    }, UsePacks);

    [Fact]
    public void WorkshopRunsTheModelWorkshopSkill() => Run(async host =>
    {
        var vm = Chat(host);
        host.Send(@"/workshop C:\models\qwen.gguf using the pack “Godot 4”", vm.Id);
        await WaitUntil("the workshop turn ends", () => Server.Seen.Count >= 1 && !vm.Running);
        var sent = Server.Seen[0].LastUser;
        Assert.Contains("The user ran the skill “model-workshop” with: C:\\models\\qwen.gguf using the pack “Godot 4”", sent);
        Assert.Contains("# The flow", sent);
        Assert.Equal(@"/model-workshop C:\models\qwen.gguf using the pack “Godot 4”", Texts(vm, MessageRole.User).Single());
    }, UsePacks);

    [Fact]
    public void TheKnowledgeSettingsAreKeptAndAnOlderFileStillLoads()
    {
        var path = Path.Combine(Dir, "settings.json");
        var config = new AppConfig(path);
        Assert.False(config.PeriscopeCapture); // capture is off until the user turns it on
        Assert.True(config.KnowledgeInChats);
        Assert.True(config.KnowledgeFromAccepts);
        Assert.Equal(AppConfig.DefaultKnowledgePack, config.KnowledgeDefaultPack);
        config.SaveNow();
        Assert.DoesNotContain("\"knowledge\"", File.ReadAllText(path)); // nothing written while every one is at its default

        config.PeriscopeCapture = true;
        config.PeriscopeFolder = Path.Combine(Dir, "captures");
        config.KnowledgeFolder = Packs;
        config.KnowledgeDefaultPack = "Godot 4";
        config.KnowledgeInChats = false;
        config.KnowledgeFromAccepts = false;
        config.SaveNow();
        var again = new AppConfig(path);
        Assert.True(again.PeriscopeCapture);
        Assert.Equal(Path.Combine(Dir, "captures"), again.PeriscopeCaptureFolder);
        Assert.Equal([Packs], again.KnowledgeRoots);
        Assert.Equal("Godot 4", again.DefaultPackName);
        Assert.False(again.KnowledgeInChats);
        Assert.False(again.KnowledgeFromAccepts);

        // Blank folders mean the defaults: the data folder's periscope-captures and the user's KnowledgePacks.
        again.PeriscopeFolder = " ";
        again.KnowledgeFolder = "";
        Assert.Equal(PeriscopeCapture.DefaultFolder, again.PeriscopeCaptureFolder);
        Assert.Equal(KnowledgePacks.DefaultRoots(), again.KnowledgeRoots);
    }

    [Fact]
    public void KeyedRoutesAreTheSwitchedOnRoutes()
    {
        var config = new AppConfig(Path.Combine(Dir, "settings.json"));
        config.Providers.Clear();
        config.Activate(new ProviderProfile(ProviderKind.OpenAICompat, "Spark", "http://192.168.1.20:8443/v1", "qwen4"));
        config.Providers.Add(new ProviderProfile(ProviderKind.OpenAICompat, "Off", "http://127.0.0.1:1/v1", "old") { Enabled = false });
        config.Providers.Add(new ProviderProfile(ProviderKind.OpenAI, "Frontier", "https://api.openai.com/v1", "big"));
        Assert.Equal(["Spark|qwen4", "Frontier|big"], config.KeyedRoutes.Select(r => r.RouteId));
    }
}
