using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>"Allow subagents" per provider as the app keeps it and says it (Vision for macOS 0.26: ProviderSubagentsTests.swift):
/// settings from before behave as they did, a no is remembered, the card says where subagents run, and a chat whose models allow
/// none isn't offered the subagent tools at all. Secrets stay in memory; settings, chats and the log go to a temporary folder.</summary>
[Collection(GuardianSerial.Name)]
public sealed class ProviderSubagentsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-subagents-{Guid.NewGuid():N}");
    private readonly bool _memoryOnly = SecretStore.UseMemoryOnly;
    private readonly FakeModelServer _server = new();
    private readonly string _tag = Guid.NewGuid().ToString("N")[..8];

    public ProviderSubagentsTests()
    {
        Directory.CreateDirectory(_dir);
        SecretStore.UseMemoryOnly = true;
        _server.Reset((_, _) => new FakeReply.Text("Done."));
    }

    public void Dispose()
    {
        SecretStore.UseMemoryOnly = _memoryOnly;
        FailoverClient.ForgetShared();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string SettingsPath => Path.Combine(_dir, "settings.json");

    private ProviderProfile Route(string name, string baseUrl = "http://stub.test/v1", string model = "stub-model") =>
        new(ProviderKind.OpenAICompat, $"{name} {_tag}", baseUrl, model);

    private AppConfig Config(params ProviderProfile[] routes)
    {
        var config = new AppConfig(SettingsPath);
        config.Providers.Clear();
        foreach (var route in routes) config.Store(route);
        config.ActiveRoute = routes.FirstOrDefault()?.RouteId;
        config.Preset = PermissionPreset.FullAccess.RawValue();
        config.ComputerToolsEnabled = false;
        config.BrowserToolsEnabled = false;
        config.MemoryEnabled = false;
        return config;
    }

    private AgentHost Host(AppConfig config) =>
        // Folders are handed to the constructor, which reads them: an object initializer would run after it.
        new(config, new ConversationLog(Path.Combine(_dir, "log")), Dispatcher.CurrentDispatcher,
            queueFile: Path.Combine(_dir, "task-queue.json"),
            skillLocations: new SkillLocations(_dir, Path.Combine(_dir, "support")),
            vault: new CredentialVault(Path.Combine(_dir, "vault"), new MemoryBlobStore()),
            memory: new MemoryStore(Path.Combine(_dir, "memory")))
        {
            HttpHandlerForTesting = _server,
            RetryPolicy = new RetryPolicy { Delay = _ => TimeSpan.FromMilliseconds(20) },
        };

    // MARK: Settings

    [Fact]
    public void RoutesFromBeforeTheSettingBehaveAsTheyDid()
    {
        var primary = Route("Spark");
        var other = Route("Bedrock", "https://bedrock.example/v1");
        var worker = Route("Spare", "http://10.0.0.9:8000/v1");
        worker.SubagentWorker = true;
        var c = Config(primary, other, worker);
        Assert.True(c.AllowsSubagents(c.Providers[0]));   // the primary runs its own subagents, as it always did
        Assert.False(c.AllowsSubagents(c.Providers[1]));  // another route takes none
        Assert.True(c.AllowsSubagents(c.Providers[2]));   // a worker stays one
        Assert.Equal(4, c.SubagentLimit(c.Providers[0]));
        Assert.Equal(2, c.SubagentLimit(c.Providers[2]));
    }

    [Fact]
    public void ANoIsRememberedAcrossARestart()
    {
        var c = Config(Route("Spark"), Route("Other", "http://10.0.0.9:8000/v1"));
        c.SetSubagentWorker(c.Providers[0].RouteId, false);
        c.SetSubagentParallel(c.Providers[1].RouteId, 3);
        c.SetSubagentModel(c.Providers[1].RouteId, "small");
        c.SaveNow();
        var again = new AppConfig(SettingsPath);
        var spark = again.Providers.First(p => p.Name == $"Spark {_tag}");
        Assert.False(spark.SubagentChoice());
        Assert.False(again.AllowsSubagents(spark));
        var other = again.Providers.First(p => p.Name == $"Other {_tag}");
        Assert.Equal((3, "small"), (other.SubagentParallel ?? 0, other.SubagentModel));
    }

    [Fact]
    public void AProviderTheUserSaidNoToStaysOffSubagentsWhoeverLeads()
    {
        var c = Config(Route("Spark"), Route("Other", "http://10.0.0.9:8000/v1"));
        c.SetSubagentWorker(c.Providers[1].RouteId, false);
        c.MakePrimary(c.Providers[1].RouteId);
        Assert.False(c.AllowsSubagents(c.Providers[1]));
        Assert.False(c.AllowsSubagents(c.Providers[0])); // the old primary, nobody decided: it no longer leads
    }

    [Fact]
    public void AModelForSubagentsIsKeptOnlyWhenItIsAnotherOne()
    {
        var c = Config(Route("Spark"));
        var id = c.Providers[0].RouteId;
        c.SetSubagentModel(id, "stub-model");
        Assert.Null(c.Providers[0].SubagentModel);
        c.SetSubagentModel(id, "  small ");
        Assert.Equal("small", c.Providers[0].SubagentModel);
        c.SetSubagentModel(id, "");
        Assert.Null(c.Providers[0].SubagentModel);
    }

    // MARK: Where they run, in words

    [Fact]
    public void TheCardSaysWhereSubagentsRunWithASingleProviderToo() => UiThread.Run(() =>
    {
        var host = Host(Config(Route("Spark")));
        var summary = host.PrimarySubagentSummary()!;
        Assert.Equal($"Subagents run on Spark {_tag}, next to the chat, up to 4 at a time", summary.Headline);
        Assert.Null(summary.Detail); // one model: nothing else to tick
        Assert.Null(summary.Offer);
        Assert.Null(summary.Cost);   // its own server: no plan or bill

        host.Config.SetSubagentModel(host.Config.Providers[0].RouteId, "stub-small");
        Assert.Equal($"Subagents run on Spark {_tag} with stub-small, next to the chat, up to 4 at a time", host.PrimarySubagentSummary()!.Headline);

        host.Config.SetSubagentWorker(host.Config.Providers[0].RouteId, false);
        var off = host.PrimarySubagentSummary()!;
        Assert.Equal("Subagents are off", off.Headline);
        Assert.Equal(host.Config.Providers[0].RouteId, off.Offer?.RouteId);
        Assert.Contains("The chat does everything itself.", off.Detail);
        return Task.CompletedTask;
    });

    [Fact]
    public void TheCardCountsTheOthersAndThePrimaryAsOverflow() => UiThread.Run(() =>
    {
        var other = Route("Bedrock", "https://bedrock-runtime.us-east-1.amazonaws.com");
        other.Kind = ProviderKind.Bedrock;
        other.SubagentWorker = true;
        var host = Host(Config(Route("Spark"), other));
        var summary = host.PrimarySubagentSummary()!;
        Assert.Equal($"Spark {_tag} leads · subagents run on 1 other model first, up to 6 at a time", summary.Headline);
        Assert.Equal($"Subagents on Bedrock {_tag} are billed to your AWS account: more at once, a faster bill.", summary.Cost);
        host.Config.SubagentsUsePrimary = false;
        Assert.Equal($"Spark {_tag} leads · subagents run on 1 other model, up to 2 at a time", host.PrimarySubagentSummary()!.Headline);
        return Task.CompletedTask;
    });

    // MARK: Off means off

    [Fact]
    public void WithNoModelAllowingThemTheChatIsntOfferedSubagents() => UiThread.Run(async () =>
    {
        var config = Config(Route("Spark"));
        config.SetSubagentWorker(config.Providers[0].RouteId, false);
        var host = Host(config);
        var project = Path.Combine(_dir, "project");
        Directory.CreateDirectory(project);
        var vm = host.NewSession(project);
        // (A chat's turns carry its tools; a naming request, should one go out, carries none.)
        List<SeenRequest> Turns() => _server.Seen.Where(r => r.Tools.Count > 0).ToList();
        host.Send("hi", vm.Id);
        for (var i = 0; i < 1500 && (vm.Running || Turns().Count == 0); i++) await Task.Delay(10);
        var request = Assert.Single(Turns());
        foreach (var tool in AgentHost.SubagentTools) Assert.DoesNotContain(tool, request.Tools);
        var system = request.Messages.First(m => m.Role == "system").Content ?? "";
        Assert.DoesNotContain("hand it to a subagent with `agent`", system);
        Assert.Contains("Background work: Long-running programs", system);
        Assert.Equal("off", host.SubagentStatus(vm));

        // Allowed again: the next turn has them.
        config.SetSubagentWorker(config.Providers[0].RouteId, true);
        host.Send("again", vm.Id);
        for (var i = 0; i < 1500 && (vm.Running || Turns().Count < 2); i++) await Task.Delay(10);
        Assert.Contains(AgentTool.ToolName, Turns()[1].Tools);
        Assert.Contains(DelegateTool.ToolName, Turns()[1].Tools);
        Assert.StartsWith("on ", host.SubagentStatus(vm));
    });

    [Fact]
    public void TheChatIsToldWhenOnlyOneSubagentWorksAtATime() => UiThread.Run(async () =>
    {
        // A local server with one place: the prompt mustn't have its model hand out work to be faster.
        var config = Config(Route("Spark"));
        config.SetSubagentParallel(config.Providers[0].RouteId, 1);
        var host = Host(config);
        var vm = host.NewSession(Project());
        List<SeenRequest> Turns() => _server.Seen.Where(r => r.Tools.Contains(AgentTool.ToolName)).ToList();
        host.Send("hi", vm.Id);
        await Until(() => !vm.Running && Turns().Count == 1);
        Assert.Contains(AgentHost.OneSubagentAtATime, Turns()[0].System);

        // Two at a time from now on: the same chat's next turn doesn't say so any more.
        config.SetSubagentParallel(config.Providers[0].RouteId, 2);
        host.Send("again", vm.Id);
        await Until(() => !vm.Running && Turns().Count == 2);
        Assert.DoesNotContain(AgentHost.OneSubagentAtATime, Turns()[1].System);
        host.StopAll();
    });

    // MARK: Where they run

    [Fact]
    public void ThePrimarysOwnProviderTakesSubagentsAsItsSwitchSays() => UiThread.Run(() =>
    {
        var config = Config(Route("Spark"));
        var host = Host(config);
        var id = config.Providers[0].RouteId;
        // Never chosen: a lone model runs its own subagents, as always.
        Assert.Equal(4, host.PrimarySubagentPool()!.Places);
        Assert.Equal($"on Spark {_tag}", host.SubagentStatus(null));
        config.SetSubagentParallel(id, 2);
        Assert.Equal(2, host.PrimarySubagentPool()!.Places);

        config.SetSubagentWorker(id, false);
        Assert.Equal(0, host.PrimarySubagentPool()!.Places);
        Assert.Equal("off", host.SubagentStatus(null));
        Assert.Empty(host.Fleet.Servers);

        // Another provider that allows them is enough, and is the only one then.
        var other = Route("Other", "http://10.0.0.9:8000/v1");
        other.ChooseSubagents(true);
        config.Store(other);
        var pool = host.PrimarySubagentPool()!;
        Assert.Equal(2, pool.Places);
        Assert.Equal([$"Other {_tag}"], pool.Used.Select(e => e.Label));
        Assert.Equal([other.RouteId], host.Fleet.Servers.Select(s => s.Id));
        Assert.Equal($"on Other {_tag}", host.SubagentStatus(null));
        return Task.CompletedTask;
    });

    [Fact]
    public void ThePrimaryIsOverflowOnlyWhenItMayBe() => UiThread.Run(() =>
    {
        var other = Route("Spark 2", "http://10.0.0.9:8000/v1");
        other.ChooseSubagents(true);
        var config = Config(Route("Spark"), other);
        var host = Host(config);
        Assert.Equal([$"Spark 2 {_tag}", $"Spark {_tag}"], host.PrimarySubagentPool()!.Used.Select(e => e.Label));
        config.SubagentsUsePrimary = false;
        Assert.Equal([$"Spark 2 {_tag}"], host.PrimarySubagentPool()!.Used.Select(e => e.Label));
        config.SetSubagentWorker(other.RouteId, false);
        // With nobody else, the switch for overflow means nothing.
        Assert.Equal([$"Spark {_tag}"], host.PrimarySubagentPool()!.Used.Select(e => e.Label));
        return Task.CompletedTask;
    });

    [Fact]
    public void UnattendedWorkIsNotOfferedSubagentsItCouldNotUse() => UiThread.Run(() =>
    {
        // The chat's own model takes no subagents, and the only model that does is for interactive use: a chat with you has them,
        // a goal or the task list doesn't.
        var plan = Route("Plan", "https://plan.example/v1");
        plan.InteractiveOnly = true;
        plan.ChooseSubagents(true);
        var config = Config(Route("Spark"), plan);
        config.SetSubagentWorker(config.Providers[0].RouteId, false);
        var host = Host(config);
        var vm = host.NewSession(Project());
        var route = config.Providers[0];
        Assert.Equal(2, host.SubagentPoolFor(vm, route, unattended: false).Places);
        var unattended = host.SubagentPoolFor(vm, route, unattended: true);
        Assert.Equal(0, unattended.Places);
        Assert.Equal(SubagentPool.Reason.Unattended, unattended.Dropped.Single().Reason);
        return Task.CompletedTask;
    });

    [Fact]
    public void TheAgentsCommandSaysWhereSubagentsRunOrHowToTurnThemOn() => UiThread.Run(() =>
    {
        var config = Config(Route("Main"), Route("Spare", "http://10.0.0.9:8000/v1"));
        var host = Host(config);
        var vm = host.NewSession(Project());
        host.Send("/agents", vm.Id);
        var text = Notes(vm).Last();
        Assert.Contains($"Subagents run on Main {_tag}, next to the chat, up to 4 at a time", text);
        Assert.Contains("0/4 busy", text);
        Assert.Contains($"Not used for subagents: Spare {_tag}.", text);

        config.SetSubagentWorker(config.Providers[0].RouteId, false);
        host.Send("/agents", vm.Id);
        text = Notes(vm).Last();
        Assert.Contains("Subagents are off", text);
        Assert.Contains("Settings › AI Models", text);
        Assert.Contains("takes no subagents", text);
        Assert.DoesNotContain("0/4 busy", text);
        return Task.CompletedTask;
    });

    // MARK: Another model for subagents

    [Fact]
    public void AWorkerCanUseAnotherModelForSubagentsToo() => UiThread.Run(async () =>
    {
        var worker = Route("Worker", "http://10.0.0.9:8000/v1");
        worker.ChooseSubagents(true);
        worker.SubagentModel = "small-model";
        var host = Host(Config(Route("Main"), worker));
        host.HttpHandlerForTesting = new ModelsServer("""{"data":[{"id":"stub-model","max_model_len":200000},{"id":"vendor/small-model","max_model_len":32000}]}""");
        using var lease = await host.Fleet.AcquireAsync(new FleetRequest { Preferred = "Worker" }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal($"Worker {_tag}", lease.Label);
        Assert.Equal("vendor/small-model", lease.Target.Model); // as the server lists it
        Assert.Equal(32_000, lease.Target.ContextWindow);       // the server's figure for that model
        Assert.True(lease.Target.OwnSettings);
        Assert.Null(lease.Target.Thinking);
    });

    [Fact]
    public void AServerThatServesOneModelIsFollowedWhateverModelSubagentsWereGiven() => UiThread.Run(async () =>
    {
        var worker = Route("Worker", "http://10.0.0.9:8000/v1");
        worker.ChooseSubagents(true);
        worker.SubagentModel = "small-model";
        var host = Host(Config(Route("Main"), worker));
        using var lease = await host.Fleet.AcquireAsync(new FleetRequest { Preferred = "Worker" }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal($"Worker {_tag}", lease.Label);
        Assert.Equal("stub-model", lease.Target.Model);
        Assert.Equal(200_000, lease.Target.ContextWindow);
    });

    [Fact]
    public void SubagentsUseTheirOwnModelOnTheSameProviderAndTheChatKeepsItsOwn() => UiThread.Run(async () =>
    {
        var main = Route("Main");
        main.ContextWindow = 100_000;
        main.MaxOutputTokens = 6_000;
        main.SubagentModel = "small-model";
        var host = Host(Config(main));
        var server = new DelegatingServer();
        host.HttpHandlerForTesting = server;
        var vm = host.NewSession(Project());
        host.Send("please scan", vm.Id);
        await Until(() => !vm.Running && server.Seen.Any(r => r.Answered));

        var side = server.Seen.Where(r => r.LastUser.Contains("count the files", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(side);
        Assert.All(side, r => Assert.Equal("small-model", r.Model));
        Assert.All(side, r => Assert.Equal(4_000, r.MaxTokens)); // no more than that model writes, whatever the chat's may
        Assert.All(server.Seen.Where(r => r.Tools && !r.LastUser.Contains("count the files", StringComparison.Ordinal)), r => Assert.Equal("stub-model", r.Model));
        Assert.Contains(server.Seen, r => r.ToolResult.Contains("Subagent 'scan' finished", StringComparison.Ordinal));
        host.StopAll();
    });

    [Fact]
    public void ThePromptWithoutSubagentsKeepsBackgroundWork()
    {
        var without = AgentHost.WithoutSubagents(AgentHost.DefaultSystemPrompt);
        Assert.DoesNotContain("`delegate`", without);
        Assert.Contains("Background work: Long-running programs (dev servers, game engines, REPLs) go in `process_start`.", without);
        Assert.Contains("queue_task", without);
        Assert.Contains(AgentHost.ParallelWork, AgentHost.DefaultSystemPrompt);
        Assert.Contains("Only one subagent works at a time here", AgentHost.OneSubagentAtATime);
    }

    // MARK: Helpers

    private string Project()
    {
        var project = Path.Combine(_dir, "project");
        Directory.CreateDirectory(project);
        return project;
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 1500 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    private static List<string> Notes(SessionVM vm) =>
        vm.Entries.OfType<MessageEntryVM>().Where(m => m.Role is Model.MessageRole.Notice or Model.MessageRole.Error).Select(m => m.Text).ToList();

    private static HttpResponseMessage Respond(string body, string type = "text/event-stream") =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, type) };

    /// <summary>A server that lists <paramref name="models"/> and answers nothing else.</summary>
    private sealed class ModelsServer(string models) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(request.RequestUri?.AbsolutePath.EndsWith("/models", StringComparison.Ordinal) == true
                ? Respond(models, "application/json")
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    /// <summary>One request as <see cref="DelegatingServer"/> saw it: the model it asked for, how much it may write, and whether
    /// it offered tools.</summary>
    private sealed record Asked(string Model, int? MaxTokens, string LastUser, bool Tools, string ToolResult, bool Answered);

    /// <summary>A server that serves two models — its own and a smaller one that writes at most 4000 tokens — and answers like a chat
    /// that hands one task to a subagent.</summary>
    private sealed class DelegatingServer : HttpMessageHandler
    {
        private readonly Lock _lock = new();
        private readonly List<Asked> _seen = [];

        public IReadOnlyList<Asked> Seen
        {
            get
            {
                lock (_lock) return [.. _seen];
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            if (path.EndsWith("/models", StringComparison.Ordinal))
                return Respond("""{"data":[{"id":"stub-model","max_model_len":200000},{"id":"small-model","max_model_len":64000,"max_tokens":4000}]}""", "application/json");
            if (!path.EndsWith("chat/completions", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NotFound);
            var body = System.Text.Json.Nodes.JsonNode.Parse(request.Content is null ? "{}" : await request.Content.ReadAsStringAsync(cancellationToken));
            static string Text(System.Text.Json.Nodes.JsonNode? node) =>
                node is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
            static int? Number(System.Text.Json.Nodes.JsonNode? node) =>
                node is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<int>(out var number) ? number : null;
            var messages = (body?["messages"] as System.Text.Json.Nodes.JsonArray)?.OfType<System.Text.Json.Nodes.JsonObject>().ToList() ?? [];
            var lastUser = Text(messages.LastOrDefault(m => Text(m["role"]) == "user")?["content"]);
            var lastRole = Text(messages.LastOrDefault()?["role"]);
            var toolResult = lastRole == "tool" ? Text(messages[^1]["content"]) : "";
            var tools = body?["tools"] is System.Text.Json.Nodes.JsonArray { Count: > 0 };
            var model = Text(body?["model"]);
            var maxTokens = Number(body?["max_tokens"]) ?? Number(body?["max_completion_tokens"]);
            string reply;
            var answered = false;
            if (tools && lastRole == "user" && lastUser.Contains("please scan", StringComparison.Ordinal))
            {
                var call = new System.Text.Json.Nodes.JsonObject
                {
                    ["choices"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
                    {
                        ["delta"] = new System.Text.Json.Nodes.JsonObject
                        {
                            ["tool_calls"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
                            {
                                ["index"] = 0,
                                ["id"] = "call_scan",
                                ["type"] = "function",
                                ["function"] = new System.Text.Json.Nodes.JsonObject
                                {
                                    ["name"] = "agent", ["arguments"] = """{"description":"scan","prompt":"count the files"}""",
                                },
                            }),
                        },
                    }),
                };
                reply = $"data: {call.ToJsonString()}\n\n" + """data: {"choices":[{"delta":{},"finish_reason":"tool_calls"}]}""" + "\n\ndata: [DONE]\n\n";
            }
            else
            {
                answered = tools && lastRole == "tool";
                reply = FakeModelServer.Sse(lastUser.Contains("count the files", StringComparison.Ordinal) ? "12 files." : "All done.");
            }
            lock (_lock) _seen.Add(new Asked(model, maxTokens, lastUser, tools, toolResult, answered));
            return Respond(reply);
        }
    }
}
