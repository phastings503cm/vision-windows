using System.Globalization;
using System.Text.Json;

namespace Vision.Core.Tests;

/// <summary>"Allow subagents" on a route (Vision for macOS 0.26: ProviderFoundationTests, RouteDuplicateTests, PlanCatalogTests): what
/// a route nobody decided about does, what a yes and a no do wherever it stands, how many at once, another model for them — and
/// that settings saved before this existed mean what they meant.</summary>
public sealed class ProviderSubagentsTests
{
    private static ProviderProfile Route(bool? subagents = null, int? parallel = null, int? requests = null, string? model = null)
    {
        var route = new ProviderProfile(ProviderKind.OpenAICompat, "R", "http://r.local/v1", "m")
        {
            SubagentParallel = parallel,
            MaxParallelRequests = requests,
            SubagentModel = model,
        };
        if (subagents is { } allow) route.ChooseSubagents(allow);
        return route;
    }

    [Fact]
    public void ARouteWithNoChoiceMadeAllowsSubagentsWhileItLeads()
    {
        Assert.Null(Route().SubagentChoice());
        Assert.True(Route().AllowsSubagents(leading: true));
        Assert.False(Route().AllowsSubagents(leading: false));
        // The user's choice holds in both places.
        foreach (var leading in new[] { true, false })
        {
            Assert.True(Route(subagents: true).AllowsSubagents(leading));
            Assert.False(Route(subagents: false).AllowsSubagents(leading));
        }
        Assert.False(Route(subagents: false).SubagentWorker);
        Assert.True(Route(subagents: false).SubagentsOff);
        Assert.Null(Route(subagents: true).SubagentsOff);
    }

    [Fact]
    public void RoutesFromBeforeTheSettingBehaveAsTheyDid()
    {
        // Earlier builds always wrote subagentWorker, true or false: false was never a choice, only "not a worker".
        const string saved = """{"kind":"openAICompat","name":"Spark","baseUrl":"http://spark:8002/v1","model":"qwen","subagentWorker":false}""";
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var old = JsonSerializer.Deserialize<ProviderProfile>(saved, options)!;
        Assert.Null(old.SubagentChoice());
        Assert.True(old.AllowsSubagents(leading: true));  // a chat on it runs its subagents, as before
        Assert.False(old.AllowsSubagents(leading: false)); // and it takes none from chats on other models, as before
        var worker = JsonSerializer.Deserialize<ProviderProfile>(saved.Replace("false", "true"), options)!;
        Assert.True(worker.AllowsSubagents(leading: false));

        // What this build writes for a route nobody decided about is what the earlier ones wrote.
        var written = JsonSerializer.Serialize(old, new JsonSerializerOptions(options) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
        Assert.DoesNotContain("subagentsOff", written);
        Assert.DoesNotContain("subagentModel", written);

        // A no is remembered across a restart.
        old.ChooseSubagents(false);
        var again = JsonSerializer.Deserialize<ProviderProfile>(JsonSerializer.Serialize(old, options), options)!;
        Assert.False(again.SubagentChoice());
        Assert.Equal(old.RouteId, again.RouteId);
    }

    [Fact]
    public void HowManySubagentsARouteTakesAtOnce()
    {
        Assert.Equal(4, Route().SubagentLimit(leading: true));
        Assert.Equal(2, Route().SubagentLimit(leading: false));
        Assert.Equal(6, Route(parallel: 6).SubagentLimit(leading: true));
        Assert.Equal(6, Route(parallel: 6).SubagentLimit(leading: false));
        Assert.Equal(1, Route(parallel: 0).SubagentLimit(leading: true));
        Assert.Equal(16, Route(parallel: 99).SubagentLimit(leading: true));
        // Never more than the server takes at a time; 0 there means no limit.
        Assert.Equal(1, Route(requests: 1).SubagentLimit(leading: true));
        Assert.Equal(3, Route(parallel: 6, requests: 3).SubagentLimit(leading: false));
        Assert.Equal(3, Route(parallel: 3, requests: 8).SubagentLimit(leading: false));
        Assert.Equal(4, Route(requests: 0).SubagentLimit(leading: true));
    }

    [Fact]
    public void AModelForSubagentsIsKeptOnlyWhenItIsAnotherOne()
    {
        Assert.Null(Route().OtherSubagentModel());
        Assert.Null(Route(model: "  ").OtherSubagentModel());
        Assert.Null(Route(model: "m").OtherSubagentModel());
        Assert.Equal("small", Route(model: " small ").OtherSubagentModel());
    }

    [Fact]
    public void AnotherModelDoesNotInheritWhatDescribesTheRoutesOwn()
    {
        var route = new ProviderProfile(ProviderKind.OpenAICompat, "Fireworks", "https://api.fireworks.ai/inference/v1", "big")
        {
            ContextWindow = 1_000_000, MaxOutputTokens = 64_000, ReasoningEffort = "high", Vision = false, Temperature = 0.4,
            ApiKey = "fw-key", CustomHeaders = new() { ["X-Org"] = "1" },
        };
        var forSubagents = route.SubagentProfile("small");
        Assert.Equal(("small", (int?)null, (int?)null, (string?)null, (bool?)null), (forSubagents.Model, forSubagents.ContextWindow,
            forSubagents.MaxOutputTokens, forSubagents.ReasoningEffort, forSubagents.Vision));
        // The same service, address and key.
        Assert.Equal((route.BaseUrl, route.ApiKey, 0.4, "1"), (forSubagents.BaseUrl, forSubagents.ApiKey, forSubagents.Temperature ?? 0, forSubagents.CustomHeaders!["X-Org"]));
        Assert.Equal("big", route.Model);
    }

    [Fact]
    public void AServerWithOneModelHasNoOtherToOffer()
    {
        Assert.False(ProviderSubagents.Serves(["qwen"], "qwen-small"));
        Assert.False(ProviderSubagents.Serves(["qwen"], "qwen"));
        Assert.True(ProviderSubagents.Serves(["qwen", "Qwen/qwen-small"], "qwen-small"));
        Assert.False(ProviderSubagents.Serves(["qwen", "llama"], "mistral"));
    }

    [Fact]
    public void TheNumbersOfferedStayWithinWhatTheServerTakes()
    {
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 10, 12, 16], ProviderSubagents.Choices(Route(), leading: true));
        Assert.Equal([1, 2, 3], ProviderSubagents.Choices(Route(requests: 3), leading: true));
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 12, 16], ProviderSubagents.Choices(Route(parallel: 9), leading: false)); // the one that holds
    }

    [Fact]
    public void TheModelMenuListsTheOthersTheServerHas()
    {
        Assert.Equal(["small", "tiny"], ProviderSubagents.ModelChoices(Route(), ["m", "small", "tiny", "small"]));
        Assert.Equal(["typed", "small"], ProviderSubagents.ModelChoices(Route(model: "typed"), ["m", "small"]));
    }

    [Fact]
    public void PlansAndBillsAreMentionedOnlyWhereThereIsOne()
    {
        var own = new ProviderProfile(ProviderKind.OpenAICompat, "Spark", "http://10.0.0.5:8000/v1", "qwen");
        var bedrock = new ProviderProfile(ProviderKind.Bedrock, "Amazon Bedrock", "https://bedrock-runtime.us-east-1.amazonaws.com", "claude");
        var plan = new ProviderProfile(ProviderKind.OpenAICompat, "Qwen", "https://coding.dashscope.aliyuncs.com/v1", "qwen3.7-plus") { InteractiveOnly = true };
        var hosted = new ProviderProfile(ProviderKind.OpenAICompat, "Kimi", "https://api.kimi.ai/coding/v1", "k3.1-pro");
        Assert.Null(ProviderSubagents.Cost([own]));
        Assert.Equal("Subagents on Amazon Bedrock are billed to your AWS account: more at once, a faster bill.", ProviderSubagents.Cost([own, bedrock]));
        Assert.Equal("More subagents at once use up your plan faster: Qwen.", ProviderSubagents.Cost([plan]));
        Assert.Equal("More subagents at once use up the plan or the bill faster: Amazon Bedrock, Kimi.", ProviderSubagents.Cost([bedrock, hosted]));
        Assert.False(own.IsMetered());
        Assert.True(hosted.IsMetered());
    }

    [Fact]
    public void ACopyKeepsANoButNotTheModelForSubagents()
    {
        var off = Route(subagents: false, model: "small");
        var copy = off.Duplicate([off]);
        Assert.False(copy.SubagentChoice()); // like the plan's terms, a no says what may be done with this account
        Assert.Null(copy.SubagentModel);      // a copy is made to try another model: its subagents use that one
        var on = Route(subagents: true);
        Assert.Null(on.Duplicate([on]).SubagentChoice()); // a yes is a role, which a copy starts without
    }

    [Fact]
    public void AGuideThatSavesARouteAgainKeepsItsSubagentSettings()
    {
        var before = Route(subagents: false, parallel: 3, model: "small");
        var again = Route();
        again.KeepSubagentSettings(before);
        Assert.Equal(((bool?)false, (int?)3, "small"), (again.SubagentChoice(), again.SubagentParallel, again.SubagentModel));
        // Told to make it a subagent server, the guide's own answer wins.
        var told = Route(subagents: true);
        told.KeepSubagentSettings(before);
        Assert.True(told.SubagentChoice());
    }

    [Fact]
    public void TheModelSubagentsUseMovesOffARetiredOneToo()
    {
        // It is stored apart from the route's own: left behind, every subagent request would fail.
        const string base_ = "https://api.kimi.ai/coding/v1";
        var helper = new ProviderProfile(ProviderKind.OpenAICompat, "Kimi Code", base_, "k3.1-pro") { SubagentModel = "k3" };
        var both = new ProviderProfile(ProviderKind.OpenAICompat, "Kimi 2", base_, "k3-256k") { SubagentModel = "k3" };
        var own = new ProviderProfile(ProviderKind.OpenAICompat, "Box", "http://10.0.0.5:8000/v1", "big") { SubagentModel = "k3" };
        var (routes, moves) = SubscriptionPlans.MovingOffRetiredModels([helper, both, own]);
        Assert.Equal(["k3.1-pro", "k3.1-pro", "k3"], routes.Select(r => r.SubagentModel));
        Assert.Equal(["k3.1-pro", "k3.1-pro", "big"], routes.Select(r => r.Model));
        Assert.Equal(["Kimi 2"], moves.Select(m => m.From.Name)); // only a route's own model is part of its identity
        var other = new ProviderProfile(ProviderKind.OpenAICompat, "Kimi 3", base_, "kimi-k3.1-max") { SubagentModel = "k3-256k" };
        Assert.Equal("k3.1-pro", SubscriptionPlans.MovingOffRetiredModels([other]).Routes[0].SubagentModel);
        Assert.Equal("k3", helper.SubagentModel); // the routes given are left as they were
    }

    // MARK: A chat's pool

    private static SubagentRouteFacts Facts(string name, bool enlisted = true, int? parallel = null, int? requests = null, bool interactiveOnly = false) => new()
    {
        RouteId = name + "|m", Name = name, Model = "m", Kind = SubagentKind.Bedrock, BaseUrl = "https://" + name + ".example", Enlisted = enlisted,
        Private = true, Parallel = parallel, MaxRequests = requests, InteractiveOnly = interactiveOnly,
    };

    private static SubagentPool Pool(IReadOnlyList<SubagentRouteFacts> routes, SubagentRouteFacts chat, bool homeTakes = true, bool overflow = true,
                                     bool unattended = false) =>
        SubagentPool.Build(routes, chat, guardianSignedIn: true, sensitive: false, shieldOn: true, unattended: unattended, overflow: overflow, homeTakes: homeTakes);

    [Fact]
    public void ThePlacesAreThoseTheTasksOfAChatMayGoTo()
    {
        var chat = Facts("spark", parallel: 4);
        var routes = new[] { Facts("qwen", parallel: 3, interactiveOnly: true), Facts("spare", enlisted: false, parallel: 8) };
        Assert.Equal(7, Pool(routes, chat).Places);
        Assert.Equal(4, Pool(routes, chat, unattended: true).Places); // the queue and a goal keep off a plan for interactive use only
        Assert.Equal(3, Pool(routes, chat, overflow: false).Places);   // the chat's own model is kept free
        Assert.Equal(4, Pool(routes, chat, overflow: false, unattended: true).Places); // but takes them when no other server may

        // Only such a plan allows subagents: a chat has them, unattended work has none to offer.
        Assert.Equal(3, Pool(routes, chat, homeTakes: false).Places);
        Assert.Equal(0, Pool(routes, chat, homeTakes: false, unattended: true).Places);
        Assert.Equal(0, Pool([], chat, homeTakes: false).Places);
        Assert.Null(Pool([], chat, homeTakes: false).Primary);
        Assert.Equal(["qwen", "primary"], Pool(routes, chat).Used.Select(e => e.Id));
        Assert.Equal(["qwen"], Pool(routes, chat, overflow: false).Used.Select(e => e.Id));
    }

    [Fact]
    public void AChatsOwnModelTakesNoMoreAtOnceThanItsServer()
    {
        var pool = Pool([], Facts("ollama", requests: 1));
        Assert.Equal(1, pool.Primary!.Parallel);
        Assert.Equal(1, pool.Places);
        // The catalogue changes with it (the engine is rebuilt).
        Assert.NotEqual(Pool([], Facts("ollama")).Signature, pool.Signature);
    }

    // MARK: Who else waits

    [Fact]
    public void AStoppedRouteHoldIsToldToWhoeverWatches()
    {
        var cooldown = new RouteCooldown();
        var start = new DateTimeOffset(2027, 1, 15, 9, 0, 0, TimeSpan.Zero);
        var told = new List<string>();
        var listening = true;
        cooldown.Observe(key =>
        {
            // It may look: the hold is in place and the lock is free.
            var left = (cooldown.Active(key, start)?.Until ?? start) - start;
            told.Add($"{key} {(int)left.TotalSeconds}");
            return listening;
        });
        cooldown.HoldFor("a", TimeSpan.FromSeconds(10), 429, "", start);
        cooldown.HoldFor("a", TimeSpan.FromSeconds(5), 429, "", start); // it rests longer already
        cooldown.HoldFor("b", TimeSpan.Zero, 429, "", start);            // no wait at all
        listening = false;
        cooldown.HoldFor("a", TimeSpan.FromSeconds(20), 429, "", start);
        Assert.Equal(["a 10", "a 20"], told);
        cooldown.HoldFor("c", TimeSpan.FromSeconds(10), 429, "", start); // a listener that is gone isn't told again
        Assert.Equal(2, told.Count);
    }

    [Fact]
    public async Task SubagentsQueueBehindEveryOtherRequestAndThePositionsSaySo()
    {
        var gate = new ModelRequestGate();
        const string key = "polite.test:80";
        var blocker = await gate.AcquireAsync(key, 1);
        var order = new List<string>();
        var positions = new List<string>();

        Task Waiter(string name, bool subagent) => Task.Run(async () =>
        {
            ModelRequestGate.IsSubagent = subagent;
            using var slot = await gate.AcquireAsync(key, 1, ahead =>
            {
                lock (positions) positions.Add($"{name}:{ahead?.ToString(CultureInfo.InvariantCulture) ?? "go"}");
            });
            lock (order) order.Add(name);
        });
        string? Position(string name)
        {
            lock (positions) return positions.LastOrDefault(p => p.StartsWith(name + ":", StringComparison.Ordinal));
        }
        async Task Until(Func<bool> condition)
        {
            for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
            Assert.True(condition());
        }

        var sub1 = Waiter("sub1", true);
        await Until(() => Position("sub1") == "sub1:0");
        var sub2 = Waiter("sub2", true);
        await Until(() => Position("sub2") == "sub2:1");
        // The user's own chats come later and go first; the subagents hear that they moved back.
        var chat1 = Waiter("chat1", false);
        await Until(() => Position("chat1") == "chat1:0" && Position("sub2") == "sub2:2");
        var chat2 = Waiter("chat2", false);
        await Until(() => Position("chat2") == "chat2:1" && Position("sub2") == "sub2:3");
        Assert.Equal("sub1:2", Position("sub1"));
        Assert.Equal(4, gate.Load(key).Waiting);

        blocker.Dispose();
        await Task.WhenAll(chat1, chat2, sub1, sub2).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["chat1", "chat2", "sub1", "sub2"], order); // first come, first served within each kind
        foreach (var name in new[] { "chat1", "chat2", "sub1", "sub2" }) Assert.Equal(name + ":go", Position(name));
        Assert.Equal(0, gate.Load(key).Running);
        Assert.False(ModelRequestGate.IsSubagent); // a request is the chat's own unless it says otherwise
    }

    [Fact]
    public async Task ChatsThatKeepAServerBusyDontHoldASubagentOffForEver()
    {
        // Chats that ask again as soon as they are answered: there is always one of them in line.
        var gate = new ModelRequestGate();
        const string key = "busy.test:80";
        var blocker = await gate.AcquireAsync(key, 1);
        var order = new List<string>();
        var sub = Task.Run(async () =>
        {
            ModelRequestGate.IsSubagent = true;
            using var slot = await gate.AcquireAsync(key, 1);
            lock (order) order.Add("sub");
        });
        async Task Until(Func<bool> condition)
        {
            for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
            Assert.True(condition());
        }
        await Until(() => gate.Load(key).Waiting == 1);
        var chats = new List<Task>();
        for (var number = 1; number <= 7; number++)
        {
            var name = "chat" + number;
            chats.Add(Task.Run(async () =>
            {
                using var slot = await gate.AcquireAsync(key, 1);
                lock (order) order.Add(name);
            }));
            var expected = number + 1;
            await Until(() => gate.Load(key).Waiting == expected);
        }
        blocker.Dispose();
        await Task.WhenAll([sub, .. chats]).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(4, ModelRequestGate.MostAheadOfASubagent);
        Assert.Equal(["chat1", "chat2", "chat3", "chat4", "sub", "chat5", "chat6", "chat7"], order);
        Assert.Equal(0, gate.Load(key).Running);
    }

    [Fact]
    public async Task AStoppedChatRequestLetsTheSubagentsBehindItMoveUp()
    {
        var gate = new ModelRequestGate();
        const string key = "polite-stop.test:80";
        var blocker = await gate.AcquireAsync(key, 1);
        var heard = new List<int?>();
        List<int?> Heard()
        {
            lock (heard) return [.. heard];
        }
        async Task Until(Func<bool> condition)
        {
            for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
            Assert.True(condition());
        }
        var sub = Task.Run(async () =>
        {
            ModelRequestGate.IsSubagent = true;
            using var slot = await gate.AcquireAsync(key, 1, ahead =>
            {
                lock (heard) heard.Add(ahead);
            });
        });
        await Until(() => Heard().SequenceEqual([0]));
        using var stop = new CancellationTokenSource();
        var chat = Task.Run(async () =>
        {
            using var slot = await gate.AcquireAsync(key, 1, cancellationToken: stop.Token);
        });
        await Until(() => Heard().SequenceEqual([0, 1]));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => chat.WaitAsync(TimeSpan.FromSeconds(5)));
        await Until(() => Heard().SequenceEqual([0, 1, 0]));
        blocker.Dispose();
        await sub.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new int?[] { 0, 1, 0, null }, Heard());
    }

    [Fact]
    public async Task ASubagentTakesAFreeSlotLikeAnyOther()
    {
        var gate = new ModelRequestGate();
        Assert.False(ModelRequestGate.IsSubagent); // a request is the chat's own unless it says otherwise
        var slot = await Task.Run(async () =>
        {
            ModelRequestGate.IsSubagent = true;
            return await gate.AcquireAsync("free.test:80", 1);
        });
        Assert.Equal(1, gate.Load("free.test:80").Running);
        slot.Dispose();
        Assert.Equal(0, gate.Load("free.test:80").Running);
        Assert.False(ModelRequestGate.IsSubagent); // and it stays with the flow that set it
    }

    // MARK: Background agents

    [Fact]
    public async Task TheBackgroundLimitFollowsTheModelServers()
    {
        Assert.Equal([4, 4, 4, 7, 12, 12], new[] { 0, 1, 4, 7, 12, 40 }.Select(BackgroundAgents.Limit));
        var extra = 0;
        var pool = new BackgroundAgents(() => 1 + extra);
        bool Launch() => pool.Launch("long", async ct =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            return (true, "");
        }).Job is not null;
        Assert.Equal(1, pool.MaxConcurrent);
        Assert.True(Launch());
        Assert.False(Launch());
        extra = 1;
        Assert.Equal(2, pool.MaxConcurrent);
        Assert.True(Launch()); // it is asked anew each time
        Assert.False(Launch());
        pool.StopAll();
        await Task.Delay(20);
    }

    [Fact]
    public async Task AgentStatusNamesTheFilesAnAgentChangedAndTheOnesItLeft()
    {
        using var root = new TempDirectory("vision-background");
        var pool = new BackgroundAgents();
        var context = new ToolContext
        {
            Workspace = root.Path, Policy = new PermissionPolicy(PermissionPreset.FullAccess, root.Path), Client = new ScriptedClient(),
            Registry = new ToolRegistry([]), BackgroundAgents = pool,
        };
        var (job, _) = pool.Launch("api", _ => Task.FromResult((true, "built it")),
            () => [new FileChange(root["a.ts"], FileChangeKind.Created)], () => [new RefusedFile("b.ts", "UI")]);
        Assert.NotNull(job);
        await pool.WaitAsync(job.Id, TimeSpan.FromSeconds(5));
        var status = (await new AgentStatusTool().ExecuteAsync("""{"id":"bg-1"}""", context, default)).Output;
        Assert.Contains("built it\n\nFiles changed: a.ts (new)\nNot changed, because another agent had them at the time: b.ts (“UI” had it).", status);
        var notice = BackgroundAgents.Notice([pool.Job(job.Id)!], root.Path);
        Assert.Contains("Files changed: a.ts (new)", notice);
    }

    // MARK: Where they are

    [Fact]
    public void TheBarDoesNotSaySubagentsWaitWhileTheyWorkOnTheOnlyServer()
    {
        var start = DateTimeOffset.UnixEpoch;
        AgentRunInfo Run(string? server, string activity) => new("id", "d", "general", false, start) { Server = server, Activity = activity };
        // A lone server isn't named: working on it, they are nowhere in particular.
        Assert.Equal("", AgentRunInfo.Summary([Run(null, "thinking"), Run(null, "grep: x")]));
        Assert.Equal("waiting ×2", AgentRunInfo.Summary([Run(null, "waiting for a free server"), Run(null, "waiting for files another agent is changing"), Run(null, "thinking")]));
        Assert.Equal("Spark 2 ×2 · Amazon Bedrock", AgentRunInfo.Summary([Run("Amazon Bedrock", "thinking"), Run("Spark 2", "x"), Run("Spark 2", "y")]));
        Assert.True(Run(null, "waiting until 14:05: the provider asked to slow down").IsWaiting);
        Assert.False((Run(null, "waiting for a free server") with { Status = AgentRunStatus.Done }).IsWaiting);
    }

    // MARK: A subagent that can move doesn't sit out a long wait

    [Fact]
    public async Task ARetryThatWouldWaitLongerThanAllowedGivesUp()
    {
        var client = new FlakyClient(() => LlmException.Throttled(429, TimeSpan.FromMinutes(10), "slow down"), failures: 1, then: new ScriptedClient(new Turn("ok")));
        using var root = new TempDirectory("vision-longest");
        var engine = Engine.AutoApproving(client, new ToolRegistry([]), "system",
            new EngineConfig("m") { Retry = RetryPolicy.Standard with { LongestWait = TimeSpan.FromMinutes(2) } },
            root.Path, new PermissionPolicy(PermissionPreset.FullAccess, root.Path));
        await Assert.ThrowsAsync<LlmException>(() => engine.RunAsync([], "go").WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Single(client.Requests);
    }
}
