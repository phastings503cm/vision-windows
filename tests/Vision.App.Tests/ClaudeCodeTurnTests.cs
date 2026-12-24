using System.IO;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;
using Vision.Core.Tests;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>A chat on Claude Code, through AgentHost, against a stand-in CLI replaying the real CLI's captures: the turn's
/// rows and usage line, the session carried on with --resume, /goal one turn per round, permission questions on the chat's
/// own card, a lost session replaced with a recap, a CLI that isn't signed in, and Sensitive chats refused.</summary>
public sealed class ClaudeCodeTurnTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-claudecode-{Guid.NewGuid():N}");
    private readonly FakeModelServer _server = new();

    private static readonly ProviderProfile Spark = new(ProviderKind.OpenAICompat, "Spark", "http://spark.test/v1", "stub-model");
    private static readonly ProviderProfile Sonnet = ClaudeCodeRoutes.Route("sonnet");
    private const string FixtureSession = "1bbd318c-7964-4079-9816-4fbe5b039d85";

    public ClaudeCodeTurnTests()
    {
        Directory.CreateDirectory(_dir);
        _server.Reset((_, _) => new FakeReply.Text("Earlier answer from the Spark."));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private AgentHost MakeHost(PermissionPreset preset, params ScriptedClaudeProcess[] processes)
    {
        var config = new AppConfig(Path.Combine(_dir, "settings.json"));
        config.Activate(Spark);
        foreach (var model in ClaudeCodeRoutes.Models) config.Store(ClaudeCodeRoutes.Route(model.Alias));
        config.Preset = preset.RawValue();
        config.ComputerToolsEnabled = false;
        // A naming request would go to the real claude CLI (a one-off ClaudeCodeClient starts); these tests script only turns.
        config.ChatNamingMode = ChatNamingMode.Off;
        config.BrowserToolsEnabled = false;
        return new AgentHost(config, new ConversationLog(Path.Combine(_dir, "log")), Dispatcher.CurrentDispatcher,
            queueFile: Path.Combine(_dir, "task-queue.json"),
            skillLocations: new SkillLocations(_dir, Path.Combine(_dir, "support")),
            vault: new CredentialVault(Path.Combine(_dir, "vault"), new MemoryBlobStore()),
            memory: new MemoryStore(Path.Combine(_dir, "memory")))
        {
            HttpHandlerForTesting = _server,
            RetryPolicy = new RetryPolicy { Delay = _ => TimeSpan.FromMilliseconds(50) },
            GoalErrorBackoff = _ => TimeSpan.FromMilliseconds(50),
            ClaudeCodeLaunchForTesting = ClaudeCodeLaunch.Direct("claude"),
            ClaudeCodeStarterForTesting = ScriptedClaudeProcess.Starter(processes),
            // Claude Code's own config (which folders the person trusted): a scratch one, absent until a test writes it.
            ClaudeCodeConfigForTesting = ClaudeConfig,
        };
    }

    private string ClaudeConfig => Path.Combine(_dir, "claude.json");

    /// <summary>Claude Code's config saying <paramref name="folder"/> is trusted (or not) and which session it last ran there.</summary>
    private void WriteClaudeConfig(string folder, bool trusted, string? lastSession = null) =>
        File.WriteAllText(ClaudeConfig, new JsonObject
        {
            ["projects"] = new JsonObject
            {
                [folder.Replace('\\', '/')] = new JsonObject { ["hasTrustDialogAccepted"] = trusted, ["lastSessionId"] = lastSession },
            },
        }.ToJsonString());

    private SessionVM ClaudeChat(AgentHost host)
    {
        var project = Path.Combine(_dir, "proj");
        Directory.CreateDirectory(project);
        var vm = host.NewSession(project, host.Config.AsPreset);
        host.SetChatRoute(vm, Sonnet.RouteId);
        return vm;
    }

    private static async Task Finish(SessionVM vm, double seconds = 20)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (vm.Running)
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("the turn didn't finish");
            await Task.Delay(10);
        }
        await Task.Delay(30); // let queued UI work land
    }

    private static async Task WaitUntil(string what, Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"timed out waiting for: {what}");
            await Task.Delay(10);
        }
    }

    private static List<string> Texts(SessionVM vm, params MessageRole[] roles) =>
        vm.Entries.OfType<MessageEntryVM>().Where(m => roles.Contains(m.Role)).Select(m => m.Text).ToList();

    private static string PromptOf(ScriptedClaudeProcess process) =>
        string.Concat(JsonNode.Parse(process.Written[0])!["message"]!["content"]!.AsArray().Select(c => (string?)c!["text"] ?? ""));

    private static string ArgAfter(ScriptedClaudeProcess process, string flag)
    {
        var index = process.Args.ToList().IndexOf(flag);
        return index < 0 ? "" : process.Args[index + 1];
    }

    /// <param name="holdUntil">The reply waits until this is true: the turn is at work until then.</param>
    private static ScriptedClaudeProcess Reply(string session, string text, Func<bool>? holdUntil = null)
    {
        var quoted = System.Text.Json.JsonSerializer.Serialize(text);
        string Fill(string line) => line.Replace("SESSION", session).Replace("\"TEXT\"", quoted);
        var lines = new[]
        {
            """{"type":"system","subtype":"init","cwd":"/work","session_id":"SESSION","tools":["Bash"],"mcp_servers":[],"model":"claude-sonnet-5-5","permissionMode":"default","apiKeySource":"none","claude_code_version":"2.1.299","uuid":"i"}""",
            """{"type":"assistant","message":{"id":"m","type":"message","role":"assistant","model":"claude-sonnet-5-5","content":[{"type":"text","text":"TEXT"}],"usage":{"input_tokens":10,"output_tokens":5}},"parent_tool_use_id":null,"session_id":"SESSION","uuid":"a"}""",
            """{"type":"result","subtype":"success","is_error":false,"result":"TEXT","session_id":"SESSION","num_turns":1,"total_cost_usd":0.02,"usage":{"input_tokens":10,"output_tokens":5,"cache_read_input_tokens":0,"cache_creation_input_tokens":0},"modelUsage":{"claude-sonnet-5-5":{"contextWindow":1000000}},"permission_denials":[]}""",
        }.Select(Fill);
        return new ScriptedClaudeProcess(lines.Select((line, i) =>
            new ScriptedClaudeProcess.Step(line, i == 1 && holdUntil is not null ? _ => holdUntil() : null)));
    }

    [Fact]
    public void AChatOnClaudeCodeShowsItsTurnAndCarriesOnTheSameSession() => UiThread.Run(async () =>
    {
        var first = ScriptedClaudeProcess.Replay(ClaudeFixtures.Lines("write-partial.jsonl"));
        var second = ScriptedClaudeProcess.Replay(ClaudeFixtures.Lines("resume.jsonl"));
        var host = MakeHost(PermissionPreset.FullAccess, first, second);
        var vm = ClaudeChat(host);

        host.Send("write hello.txt", vm.Id);
        Assert.True(vm.Running);
        await Finish(vm);

        Assert.Contains("Done — the file is written.", Texts(vm, MessageRole.Assistant));
        Assert.Contains(vm.Entries.OfType<ToolEntryVM>(), t => t.Name == "write_file" && t.Summary == "Created hello.txt");
        var usage = Assert.Single(Texts(vm, MessageRole.Notice), n => n.StartsWith("Claude Code: ", StringComparison.Ordinal));
        Assert.Contains("3 steps", usage);
        Assert.Contains("at API prices", usage);
        Assert.Contains(Texts(vm, MessageRole.Notice), n => n.Contains("ANTHROPIC_API_KEY", StringComparison.Ordinal)); // the capture ran on a key
        Assert.Equal("claude-sonnet-5-5", vm.TurnModel);
        Assert.Equal(FixtureSession, host.Log.Row(vm.Id)!.ClaudeSession);
        Assert.Equal(1_000_000, host.ContextLimit(vm));
        // The first turn opened a session of its own, with the prompt as the person wrote it, in the chat's folder.
        Assert.True(Guid.TryParse(ArgAfter(first, "--session-id"), out _));
        Assert.Equal("sonnet", ArgAfter(first, "--model"));
        Assert.Equal("acceptEdits", ArgAfter(first, "--permission-mode"));
        Assert.Equal("write hello.txt", PromptOf(first));
        Assert.Equal(vm.WorkingFolder, first.WorkingDirectory);

        host.Send("and now say hello", vm.Id);
        await Finish(vm);
        Assert.Equal(FixtureSession, ArgAfter(second, "--resume"));
        Assert.Contains("Hello from the fixture server. You said: And now just say hello", Texts(vm, MessageRole.Assistant));
        // Its share of the session's cost: 0.01191 - 0.00794.
        Assert.Contains(Texts(vm, MessageRole.Notice), n => n.StartsWith("Claude Code: 1 step", StringComparison.Ordinal) && n.Contains("under $0.01"));
        host.StopAll();
    });

    /// <summary>A turn in which Claude Code edits <paramref name="file"/> with its own tool, the way the real one does under Full access:
    /// it says so and waits for the answer, asks nothing, and the file has changed by the time the result comes.</summary>
    private static ScriptedClaudeProcess Edits(string file, string text, Action edited, Func<bool> holdUntil)
    {
        JsonObject Input() => new() { ["file_path"] = file, ["old_string"] = "v1", ["new_string"] = "v2" };
        var use = new JsonObject
        {
            ["type"] = "assistant",
            ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_use", ["id"] = "t1", ["name"] = "Edit", ["input"] = Input() }) },
            ["session_id"] = FixtureSession,
        };
        var hook = new JsonObject
        {
            ["type"] = "control_request",
            ["request_id"] = "hook-1",
            ["request"] = new JsonObject
            {
                ["subtype"] = "hook_callback", ["callback_id"] = "vision-before-change", ["tool_use_id"] = "t1",
                ["input"] = new JsonObject { ["hook_event_name"] = "PreToolUse", ["tool_name"] = "Edit", ["tool_input"] = Input(), ["cwd"] = Path.GetDirectoryName(file) },
            },
        };
        var done = new JsonObject
        {
            ["type"] = "user",
            ["message"] = new JsonObject { ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = "t1", ["content"] = "Updated." }) },
            ["tool_use_result"] = new JsonObject { ["filePath"] = file },
        };
        return new ScriptedClaudeProcess(
        [
            new ScriptedClaudeProcess.Step($$"""{"type":"system","subtype":"init","session_id":"{{FixtureSession}}","model":"claude-sonnet-5-5"}"""),
            new ScriptedClaudeProcess.Step(use.ToJsonString()),
            new ScriptedClaudeProcess.Step(hook.ToJsonString()),
            new ScriptedClaudeProcess.Step(done.ToJsonString())
            {
                Does = () =>
                {
                    File.WriteAllText(file, text);
                    edited();
                },
            },
            new ScriptedClaudeProcess.Step($$"""{"type":"result","subtype":"success","is_error":false,"result":"Updated the notes.","session_id":"{{FixtureSession}}","num_turns":1}""",
                _ => holdUntil()),
        ]);
    }

    [Fact]
    public void WhatClaudeCodeEditsUnderFullAccessIsListedAndCanBeRewound() => UiThread.Run(async () =>
    {
        var file = Path.Combine(_dir, "proj", "notes.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "v1\n");
        bool edited = false, goOn = false;
        var first = Edits(file, "v2\nmore\n", () => Volatile.Write(ref edited, true), () => Volatile.Read(ref goOn));
        var second = Reply(FixtureSession, "Right.");
        var host = MakeHost(PermissionPreset.FullAccess, first, second);
        var vm = ClaudeChat(host);

        host.Send("update the notes", vm.Id);
        await WaitUntil("the edit", () => Volatile.Read(ref edited));
        // While the turn is still at work, what it has done so far can be read already.
        var soFar = Assert.Single(await host.ChangedFilesAsync(vm, wholeChat: false));
        Assert.True(vm.Running);
        Assert.Equal(("notes.md", FileEditOperation.Modified, 2, 1), (Path.GetFileName(soFar.Path), soFar.Operation, soFar.Added ?? 0, soFar.Removed ?? 0));
        Volatile.Write(ref goOn, true);
        await Finish(vm);

        var row = Assert.Single(vm.Entries.OfType<CheckpointEntryVM>());
        Assert.Equal("Files changed (1)", row.Title);
        Assert.Equal("update the notes", row.TurnTitle);
        Assert.Equal("+2 −1", row.LineSummary);
        Assert.True(row.CanRewind);
        Assert.Single(await host.ChangedFilesAsync(vm, wholeChat: true));

        host.Rewind(vm, host.PlanRewind(vm, row.TurnId)!, includeConflicts: false);
        Assert.Equal("v1\n", File.ReadAllText(file));
        Assert.True(row.IsRewound);
        Assert.Empty(await host.ChangedFilesAsync(vm, wholeChat: false));
        Assert.Empty(await host.ChangedFilesAsync(vm, wholeChat: true));

        // Claude Code hears of it with the next message, in the session it carries on.
        host.Send("what now?", vm.Id);
        await Finish(vm);
        Assert.Contains("the user rewound the file changes of an earlier turn (“update the notes”)", PromptOf(second));
        Assert.Empty(await host.ChangedFilesAsync(vm, wholeChat: false));
        host.StopAll();
    });

    /// <summary>The footer under the turn's last answer, as after any other model's: Claude Code's own figures, on that answer
    /// alone, kept in the chat's log and back with it after a relaunch.</summary>
    [Fact]
    public void AClaudeCodeTurnHasTheFooterOtherTurnsHave() => UiThread.Run(async () =>
    {
        var first = ScriptedClaudeProcess.Replay(ClaudeFixtures.Lines("write-partial.jsonl"));
        var second = ScriptedClaudeProcess.Replay(ClaudeFixtures.Lines("resume.jsonl"));
        var host = MakeHost(PermissionPreset.FullAccess, first, second);
        var vm = ClaudeChat(host);
        List<MessageEntryVM> Answers() => vm.Entries.OfType<MessageEntryVM>().Where(m => m.Role == MessageRole.Assistant).ToList();

        host.Send("write hello.txt", vm.Id);
        await Finish(vm);
        Assert.Equal(["I'll create the file.", "Done — the file is written."], Answers().Select(a => a.Text));
        Assert.Null(Answers()[0].Stats);
        var stats = Answers()[1].Stats;
        Assert.NotNull(stats);
        // 42 + 42 tokens written; the 11,000 it read (8,000 of them cached) are no part of it. (The speed depends on how fast the
        // capture is played back here, so it isn't checked.)
        Assert.Equal(new GenerationStats(84, true, stats.TokensPerSecond, 0.049, 0.09), stats);
        Assert.StartsWith("84 tokens · ", Answers()[1].StatsSummary);

        // The next turn's footer goes under its own answer.
        host.Send("and now say hello", vm.Id);
        await Finish(vm);
        Assert.Equal(3, Answers().Count);
        Assert.Equal(42, Answers()[2].Stats?.OutputTokens);
        Assert.Equal(stats, Answers()[1].Stats);

        var kept = host.Log.LoadItems(vm.Id).Where(r => r.Kind == "assistant").Select(r => r.Stats).ToList();
        Assert.Equal(Answers().Select(a => a.Stats), kept);
        host.StopAll();
        host.Log.Flush(wait: true);
        var again = MakeHost(PermissionPreset.FullAccess);
        var reopened = again.Session(vm.Id)!;
        again.Hydrate(reopened);
        Assert.Equal(kept, reopened.Entries.OfType<MessageEntryVM>().Where(m => m.Role == MessageRole.Assistant).Select(m => m.Stats));
        again.StopAll();
    });

    [Fact]
    public void ASensitiveChatCannotUseClaudeCodeAndSaysWhy() => UiThread.Run(async () =>
    {
        var host = MakeHost(PermissionPreset.WorkspaceWrite); // no process: starting one would fail the test
        var vm = ClaudeChat(host);
        host.SetSensitive(vm, true);
        host.Send("read the payroll export", vm.Id);
        await Finish(vm);
        var error = Assert.Single(Texts(vm, MessageRole.Error));
        Assert.Equal(SensitivityPolicy.RefusalMessage(Sonnet, host.ShieldOn), error);
        Assert.Contains("Claude Code reads your files itself", error);
        Assert.Contains(Texts(vm, MessageRole.Notice), n => n == AgentHost.UndeliveredPrefix + "read the payroll export");
        Assert.True(host.Log.Row(vm.Id)!.Sensitive);
        Assert.NotNull(host.SensitivityRefusal(vm, Sonnet));
        Assert.Null(host.SensitivityRefusal(vm, Spark));
    });

    [Fact]
    public void AGoalRunsOneClaudeCodeTurnPerRoundUntilItSaysDone() => UiThread.Run(async () =>
    {
        var first = Reply("s-goal", "Wrote the file; the tests are next.");
        var second = Reply("s-goal", "Tests pass.\nGOAL_COMPLETE");
        var host = MakeHost(PermissionPreset.FullAccess, first, second);
        var vm = ClaudeChat(host);
        host.Send("/goal make the tests pass", vm.Id);
        await Finish(vm, 30);

        Assert.Contains(ClaudeCodeGoalNote(), PromptOf(first));
        Assert.Contains("GOAL: make the tests pass", PromptOf(first));
        Assert.Equal("s-goal", ArgAfter(second, "--resume"));
        Assert.Contains("[Goal round 2]", PromptOf(second));
        Assert.Contains(Texts(vm, MessageRole.Notice), n => n.StartsWith("✅ Goal complete after 2 rounds", StringComparison.Ordinal));
    });

    /// <summary>Claude Code reads nothing sent while it works. A message sent into the round that finishes a goal goes next, once the
    /// goal is over, as after any turn: it doesn't keep the goal going round after round, none of which would read it.</summary>
    [Fact]
    public void AMessageSentIntoAClaudeCodeGoalGoesNextOnceTheGoalIsDone() => UiThread.Run(async () =>
    {
        var sent = new TaskCompletionSource();
        var round = Reply("s-goal", "Tests pass.\nGOAL_COMPLETE", holdUntil: () => sent.Task.IsCompleted);
        var next = Reply("s-goal", "The readme says so now.");
        var host = MakeHost(PermissionPreset.FullAccess, round, next);
        host.StatusReplyGrace = TimeSpan.FromMinutes(5); // (a status reply would start a CLI of its own)
        var vm = ClaudeChat(host);
        host.Send("/goal make the tests pass", vm.Id);
        await WaitUntil("the round to be at work", () => vm.Running && round.Written.Count > 0);
        Assert.NotNull(host.Steer(vm.Id, "and say so in the readme"));
        sent.SetResult();
        await WaitUntil("the message's own turn", () => !vm.Running && Texts(vm, MessageRole.Assistant).Contains("The readme says so now."));
        Assert.Contains(Texts(vm, MessageRole.Notice), n => n.StartsWith("✅ Goal complete after 1 round", StringComparison.Ordinal));
        Assert.EndsWith("and say so in the readme", PromptOf(next)); // the user's words, not a goal's next round
        host.StopAll();
    });

    private static string ClaudeCodeGoalNote() => AgentHost.ClaudeCodeGoalNote;

    [Fact]
    public void APermissionQuestionAsksThePersonOnTheChatsOwnCard() => UiThread.Run(async () =>
    {
        var process = ScriptedClaudeProcess.Replay(ClaudeFixtures.Lines("bash-allow.jsonl"));
        var host = MakeHost(PermissionPreset.WorkspaceWrite, process);
        var vm = ClaudeChat(host);
        host.Send("make a folder", vm.Id);
        await WaitUntil("the permission card", () => vm.PendingGates.Count == 1);
        var gate = vm.PendingGates[0];
        Assert.Equal("run_shell_command", gate.Name);
        Assert.Equal("Run command: mkdir -p made-by-allow && touch made-by-allow/a.txt", gate.Detail);
        Assert.Equal("default", ArgAfter(process, "--permission-mode"));
        host.AnswerGate(vm.Id, gate.Id, allow: true);
        await Finish(vm);
        var answer = JsonNode.Parse(process.Written[1])!["response"]!["response"]!;
        Assert.Equal("allow", (string?)answer["behavior"]);
        Assert.Empty(vm.PendingGates);
    });

    [Fact]
    public void ALostSessionIsReplacedByANewOneThatHearsTheChatSoFar() => UiThread.Run(async () =>
    {
        var missing = ScriptedClaudeProcess.Replay(ClaudeFixtures.Lines("resume-missing.jsonl"));
        var fresh = ScriptedClaudeProcess.Replay(ClaudeFixtures.Lines("write-partial.jsonl"));
        var host = MakeHost(PermissionPreset.FullAccess, missing, fresh);
        var project = Path.Combine(_dir, "proj");
        Directory.CreateDirectory(project);
        var vm = host.NewSession(project, PermissionPreset.FullAccess);
        host.Send("what is in the repo?", vm.Id); // on the Spark
        await Finish(vm);
        Assert.Contains("Earlier answer from the Spark.", Texts(vm, MessageRole.Assistant));

        host.SetChatRoute(vm, Sonnet.RouteId);
        host.Log.SetClaudeSession(vm.Id, "11111111-2222-3333-4444-555555555555", null); // a session the CLI no longer has
        host.Send("write hello.txt", vm.Id);
        await Finish(vm);

        Assert.Equal("11111111-2222-3333-4444-555555555555", ArgAfter(missing, "--resume"));
        Assert.True(Guid.TryParse(ArgAfter(fresh, "--session-id"), out _));
        var prompt = PromptOf(fresh);
        Assert.StartsWith(Vision.Core.ClaudeCodeRecap.Header, prompt);
        Assert.Contains("Earlier answer from the Spark.", prompt);
        Assert.EndsWith("write hello.txt", prompt);
        Assert.Contains(Texts(vm, MessageRole.Notice), n => n.StartsWith("This chat now uses Claude Code", StringComparison.Ordinal));
        Assert.Contains(Texts(vm, MessageRole.Notice), n => n.StartsWith("Claude Code no longer had this chat's session", StringComparison.Ordinal));
        Assert.Equal(FixtureSession, host.Log.Row(vm.Id)!.ClaudeSession);
    });

    [Fact]
    public void BackOnClaudeCodeItHearsWhatOtherModelsAnsweredInBetween() => UiThread.Run(async () =>
    {
        var first = Reply("s-back", "Claude Code wrote the parser.");
        var later = Reply("s-back", "Picked up where the Spark left off.");
        var host = MakeHost(PermissionPreset.FullAccess, first, later);
        var vm = ClaudeChat(host);
        host.Send("write the parser", vm.Id);
        await Finish(vm);
        Assert.NotNull(host.Log.Row(vm.Id)!.ClaudeSyncedAt);

        host.SetChatRoute(vm, Spark.RouteId);
        host.Send("add a quick note to the README", vm.Id); // the Spark answers this one
        await Finish(vm);
        host.SetChatRoute(vm, Sonnet.RouteId);
        host.Send("now wire it up", vm.Id);
        await Finish(vm);

        Assert.Equal("s-back", ArgAfter(later, "--resume"));
        var prompt = PromptOf(later);
        Assert.StartsWith(Vision.Core.ClaudeCodeRecap.Header, prompt);
        Assert.Contains("Person: add a quick note to the README", prompt);
        Assert.Contains("Earlier answer from the Spark.", prompt);
        Assert.DoesNotContain("write the parser", prompt); // the session already has its own turn
        Assert.EndsWith("now wire it up", prompt);
        // ...and a turn right after a Claude Code one carries no recap.
        Assert.Equal("write the parser", PromptOf(first));
    });

    [Fact]
    public void AClaudeCodeThatIsNotSignedInSaysHowToSignIn() => UiThread.Run(async () =>
    {
        var host = MakeHost(PermissionPreset.WorkspaceWrite, ScriptedClaudeProcess.Replay(ClaudeFixtures.Lines("not-signed-in.jsonl")));
        var vm = ClaudeChat(host);
        host.Send("hello", vm.Id);
        await Finish(vm);
        var error = Assert.Single(Texts(vm, MessageRole.Error));
        Assert.Contains("isn't signed in", error);
        Assert.Contains("claude auth login", error);
        Assert.Contains(Texts(vm, MessageRole.Notice), n => n == AgentHost.UndeliveredPrefix + "hello");
    });

    [Fact]
    public void AFolderThePersonNeverTrustedInClaudeCodeRunsWithoutItsOwnHooksAndServers() => UiThread.Run(async () =>
    {
        var untrusted = Reply("s-trust", "ok");
        var trusted = Reply("s-trust", "ok again");
        var host = MakeHost(PermissionPreset.WorkspaceWrite, untrusted, trusted);
        var vm = ClaudeChat(host);
        File.WriteAllText(Path.Combine(vm.WorkingFolder, ".mcp.json"), "{}");
        host.Send("hello", vm.Id);
        await Finish(vm);
        Assert.Equal("user", ArgAfter(untrusted, "--setting-sources"));
        Assert.Contains(Texts(vm, MessageRole.Notice), n => n.StartsWith("Claude Code isn't using this folder's own settings (.mcp.json)", StringComparison.Ordinal));

        WriteClaudeConfig(vm.WorkingFolder, trusted: true);
        host.Send("again", vm.Id);
        await Finish(vm);
        Assert.DoesNotContain("--setting-sources", trusted.Args);
        Assert.Single(Texts(vm, MessageRole.Notice), n => n.StartsWith("Claude Code isn't using", StringComparison.Ordinal));
    });

    [Fact]
    public void AQuestionNobodyCanAnswerAnyMoreLeavesNoCardBehind() => UiThread.Run(async () =>
    {
        // Claude Code asks, then ends the turn without waiting (its own hook decided, say).
        var process = new ScriptedClaudeProcess(
        [
            new("""{"type":"system","subtype":"init","session_id":"s-q","model":"claude-sonnet-5-5","apiKeySource":"none"}"""),
            new("""{"type":"control_request","request_id":"req-1","request":{"subtype":"can_use_tool","tool_name":"Bash","input":{"command":"rm -rf build"},"tool_use_id":"toolu_1"}}"""),
            new("""{"type":"result","subtype":"success","is_error":false,"result":"stopped","session_id":"s-q","num_turns":1,"usage":{"input_tokens":1,"output_tokens":1}}""",
                Unanswered: true),
        ]);
        var host = MakeHost(PermissionPreset.WorkspaceWrite, process);
        var vm = ClaudeChat(host);
        host.Send("clean up", vm.Id);
        await Finish(vm);
        await WaitUntil("the card to come down", () => vm.PendingGates.Count == 0);
        Assert.DoesNotContain(process.Written, w => w.Contains("req-1", StringComparison.Ordinal));
    });

    [Fact]
    public void WhenAnotherSessionRanInTheFolderSinceTheTurnCostsWhatTheCliSaysNotTheDifference() => UiThread.Run(async () =>
    {
        var first = ScriptedClaudeProcess.Replay(ClaudeFixtures.Lines("write-partial.jsonl"));
        var second = ScriptedClaudeProcess.Replay(ClaudeFixtures.Lines("resume.jsonl"));
        var host = MakeHost(PermissionPreset.FullAccess, first, second);
        var vm = ClaudeChat(host);
        host.Send("write hello.txt", vm.Id);
        await Finish(vm);
        // Another chat (or the person's terminal) ran Claude Code in this folder since: the CLI doesn't restore this session's
        // running cost on --resume, so its total (0.01191) is this turn's alone.
        WriteClaudeConfig(vm.WorkingFolder, trusted: false, lastSession: "someone-else");
        host.Send("and now say hello", vm.Id);
        await Finish(vm);
        Assert.Contains(Texts(vm, MessageRole.Notice), n => n.StartsWith("Claude Code: 1 step", StringComparison.Ordinal) && n.Contains("about $0.01 at API prices"));
    });

    [Fact]
    public void WithTheShieldOnTheRecapClaudeCodeHearsIsMasked() => UiThread.Run(async () =>
    {
        var process = Reply("s-shield", "ok");
        var host = MakeHost(PermissionPreset.FullAccess, process);
        var project = Path.Combine(_dir, "proj");
        Directory.CreateDirectory(project);
        var vm = host.NewSession(project, PermissionPreset.FullAccess);
        host.Send("my address is pat@example.com", vm.Id); // on the Spark
        await Finish(vm);
        host.SetChatRoute(vm, Sonnet.RouteId);
        host.Send("carry on", vm.Id);
        await Finish(vm);
        var prompt = PromptOf(process);
        Assert.StartsWith(Vision.Core.ClaudeCodeRecap.Header + "\n" + ClaudeCodeShield.RecapNote, prompt);
        Assert.DoesNotContain("pat@example.com", prompt);
        Assert.EndsWith("carry on", prompt);
        Assert.Contains(ClaudeCodeShield.Notice, Texts(vm, MessageRole.Notice));
    });

    [Fact]
    public void SensitiveIsSetWithACommandAndKeptWithTheChat() => UiThread.Run(async () =>
    {
        var host = MakeHost(PermissionPreset.WorkspaceWrite);
        var vm = ClaudeChat(host);
        host.Send("/sensitive on", vm.Id);
        await Task.Delay(30);
        Assert.True(vm.Sensitive);
        Assert.StartsWith("This chat is Sensitive now. Claude Code reads your files itself", Texts(vm, MessageRole.Error).Single());
        host.Send("/sensitive off", vm.Id);
        await Task.Delay(30);
        Assert.False(vm.Sensitive);
        Assert.Null(host.Log.Row(vm.Id)!.Sensitive);
    });

    [Fact]
    public void AClaudeCodeChatHearsAboutAutoMergeOnlyWhileItIsOnAndNotInPlanMode() => UiThread.Run(async () =>
    {
        var off = Reply(FixtureSession, "One.");
        var on = Reply(FixtureSession, "Two.");
        var plan = Reply(FixtureSession, "Three.");
        var host = MakeHost(PermissionPreset.WorkspaceWrite, off, on, plan);
        var vm = ClaudeChat(host);

        host.Send("fix the stock count", vm.Id);
        await Finish(vm);
        Assert.DoesNotContain("--- Auto-merge ---", ArgAfter(off, "--append-system-prompt"), StringComparison.Ordinal);

        // Switched on: Claude Code's appended note carries the section from the next message.
        host.Config.SetAutoMerge(vm.WorkspacePath, true);
        host.Send("and the totals", vm.Id);
        await Finish(vm);
        Assert.Contains(AutoMerge.PromptSection, ArgAfter(on, "--append-system-prompt"), StringComparison.Ordinal);

        // Still on, but the chat is now in Plan mode, which merges nothing.
        vm.Preset = PermissionPreset.Plan;
        host.Send("what is left?", vm.Id);
        await Finish(vm);
        Assert.DoesNotContain("--- Auto-merge ---", ArgAfter(plan, "--append-system-prompt"), StringComparison.Ordinal);
    });
}
