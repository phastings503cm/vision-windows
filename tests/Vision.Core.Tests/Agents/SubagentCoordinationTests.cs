using System.Runtime.CompilerServices;

namespace Vision.Core.Tests;

/// <summary>One step a scripted subagent takes: tool calls, a final text, or an error — after its gate opens, when it has one.</summary>
internal sealed record TaskStep(IReadOnlyList<ToolCall>? Calls = null, string Text = "", TaskCompletionSource? Gate = null, Exception? Error = null);

/// <summary>A model that answers each subagent by the key word in its task ("ONE", "TWO"): its next step every time it is asked.
/// The steps are taken in order per word; a step's gate keeps that answer back until the test opens it.</summary>
internal sealed class TaskClient(Dictionary<string, TaskStep[]> script) : ILlmClient
{
    private readonly Lock _lock = new();
    private readonly List<(string Word, LlmRequest Request)> _requests = [];

    public IReadOnlyList<LlmRequest> Requests(string word)
    {
        lock (_lock) return _requests.Where(r => r.Word == word).Select(r => r.Request).ToList();
    }

    public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var task = request.Messages.FirstOrDefault(m => m.Role == MessageRole.User)?.Content ?? "";
        var word = script.Keys.FirstOrDefault(k => task.Contains(k, StringComparison.Ordinal)) ?? "";
        int index;
        lock (_lock)
        {
            index = _requests.Count(r => r.Word == word);
            _requests.Add((word, request));
        }
        var steps = script.GetValueOrDefault(word) ?? [];
        var step = index < steps.Length ? steps[index] : new TaskStep(Text: "done");
        if (step.Gate is { } gate) await gate.Task.WaitAsync(cancellationToken);
        await Task.Yield();
        if (step.Error is { } error) throw error;
        if (step.Text.Length > 0) yield return new LlmStreamEvent.Text(step.Text);
        yield return new LlmStreamEvent.Done(step.Calls ?? [], "stop", null);
    }

    public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>(["tasks"]);
}

/// <summary>Subagents side by side, with the harness keeping them out of each other's way: whose files are whose, who waits for
/// whom, what each is told about the others, and what the main agent hears at the end (Vision for macOS 0.26:
/// SubagentCoordinationTests.swift).</summary>
public sealed class SubagentCoordinationTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-coordination");
    private static readonly Claimant Main = new("chat:chat", "the main agent", "chat", IsSubagent: false);
    private static readonly RetryPolicy Fast = RetryPolicy.Standard with { Delay = _ => TimeSpan.Zero };

    public void Dispose() => _root.Dispose();

    private ToolContext Context(ILlmClient client, WorkspaceClaims? claims, AgentFleet? fleet = null, BackgroundAgents? background = null,
                                params IToolExecutor[] tools) => new()
    {
        Workspace = _root.Path,
        Policy = new PermissionPolicy(PermissionPreset.FullAccess, _root.Path),
        Client = client,
        Registry = new ToolRegistry(tools.Length > 0 ? tools : [new WriteFileTool(), new EditTool()]),
        Model = "parent",
        BackgroundAgents = background,
        Fleet = fleet,
        Retry = Fast,
        ProcessOwner = "chat",
        Claims = claims,
        Claimant = Main,
        Seen = new SeenFiles(),
    };

    private static ToolCall Write(string file, string content) =>
        new(Guid.NewGuid().ToString("N"), "write_file", Args.Json(new { file_path = file, content }));

    private string? Text(string relative) => File.Exists(_root[relative]) ? File.ReadAllText(_root[relative]) : null;

    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task<bool> Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
        return condition();
    }

    private static Task<ToolResult> Run(IToolExecutor tool, object arguments, ToolContext context) =>
        tool.ExecuteAsync(arguments as string ?? Args.Json(arguments), context, CancellationToken.None);

    private static IEnumerable<string> ToolResults(LlmRequest? request) =>
        request?.Messages.Where(m => m.Role == MessageRole.Tool).Select(m => m.Content ?? "") ?? [];

    // MARK: Files

    [Fact]
    public async Task ASecondTaskIsRefusedAFileTheFirstIsChangingAndTheMainAgentHearsOfIt()
    {
        var claims = new WorkspaceClaims(TimeSpan.FromMilliseconds(20));
        var firstMayEnd = Gate();
        var secondMayWrite = Gate();
        var client = new TaskClient(new()
        {
            ["ONE"] = [new([Write("shared.txt", "one")]), new(Text: "one is done", Gate: firstMayEnd)],
            ["TWO"] = [new([Write("shared.txt", "two"), Write("own.txt", "two")], Gate: secondMayWrite), new(Text: "two is done")],
        });
        var context = Context(client, claims);
        var run = Run(new DelegateTool(), """{"tasks":[{"description":"first","prompt":"ONE"},{"description":"second","prompt":"TWO"}]}""", context);
        Assert.True(await Eventually(() => claims.Working.Any(w => w.Claimant.Name == "first" && w.Files.SequenceEqual(["shared.txt"]))));
        // The chat's own agent is told the same.
        var own = await Run(new WriteFileTool(), new { file_path = "shared.txt", content = "main" }, context);
        Assert.Contains("being changed by your agent, “first”", own.Output);

        secondMayWrite.SetResult();
        Assert.True(await Eventually(() => claims.Working.All(w => w.Claimant.Name != "second")));
        firstMayEnd.SetResult();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("one", Text("shared.txt"));
        Assert.Equal("two", Text("own.txt"));
        Assert.StartsWith("Delegated 2 tasks: 2 finished, 0 failed.", result.Output);
        Assert.Contains("one is done\n\nFiles changed: shared.txt (new)", result.Output);
        Assert.Contains("two is done\n\nFiles changed: own.txt (new)", result.Output);
        Assert.Contains("## Left for you", result.Output);
        Assert.Contains("- shared.txt: task 2 was to change it, but “first” had it", result.Output);
        Assert.Empty(claims.Working);
        Assert.Contains(ToolResults(client.Requests("TWO").LastOrDefault()), told => told.StartsWith("Error: shared.txt is being changed by another agent, “first”", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheFilesATaskNamesAreItsOwnFromTheStart()
    {
        var claims = new WorkspaceClaims(TimeSpan.FromMilliseconds(20));
        var gate = Gate();
        var client = new TaskClient(new() { ["ONE"] = [new(Text: "done", Gate: gate)] });
        var context = Context(client, claims);
        var run = Run(new AgentTool(), """{"description":"styles","prompt":"ONE","files":"web/*.css, web/js/"}""", context);
        Assert.True(await Eventually(() => client.Requests("ONE").Count == 1));
        foreach (var file in new[] { "web/main.css", "web/js/app.js" })
        {
            var result = await Run(new WriteFileTool(), new { file_path = file, content = "x" }, context);
            Assert.Contains("“styles”", result.Output);
        }
        var free = await Run(new WriteFileTool(), new { file_path = "web/index.html", content = "x" }, context);
        Assert.False(free.Output.StartsWith("Error", StringComparison.Ordinal), free.Output);
        Assert.Contains("Kept for you until you finish: web/*.css, web", client.Requests("ONE")[0].SystemPrompt);
        gate.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        var later = await Run(new WriteFileTool(), new { file_path = "web/main.css", content = "x" }, context);
        Assert.False(later.Output.StartsWith("Error", StringComparison.Ordinal), later.Output);
    }

    [Fact]
    public async Task ATaskThatNamesTheWholeProjectLocksNobodyOutOfIt()
    {
        var claims = new WorkspaceClaims(TimeSpan.FromMilliseconds(20));
        var gate = Gate();
        var client = new TaskClient(new() { ["ONE"] = [new([Write("a.txt", "x")]), new(Text: "done", Gate: gate)] });
        var context = Context(client, claims);
        var run = Run(new AgentTool(), """{"description":"tidy","prompt":"ONE","files":["**/*"]}""", context);
        Assert.True(await Eventually(() => client.Requests("ONE").Count == 2));
        Assert.Equal(["a.txt"], Assert.Single(claims.Working).Files); // it has what it began to change
        var free = await Run(new WriteFileTool(), new { file_path = "b.txt", content = "x" }, context);
        Assert.False(free.Output.StartsWith("Error", StringComparison.Ordinal), free.Output);
        var taken = await Run(new WriteFileTool(), new { file_path = "a.txt", content = "y" }, context);
        Assert.Contains("“tidy”", taken.Output);
        Assert.DoesNotContain("Kept for you", client.Requests("ONE")[0].SystemPrompt);
        gate.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        // In a fan-out it still doesn't run next to one that changes files.
        var shared = new ConcurrencyClient();
        await Run(new DelegateTool(), """{"tasks":[{"prompt":"a","files":["."]},{"prompt":"b","files":["src/b.ts"]}]}""", Context(shared, new WorkspaceClaims()));
        Assert.Equal(1, shared.Peak);
    }

    /// <summary>Tasks that share a file run one after the other, and the later one doesn't know what the first made of it.</summary>
    [Fact]
    public async Task TheSecondTaskOnAFileLooksAtItBeforeItWritesItOver()
    {
        var read = new ToolCall("read", "read_file", """{"file_path":"shared.txt"}""");
        var client = new TaskClient(new()
        {
            ["ONE"] = [new([Write("shared.txt", "one")]), new(Text: "done")],
            ["TWO"] = [new([Write("shared.txt", "two")]), new([read]), new([Write("shared.txt", "one and two")]), new(Text: "done")],
        });
        var result = await Run(new DelegateTool(),
            """{"tasks":[{"description":"first","prompt":"ONE","files":["shared.txt"]},{"description":"second","prompt":"TWO","files":["shared.txt"]}]}""",
            Context(client, new WorkspaceClaims(), tools: [new WriteFileTool(), new ReadFileTool()]));
        Assert.StartsWith("Delegated 2 tasks: 2 finished, 0 failed.", result.Output);
        var told = ToolResults(client.Requests("TWO").LastOrDefault()).ToList();
        Assert.StartsWith("Error: another agent, “first”, worked on shared.txt", told.FirstOrDefault() ?? "");
        Assert.Equal("one and two", Text("shared.txt"));
    }

    // MARK: Files and servers

    [Fact]
    public async Task NobodyWaitsForATaskThatHasNoServerYet()
    {
        var claims = new WorkspaceClaims(TimeSpan.FromSeconds(60));
        var client = new TaskClient(new() { ["ONE"] = [new(Text: "done")] });
        var fleet = new AgentFleet();
        fleet.Configure([FleetTestSupport.Server("main", client, primary: true, max: 1)]);
        var busy = await fleet.AcquireAsync(null, default);
        var context = Context(new ScriptedClient(), claims, fleet);
        var run = Run(new AgentTool(), """{"description":"one","prompt":"ONE","files":["b.txt"]}""", context);
        Assert.True(await Eventually(() => fleet.Waiting == 1));
        // Asked again it would wait for one at work.
        for (var i = 0; i < 2; i++)
        {
            var own = await Run(new WriteFileTool(), new { file_path = "b.txt", content = "x" }, context).WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Contains("“one” (it is waiting for a model server)", own.Output);
        }
        busy.Dispose();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.StartsWith("Subagent 'one' finished.", result.Output);
        Assert.Empty(claims.Working);
    }

    [Fact]
    public async Task ATaskHasTheFilesThatGotFreeWhileItWaitedForAServer()
    {
        var claims = new WorkspaceClaims(TimeSpan.FromMilliseconds(20));
        var gate = Gate();
        var client = new TaskClient(new() { ["ONE"] = [new(Text: "done", Gate: gate)] });
        var fleet = new AgentFleet();
        fleet.Configure([FleetTestSupport.Server("main", client, primary: true, max: 1)]);
        var busy = await fleet.AcquireAsync(null, default);
        var other = new Claimant("other", "other", "chat");
        claims.Begin(other, _root.Path);
        claims.TakeNow([ClaimPath.Of(_root["a.txt"], _root.Path)], other);
        var context = Context(new ScriptedClient(), claims, fleet);
        var run = Run(new AgentTool(), """{"description":"one","prompt":"ONE","files":["a.txt"]}""", context);
        Assert.True(await Eventually(() => fleet.Waiting == 1));
        claims.End(other);
        busy.Dispose();
        Assert.True(await Eventually(() => client.Requests("ONE").Count == 1));
        Assert.Equal(["a.txt"], claims.Working.Single(w => w.Claimant.Name == "one").Files);
        var told = client.Requests("ONE")[0].SystemPrompt;
        Assert.Contains("Kept for you until you finish: a.txt", told);
        Assert.DoesNotContain("Another agent is still changing files", told);
        gate.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task AFileRefusedAtFirstAndChangedLaterIsntLeftOver()
    {
        var claims = new WorkspaceClaims(TimeSpan.FromSeconds(4));
        var client = new TaskClient(new() { ["ONE"] = [new([Write("a.txt", "x")]), new([Write("a.txt", "y")]), new(Text: "done")] });
        var other = new Claimant("other", "other", "chat");
        claims.Begin(other, _root.Path);
        claims.TakeNow([ClaimPath.Of(_root["a.txt"], _root.Path)], other);
        var run = Run(new AgentTool(), """{"description":"one","prompt":"ONE"}""", Context(client, claims));
        // The second time it asks, it waits; then the other one is done.
        Assert.True(await Eventually(() => claims.WaitingCount == 1));
        claims.End(other);
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("y", Text("a.txt"));
        Assert.EndsWith("Files changed: a.txt (new)", result.Output);
        Assert.DoesNotContain("Not changed", result.Output);
    }

    /// <summary>The claim is the task's: the attempt on the next server goes on with the file the first one began.</summary>
    [Fact]
    public async Task ATaskKeepsItsFilesWhenItMovesToAnotherServer()
    {
        var claims = new WorkspaceClaims();
        var gate = Gate();
        var dying = new TaskClient(new()
        {
            ["ONE"] = [new([Write("a.txt", "x")]), new(Error: LlmException.Connection("gone")), new(Error: LlmException.Connection("gone")),
                       new(Error: LlmException.Connection("gone"))],
        });
        var next = new TaskClient(new() { ["ONE"] = [new([Write("a.txt", "y")], Gate: gate), new(Text: "done after all")] });
        var fleet = new AgentFleet();
        fleet.Configure([FleetTestSupport.Server("main", next, primary: true), FleetTestSupport.Server("spark-2", dying)]);
        var run = Run(new AgentTool(), """{"description":"one","prompt":"ONE"}""", Context(new ScriptedClient(), claims, fleet));
        Assert.True(await Eventually(() => next.Requests("ONE").Count == 1));
        Assert.Equal(["a.txt"], Assert.Single(claims.Working).Files); // between two attempts it is still its file
        gate.SetResult();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("done after all", result.Output);
        Assert.DoesNotContain("Not changed", result.Output);
        Assert.Equal("y", Text("a.txt"));
        Assert.Empty(claims.Working);
    }

    [Fact]
    public async Task ATaskDoesntSitOutALongRestWhenAnotherServerMayTakeIt()
    {
        var resting = new FlakyClient(() => LlmException.Throttled(429, TimeSpan.FromSeconds(600), "slow down"));
        var next = new TaskClient(new() { ["ONE"] = [new(Text: "done elsewhere")] });
        var fleet = new AgentFleet();
        fleet.Configure([FleetTestSupport.Server("main", next, primary: true), FleetTestSupport.Server("hosted", resting)]);
        var context = Context(new ScriptedClient(), new WorkspaceClaims(), fleet);
        var result = await Run(new AgentTool(), """{"description":"one","prompt":"ONE"}""", context).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("done elsewhere", result.Output);
        Assert.Single(resting.Requests);
    }

    [Fact]
    public async Task AnAgentThatOnlyReadsKeepsNoFiles()
    {
        var claims = new WorkspaceClaims();
        var gate = Gate();
        var client = new TaskClient(new() { ["ONE"] = [new(Text: "done", Gate: gate)] });
        var context = Context(client, claims);
        var run = Run(new AgentTool(), """{"description":"look","prompt":"ONE","agent_type":"explore","files":["src/"]}""", context);
        Assert.True(await Eventually(() => client.Requests("ONE").Count == 1));
        Assert.Empty(Assert.Single(claims.Working).Files);
        gate.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>A program a subagent starts keeps files from the others as a command does, so what its command changes is in the
    /// report too.</summary>
    [Fact]
    public async Task WhatAProgramItStartedChangesIsInTheReport()
    {
        var start = new ToolCall("p", ProcessStartTool.ToolName, Args.Json(new { command = "echo hi > page.html" }));
        var client = new TaskClient(new() { ["ONE"] = [new([start]), new(Text: "started it")] });
        var result = await Run(new AgentTool(), """{"description":"one","prompt":"ONE"}""", Context(client, new WorkspaceClaims(), tools: [new StartedTool()]));
        Assert.EndsWith("Files changed: page.html", result.Output);
    }

    /// <summary>process_start that starts nothing.</summary>
    private sealed class StartedTool : IToolExecutor
    {
        public string Name => ProcessStartTool.ToolName;
        public ToolSpec Spec => new(Name, "Start a program", """{"type":"object","properties":{"command":{"type":"string"}}}""");

        public Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new ToolResult("Started p-1."));
    }

    // MARK: However it ends

    [Fact]
    public async Task NothingIsLeftBehindHoweverASubagentEnds()
    {
        var claims = new WorkspaceClaims();
        var done = new TaskClient(new() { ["ONE"] = [new([Write("a.txt", "x")]), new(Text: "done")] });
        await Run(new AgentTool(), """{"description":"done","prompt":"ONE","files":["b.txt"]}""", Context(done, claims));
        Assert.Empty(claims.Working);

        var failing = new TaskClient(new() { ["ONE"] = [new([Write("a.txt", "x")]), new(Error: LlmException.Http(401, "no key"))] });
        var failed = await Run(new AgentTool(), """{"description":"failed","prompt":"ONE"}""", Context(failing, claims));
        Assert.StartsWith("Subagent 'failed' failed", failed.Output);
        Assert.Empty(claims.Working);

        // Stopped while it works.
        var gate = Gate();
        var stopped = new TaskClient(new() { ["ONE"] = [new([Write("a.txt", "y")]), new(Text: "never", Gate: gate)] });
        using var stop = new CancellationTokenSource();
        var running = new AgentTool().ExecuteAsync("""{"description":"stopped","prompt":"ONE","files":["c.txt"]}""", Context(stopped, claims), stop.Token);
        Assert.True(await Eventually(() => stopped.Requests("ONE").Count == 2));
        stop.Cancel();
        try { await running.WaitAsync(TimeSpan.FromSeconds(10)); } catch (OperationCanceledException) { }
        Assert.Empty(claims.Working);
    }

    [Fact]
    public async Task ABackgroundAgentHasItsFilesAtOnceAndGivesThemBackWhenStopped()
    {
        var claims = new WorkspaceClaims(TimeSpan.FromMilliseconds(20));
        var gate = Gate();
        var client = new TaskClient(new() { ["ONE"] = [new([Write("a.txt", "x")]), new(Text: "done", Gate: gate)] });
        var pool = new BackgroundAgents();
        var context = Context(client, claims, background: pool);
        var started = await Run(new AgentTool(), """{"description":"bg","prompt":"ONE","files":["b.txt"],"run_in_background":true}""", context);
        Assert.StartsWith("Started background agent bg-1", started.Output);
        // Kept for it from the start, before it gets to work.
        var taken = await Run(new WriteFileTool(), new { file_path = "b.txt", content = "main" }, context);
        Assert.Contains("“bg”", taken.Output);
        Assert.True(await Eventually(() => client.Requests("ONE").Count == 2));

        var stopped = await Run(new AgentStopTool(), new { id = "bg-1" }, context);
        Assert.StartsWith("Stopped bg-1.", stopped.Output);
        Assert.Contains("Files changed: a.txt (new)", stopped.Output);
        Assert.Empty(claims.Working);
        var free = await Run(new WriteFileTool(), new { file_path = "b.txt", content = "main" }, context);
        Assert.False(free.Output.StartsWith("Error", StringComparison.Ordinal), free.Output);
        // What it made is there to stay, and is written over only once it has been looked at.
        var unseen = await Run(new WriteFileTool(), new { file_path = "a.txt", content = "main" }, context);
        Assert.StartsWith("Error: another agent, “bg”, worked on a.txt", unseen.Output);
    }

    // MARK: The order of a fan-out

    [Fact]
    public async Task TasksThatShareAFileNeverRunSideBySide()
    {
        var shared = new ConcurrencyClient();
        var result = await Run(new DelegateTool(),
            """{"tasks":[{"prompt":"a","files":["src/x.ts"]},{"prompt":"b","files":["src/*.ts"]},{"prompt":"c","files":["docs/"]}]}""",
            Context(shared, new WorkspaceClaims()));
        Assert.StartsWith("Delegated 3 tasks: 3 finished", result.Output);
        Assert.Equal(2, shared.Peak); // a and c side by side, b after a
    }

    [Fact]
    public async Task ATaskThatNeedsAnothersResultIsGivenIt()
    {
        var client = new TaskClient(new()
        {
            ["ONE"] = [new(Text: "the API is at /v2")],
            ["TWO"] = [new(Text: "docs written")],
        });
        var result = await Run(new DelegateTool(),
            """{"tasks":[{"description":"docs","prompt":"TWO","after":[2]},{"description":"api","prompt":"ONE"}]}""", Context(client, new WorkspaceClaims()));
        Assert.StartsWith("Delegated 2 tasks: 2 finished, 0 failed.", result.Output);
        var prompt = client.Requests("TWO")[0].Messages.First(m => m.Role == MessageRole.User).Content ?? "";
        Assert.Contains("[This task had to wait for another one, which has ended.", prompt);
        Assert.Contains("## api — finished\nthe API is at /v2", prompt);
        // The reports keep the order the tasks were given.
        Assert.True(result.Output.IndexOf("## 1. docs", StringComparison.Ordinal) < result.Output.IndexOf("## 2. api", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhatHappensWhenATaskItNeedsFails()
    {
        var client = new TaskClient(new()
        {
            ["ONE"] = [new(Error: LlmException.Http(401, "no key"))],
            ["TWO"] = [new(Text: "never asked")],
        });
        var result = await Run(new DelegateTool(),
            """{"tasks":[{"description":"api","prompt":"ONE"},{"description":"docs","prompt":"TWO","after":"api"}]}""", Context(client, new WorkspaceClaims()));
        Assert.StartsWith("Delegated 2 tasks: 0 finished, 1 failed, 1 skipped.", result.Output);
        Assert.Contains("## 2. docs — skipped\nNot started: the task it had to wait for didn't get done (1. api).", result.Output);
        Assert.Empty(client.Requests("TWO"));
    }

    [Fact]
    public async Task AnOrderThatCantWorkIsRefusedBeforeAnythingStarts()
    {
        var client = new TaskClient(new());
        var circle = await Run(new DelegateTool(), """{"tasks":[{"prompt":"a","after":[2]},{"prompt":"b","after":[1]}]}""", Context(client, new WorkspaceClaims()));
        Assert.StartsWith("Error: tasks wait for each other in a circle (1 → 2 → 1", circle.Output);
        var missing = await Run(new DelegateTool(), """{"tasks":[{"prompt":"a","after":[3]}]}""", Context(client, new WorkspaceClaims()));
        Assert.StartsWith("Error: task 1 comes after task 3, but there is no task 3", missing.Output);
        Assert.Empty(client.Requests(""));
    }

    [Fact]
    public async Task ATaskAfterASensitiveOneStaysPrivateToo()
    {
        // Only a server that isn't private: the sensitive task, and the one it hands its report to, may not run.
        var fleet = new AgentFleet();
        var hosted = new FleetServer
        {
            Id = "hosted", Label = "hosted", IsPrivate = false, MaxParallel = 2,
            Resolve = _ => Task.FromResult(new FleetTarget(new TaskClient(new()), "m", 8_000)),
        };
        fleet.Configure([hosted]);
        var result = await Run(new DelegateTool(),
            """{"tasks":[{"description":"secret","prompt":"ONE","sensitive":true},{"description":"after it","prompt":"TWO","after":[1]},{"description":"free","prompt":"THREE"}]}""",
            Context(new ScriptedClient(), new WorkspaceClaims(), fleet));
        Assert.StartsWith("Delegated 3 tasks: 1 finished, 1 failed, 1 skipped.", result.Output);
        Assert.Contains("## 1. secret — failed\n" + NoPrivateServerException.Text, result.Output);
    }

    // MARK: What each is told

    [Fact]
    public async Task EachSubagentIsToldWhoElseIsAtWork()
    {
        var claims = new WorkspaceClaims();
        var gate = Gate();
        var client = new TaskClient(new()
        {
            ["ONE"] = [new(Text: "done", Gate: gate)],
            ["TWO"] = [new(Text: "done", Gate: gate)],
        });
        var run = Run(new DelegateTool(),
            """{"tasks":[{"description":"api","prompt":"ONE: change the API","files":["src/api.ts"]},{"description":"ui","prompt":"TWO: change the UI","files":["src/ui/"]}]}""",
            Context(client, claims));
        Assert.True(await Eventually(() => client.Requests("ONE").Count == 1 && client.Requests("TWO").Count == 1));
        var toOne = client.Requests("ONE")[0].SystemPrompt;
        Assert.Contains("Other agents are at work in this workspace right now:\n- “ui”: TWO: change the UI (files: " + Path.Combine("src", "ui"), toOne);
        Assert.Contains("Kept for you until you finish: " + Path.Combine("src", "api.ts"), toOne);
        gate.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void WhatASensitiveTaskIsAboutIsntToldToOthers()
    {
        var claims = new WorkspaceClaims();
        var context = Context(new ScriptedClient(), claims);
        var secret = AgentTool.ClaimantFor("Pay Jane Doe's invoice", sensitive: true, context);
        AgentTool.Enter(secret, "the account number is 1234", [], background: false, sensitive: true, context);
        var other = AgentTool.ClaimantFor("tests", sensitive: false, context);
        AgentTool.Enter(other, "write tests", [], background: false, sensitive: false, context);
        var told = AgentTool.Company(other, [], [], context) ?? "";
        Assert.Contains("“a sensitive task”", told);
        Assert.DoesNotContain("Jane", told);
        Assert.DoesNotContain("1234", told);
    }

    [Fact]
    public async Task AChatIsAtWorkWhileItRunsAndItsSubagentsAreTheirOwn()
    {
        var claims = new WorkspaceClaims();
        var seen = new List<IReadOnlyList<WorkspaceClaims.AtWork>>();
        var probe = new ProbeTool(() =>
        {
            lock (seen) seen.Add(claims.Working);
        });
        var client = new ScriptedClient(Turn.Calling(new ToolCall("p", ProbeTool.ToolName, "{}")), new Turn("done"));
        await new Engine(client, new ToolRegistry([probe]), "system", new EngineConfig("m") { ProcessOwner = "chat" }, _root.Path,
            new PermissionPolicy(PermissionPreset.FullAccess, _root.Path), static (_, _, _) => Task.FromResult(true)) { Claims = claims }
            .RunAsync([], "go");
        var during = Assert.Single(seen);
        var chat = Assert.Single(during);
        Assert.False(chat.Claimant.IsSubagent);
        Assert.Equal("chat", chat.Claimant.Chat);
        Assert.Empty(claims.Working); // gone once the run is over
    }

    [Fact]
    public async Task ASubagentsRequestsAreMarkedAsSuch()
    {
        var marks = new List<bool>();
        var client = new MarkingClient(marks);
        await Run(new AgentTool(), """{"description":"one","prompt":"p"}""", Context(client, null));
        Assert.Equal([true], marks);
        Assert.False(ModelRequestGate.IsSubagent); // not this flow's
    }

    [Fact]
    public void TheReportNamesTheFilesChangedAndTheOnesLeft()
    {
        var workspace = _root.Path;
        var outcome = new SubagentOutcome(true, "all done", AgentDefinition.General, null, TimeSpan.Zero)
        {
            Files = [new FileChange(_root["a.ts"], FileChangeKind.Created), new FileChange(_root["b.ts"], FileChangeKind.Modified),
                     new FileChange(_root["c.ts"], FileChangeKind.Deleted)],
            Refused = [new RefusedFile("d.ts", "UI")],
        };
        var text = AgentTool.Present("one", outcome, workspace);
        Assert.EndsWith("all done\n\nFiles changed: a.ts (new), b.ts, c.ts (deleted)\n" +
                        "Not changed, because another agent had them at the time: d.ts (“UI” had it). See to those yourself.", text);
        Assert.Equal("a, b and 2 more", SubagentFiles.Listed(["a", "b", "c", "d"], 2));
    }

    [Fact]
    public void TheToolsSayHowToUseThem()
    {
        var agent = new AgentTool().Spec;
        Assert.Contains("Name the files it will change in `files`", agent.Description);
        Assert.Contains("\"files\"", agent.Parameters);
        var delegate_ = new DelegateTool().Spec;
        Assert.Contains("name that one in `after`", delegate_.Description);
        Assert.Contains("\"after\"", delegate_.Parameters);
    }

    /// <summary>A tool that only runs a probe.</summary>
    private sealed class ProbeTool(Action probe) : IToolExecutor
    {
        public const string ToolName = "probe";
        public string Name => ToolName;
        public ToolSpec Spec { get; } = new(ToolName, "probe", "{}");

        public Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
        {
            probe();
            return Task.FromResult(new ToolResult("ok"));
        }
    }

    /// <summary>Notes whether each request it gets is a subagent's.</summary>
    private sealed class MarkingClient(List<bool> marks) : ILlmClient
    {
        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            lock (marks) marks.Add(ModelRequestGate.IsSubagent);
            await Task.Yield();
            yield return new LlmStreamEvent.Text("report");
            yield return new LlmStreamEvent.Done([], "stop", null);
        }

        public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }
}
