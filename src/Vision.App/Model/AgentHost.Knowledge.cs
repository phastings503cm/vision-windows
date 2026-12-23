using System.IO;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - Knowledge packs: teaching your private models from the chat
//
// Vision for macOS 0.24 (AppTransport's knowledge packs). The packs are plain files shared with Periscope (KnowledgePacks.cs).
// From a chat: "Teach This Answer to My Models" (a reply's right-click menu) and an answer marked right for Periscope add the
// answer, with the question it answered, to the default pack as a behaviour; /teach <fact> adds a confirmed fact; a bare
// /teach has the chat's model propose facts and answers from the conversation; /packs lists, makes and picks packs. Every turn
// gets the confirmed facts that match its message ("From your knowledge packs…"), whatever the model. The chat's model gets
// knowledge_search, knowledge_add and — while Periscope runs — the periscope tool. Pack files are read and written off the UI
// thread; what they report comes back to it.

public sealed partial class AgentHost
{
    /// <summary>Bumped when a pack changes from here (the Knowledge Packs window reads the packs again).</summary>
    [ObservableProperty] private int _knowledgeRevision;

    /// <summary>Opens the Knowledge Packs window (the main window sets it).</summary>
    public Action? OpenKnowledgePacks { get; set; }

    /// <summary>The longest the facts put in front of one message may be, across every pack.</summary>
    public const int KnowledgeBudget = 2_400;

    /// <summary>What a turn's message carries in front of it when facts from the packs match it.</summary>
    public const string KnowledgeHeader =
        "[From your knowledge packs — use these where they apply; they take precedence over what you remember]\n";

    // MARK: Every chat knows them

    /// <summary>The facts from the user's packs that match this message, put in front of it: the model knows them now, before
    /// any training. Empty when the setting is off, nothing matches, or the message is automatic. Reads the pack files.</summary>
    internal string KnowledgeContext(string text)
    {
        if (!Config.KnowledgeInChats || text.StartsWith("(Automatic", StringComparison.Ordinal)) return "";
        return KnowledgeContext(Config.KnowledgeRoots, text);
    }

    /// <summary><see cref="KnowledgeContext(string)"/>, with the pack files read off the UI thread.</summary>
    private async Task<string> KnowledgeContextAsync(string text)
    {
        if (!Config.KnowledgeInChats || text.StartsWith("(Automatic", StringComparison.Ordinal)) return "";
        var roots = Config.KnowledgeRoots;
        try
        {
            return await Task.Run(() => KnowledgeContext(roots, text));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or KnowledgePackException)
        {
            return "";
        }
    }

    internal static string KnowledgeContext(IReadOnlyList<string> roots, string text)
    {
        var blocks = new List<string>();
        var budget = KnowledgeBudget;
        var query = TextUtil.Prefix(text, 4_000);
        foreach (var pack in KnowledgePacks.List(roots))
        {
            var facts = pack.Facts();
            if (facts.Count == 0) continue;
            var block = new KnowledgeIndex(facts).FactsBlock(query, 6, pack.Name);
            if (block.Length == 0 || block.Length > budget) continue;
            blocks.Add(block);
            budget -= block.Length;
        }
        return blocks.Count == 0 ? "" : KnowledgeHeader + string.Join("\n\n", blocks) + "\n\n---\n\n";
    }

    // MARK: The model's tools

    /// <summary>The knowledge tools a chat's model gets: knowledge_search always, knowledge_add outside Plan only (it proposes
    /// unless the user confirmed), and periscope while a Periscope engine announces itself.</summary>
    private IEnumerable<IToolExecutor> KnowledgeToolsFor(SessionVM vm, string sessionId, string model)
    {
        IReadOnlyList<string> Roots() => Config.KnowledgeRoots;
        yield return new KnowledgeSearchTool(Roots);
        if (vm.Preset != PermissionPreset.Plan)
            yield return new KnowledgeAddTool(Roots, () => Config.DefaultPackName, sessionId, model,
                () => _dispatcher.BeginInvoke(() => KnowledgeRevision++));
        if (PeriscopeRunning()) yield return new PeriscopeTool();
    }

    /// <summary>Whether a Periscope engine is running now (its discovery file names a live process). Part of the engine's key, so
    /// the periscope tool comes and goes with it.</summary>
    internal Func<bool> PeriscopeRunning { get; set; } = () => PeriscopeEngine.Discover() is not null;

    // MARK: Teaching

    /// <summary>The pack "Teach This Answer", /teach and the agent add to: the default one, made on first use.</summary>
    internal static KnowledgePack DefaultKnowledgePack(IReadOnlyList<string> roots, string name) =>
        KnowledgePacks.Find(name, roots) ?? KnowledgePacks.Create(name, roots, by: "vision");

    /// <summary>The conversation before an answer, as [role, text] pairs (the last few turns, text only), for a behaviour.</summary>
    public static List<List<string>>? TurnsBefore(string answer, IReadOnlyList<LlmMessage> transcript, int keep = 6)
    {
        var target = answer.Trim();
        var index = -1;
        for (var i = transcript.Count - 1; i >= 0; i--)
        {
            if (transcript[i].Role == Vision.Core.MessageRole.Assistant && (transcript[i].Content ?? "").Trim() == target)
            {
                index = i;
                break;
            }
        }
        if (index < 0) return null;
        var before = new List<List<string>>();
        for (var i = 0; i < index; i++)
        {
            var m = transcript[i];
            var text = (m.Content ?? "").Trim();
            if (text.Length == 0) continue;
            if (m.Role == Vision.Core.MessageRole.User && m.ImageSource is null) before.Add(["user", TextUtil.Prefix(text, 6_000)]);
            else if (m.Role == Vision.Core.MessageRole.Assistant && m.ToolCalls is not { Count: > 0 }) before.Add(["assistant", TextUtil.Prefix(text, 6_000)]);
        }
        // Start on a user turn, and fold repeats of one role into one turn.
        var turns = new List<List<string>>();
        foreach (var pair in before.Skip(Math.Max(0, before.Count - keep)))
        {
            if (turns.Count > 0 && turns[^1][0] == pair[0]) turns[^1][1] += "\n\n" + pair[1];
            else turns.Add([pair[0], pair[1]]);
        }
        while (turns.Count > 0 && turns[0][0] == "assistant") turns.RemoveAt(0);
        return turns.Count == 0 ? null : turns;
    }

    /// <summary>The chat's model transcript (what the model has seen), rebuilt from its timeline when there is none.</summary>
    private List<LlmMessage> TranscriptFor(SessionVM vm) =>
        _transcripts.TryGetValue(vm.Id, out var kept) ? kept.ToList() : ReplayMessages(vm.Entries);

    /// <summary>"Teach This Answer to My Models": the answer, with the conversation it answered, becomes a confirmed behaviour in
    /// the default pack. Returns the note the chat shows.</summary>
    public async Task<string> TeachAnswerAsync(string answer, string sessionId, string? note = null)
    {
        if (Session(sessionId) is not { } vm) return "";
        // What the model saw; failing that, the chat as it shows (a reply shown without the thinking the model wrote around it).
        if ((TurnsBefore(answer, TranscriptFor(vm)) ?? TurnsBefore(answer, ReplayMessages(vm.Entries))) is not { } turns)
        {
            const string missing = "Couldn't find the question that answer was for, so nothing was added.";
            vm.Note(missing);
            return missing;
        }
        var roots = Config.KnowledgeRoots;
        var packName = Config.DefaultPackName;
        var model = ChatRoute(vm)?.Model ?? Config.ActiveProvider?.Model;
        var record = new JsonObject
        {
            ["turns"] = new JsonArray(turns.Select(t => (JsonNode)new JsonArray(t[0], t[1])).ToArray()),
            ["accepted"] = answer,
            ["source"] = Source(sessionId, model),
            ["weight"] = 1.5,
        };
        if (!string.IsNullOrEmpty(note)) record["feedback"] = note;
        string text;
        try
        {
            var (name, added, behaviours) = await Task.Run(() =>
            {
                var pack = DefaultKnowledgePack(roots, packName);
                var stored = pack.AddBehaviours([record], "vision");
                return (pack.Name, stored.Count, pack.Summary().Behaviours);
            });
            KnowledgeRevision++;
            text = added == 0
                ? $"That answer is already in “{name}”."
                : $"Taught: this answer is now in your “{name}” knowledge pack ({behaviours} behaviours). Periscope trains it into your " +
                  "private models; Knowledge Packs (Ctrl+Shift+J) shows the pack.";
            vm.Note(text);
        }
        catch (Exception error) when (error is KnowledgePackException or IOException or UnauthorizedAccessException)
        {
            text = $"Couldn't add it to your knowledge pack: {error.Message}";
            vm.Note(text, MessageRole.Error);
        }
        return text;
    }

    private static JsonObject Source(string sessionId, string? model)
    {
        var source = new JsonObject { ["kind"] = "chat", ["ref"] = sessionId };
        if (model is not null) source["model"] = model;
        return source;
    }

    /// <summary>The prompt a bare /teach runs: the chat's model, as teacher, proposes what is worth keeping.</summary>
    internal static string TeachPrompt(string pack) =>
        "(Automatic — from the user's /teach.) Go back over this conversation and pick out what the user's private models should " +
        "permanently know or do: (1) facts that came up — especially ones you or the model got wrong and the user corrected, project " +
        "specifics, names and APIs exactly as written; (2) answers the user accepted that show how they want things done. Add them " +
        $"with knowledge_add to the pack “{pack}”: facts as atomic statements; each accepted answer as a behaviour with its question. " +
        "Leave confirmed=false unless the user explicitly stated the item. Then list what you added in a few lines and tell the user " +
        "to confirm them in Knowledge Packs (Ctrl+Shift+J).";

    /// <summary>/teach: "/teach &lt;fact&gt;" adds a confirmed fact to the default pack; a bare /teach has the chat's model (often a
    /// big hosted one, the teacher) pull what is worth keeping out of this conversation and propose it, for the user to confirm in
    /// the Knowledge Packs window.</summary>
    private Task? TeachCommand(string? arg, SessionVM vm)
    {
        var text = (arg ?? "").Trim();
        if (text.Length == 0)
        {
            if (ChatServerSwitching(vm))
            {
                RefuseWhileSwitching(vm, "The Spark is switching models right now — send again once it says it's ready.");
                return null;
            }
            UserSpoke(vm.Id);
            var prompt = TeachPrompt(Config.DefaultPackName);
            return StartRun(vm, ct => RunTurnAsync(vm, "/teach", [], goal: null, modelText: prompt, ct, recall: false));
        }
        return TeachFactAsync(text, vm);
    }

    /// <summary>"/teach &lt;fact&gt;": a confirmed fact in the default pack. Returns the note the chat shows.</summary>
    internal async Task<string> TeachFactAsync(string fact, SessionVM vm)
    {
        var roots = Config.KnowledgeRoots;
        var packName = Config.DefaultPackName;
        var record = new JsonObject { ["statement"] = fact, ["source"] = Source(vm.Id, ChatRoute(vm)?.Model ?? Config.ActiveProvider?.Model) };
        string note;
        try
        {
            var (name, statement) = await Task.Run(() =>
            {
                var pack = DefaultKnowledgePack(roots, packName);
                var stored = pack.AddFacts([record], "user");
                return (pack.Name, stored.Count > 0 ? KnowledgeJson.StrOrNull(stored[0], "statement") ?? fact : fact);
            });
            KnowledgeRevision++;
            note = $"Taught: “{statement}” is now a confirmed fact in “{name}”. Chats use it from the next message; Periscope can train it into a model.";
            vm.Note(note);
        }
        catch (Exception error) when (error is KnowledgePackException or IOException or UnauthorizedAccessException)
        {
            note = $"Couldn't add it: {error.Message}";
            vm.Note(note, MessageRole.Error);
        }
        return note;
    }

    /// <summary>/packs: list the packs (and open the window), "new &lt;name&gt;" makes one and makes it the default, "use
    /// &lt;name&gt;" picks the default, "show" opens the window.</summary>
    private Task? PacksCommand(string? arg, SessionVM vm)
    {
        var raw = (arg ?? "").Trim();
        var parts = raw.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var word = parts.Length > 0 ? parts[0].ToLowerInvariant() : "";
        var rest = parts.Length > 1 ? parts[1].Trim() : "";
        switch (word)
        {
            case "new" or "create":
                if (rest.Length == 0)
                {
                    vm.Note("Usage: `/packs new <name>`");
                    return null;
                }
                return NewPackAsync(rest, vm);
            case "use" or "default":
                return UsePackAsync(rest, vm);
            case "show" or "open":
                OpenKnowledgePacks?.Invoke();
                return null;
            default:
                return ListPacksAsync(vm, open: word.Length == 0);
        }
    }

    private async Task NewPackAsync(string name, SessionVM vm)
    {
        var roots = Config.KnowledgeRoots;
        try
        {
            var (packName, folder) = await Task.Run(() =>
            {
                var pack = KnowledgePacks.Create(name, roots, by: "vision");
                return (pack.Name, pack.Folder);
            });
            Config.KnowledgeDefaultPack = packName;
            KnowledgeRevision++;
            vm.Note($"Made the knowledge pack “{packName}” ({folder}); /teach and “Teach This Answer” add to it now.");
        }
        catch (Exception error) when (error is KnowledgePackException or IOException or UnauthorizedAccessException)
        {
            vm.Note($"Couldn't make it: {error.Message}", MessageRole.Error);
        }
    }

    private async Task UsePackAsync(string name, SessionVM vm)
    {
        var roots = Config.KnowledgeRoots;
        var found = await Task.Run(() => KnowledgePacks.Find(name, roots)?.Name);
        if (found is null)
        {
            vm.Note($"There's no pack named “{name}”. `/packs` lists them; `/packs new <name>` makes one.");
            return;
        }
        Config.KnowledgeDefaultPack = found;
        vm.Note($"/teach and “Teach This Answer” now add to “{found}”.");
    }

    private async Task ListPacksAsync(SessionVM vm, bool open)
    {
        var roots = Config.KnowledgeRoots;
        var summaries = await Task.Run(() => KnowledgePacks.List(roots).Select(p => p.Summary()).ToList());
        var first = roots.Count > 0 ? roots[0] : "";
        if (summaries.Count == 0)
        {
            vm.Note($"No knowledge packs yet ({(first.Length > 0 ? first : @"%USERPROFILE%\KnowledgePacks")}). `/teach <fact>` or a reply's " +
                    $"“Teach This Answer to My Models” starts “{Config.DefaultPackName}”.");
            return;
        }
        var lines = summaries.Select(s =>
            $"- **{s.Name}**: {s.ConfirmedFacts} facts{(s.ProposedFacts > 0 ? $" (+{s.ProposedFacts} to confirm)" : "")}, {s.Behaviours} behaviours"
            + (s.Name == Config.DefaultPackName ? " ← default" : ""));
        vm.Note($"Your knowledge packs ({first}):\n" + string.Join("\n", lines) +
                "\nKnowledge Packs (Ctrl+Shift+J) to confirm proposed facts; `/packs use <name>` to choose the default.");
        if (open) OpenKnowledgePacks?.Invoke();
    }
}
