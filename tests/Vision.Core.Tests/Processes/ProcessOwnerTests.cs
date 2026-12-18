using System.Diagnostics;

namespace Vision.Core.Tests;

/// <summary>Ported from ProcessHygieneTests.swift: background processes belong to the chat that started them (its tools see
/// only its own, with read cursors of their own), at most 8 run per chat and 40 for the app, a chat keeps its 20 newest
/// exited ones listed, a chat's processes end together, and an `until` wait is bounded and stops on cancel. Against the
/// scripted backend, so nothing here waits on real programs.</summary>
public sealed partial class ProcessToolTests
{
    private ToolContext Chat(string? owner) => _tools.Context with { ProcessOwner = owner };

    private static async Task<string> Call(IToolExecutor tool, object args, ToolContext context,
                                           CancellationToken cancellationToken = default) =>
        (await tool.ExecuteAsync(args as string ?? Args.Json(args), context, cancellationToken)).Output;

    // MARK: Owners

    [Fact]
    public async Task AChatSeesAndStopsOnlyItsOwnProcesses()
    {
        var chatA = Chat("chat-a");
        var chatB = Chat("chat-b");
        _backend.OnStart = p => p.Emit("owned-by-a\r\n");
        var start = await Call(new ProcessStartTool(_manager), new { command = "echo owned-by-a; sleep 30" }, chatA);
        var id = FirstId(start);
        Assert.Equal("chat-a", _manager.Get(id)!.Owner);
        _backend.Last.Emit("more from a\r\n");

        Assert.Equal("No background processes.", await Call(new ProcessListTool(_manager), "{}", chatB));
        var readB = await Call(new ProcessReadTool(_manager), new { id, all = true }, chatB);
        Assert.Equal("Error: no such process", readB);
        Assert.DoesNotContain("owned-by-a", readB);
        Assert.Equal($"Error: no such process '{id}' — check process_list.",
            await Call(new ProcessWriteTool(_manager), new { id, input = "x", wait = 0 }, chatB));
        Assert.Equal($"Error: no such process '{id}'.", await Call(new ProcessStopTool(_manager), new { id, force = true }, chatB));
        Assert.True(_manager.Get(id)!.IsRunning, "another chat's stop must not reach it");
        Assert.Empty(_backend.Last.Stops);
        Assert.Empty(_backend.Last.Writes);

        var listA = await Call(new ProcessListTool(_manager), "{}", chatA);
        Assert.Contains(id, listA);
        Assert.Equal("more from a\n", await Call(new ProcessReadTool(_manager), new { id }, chatA));
        Assert.Equal($"Stopped {id}.", await Call(new ProcessStopTool(_manager), new { id, force = true }, chatA));
        Assert.False(_manager.Get(id)!.IsRunning);
    }

    [Fact]
    public void ReadCursorsAreKeptPerChat()
    {
        Assert.NotEqual(ProcessTools.Reader(Chat("chat-a")), ProcessTools.Reader(Chat("chat-b")));
        // A subagent of the same chat shares its parent's cursor.
        Assert.Equal(ProcessTools.Reader(Chat("chat-a")), ProcessTools.Reader(Chat("chat-a")));
        var plan = Chat("chat-a") with { Policy = new PermissionPolicy(PermissionPreset.Plan, _tools.Root.Path) };
        Assert.NotEqual(ProcessTools.Reader(Chat("chat-a")), ProcessTools.Reader(plan));
    }

    [Fact]
    public async Task AChatReadsOnACursorOfItsOwn()
    {
        var id = FirstId(await Call(new ProcessStartTool(_manager), new { command = "serve" }, Chat("chat-a")));
        _backend.Last.Emit("line one\r\n");
        Assert.Equal("line one\n", await Call(new ProcessReadTool(_manager), new { id }, Chat("chat-a")));
        Assert.Equal("(no new output)", await Call(new ProcessReadTool(_manager), new { id }, Chat("chat-a")));
        var process = _manager.Get(id)!;
        Assert.NotNull(process.Cursor("chat-a:tool"));
        Assert.Null(process.Cursor(ProcessTools.Reader(Chat("chat-b"))));
        Assert.Null(process.Cursor("tool")); // the old shared cursor is gone
    }

    [Fact]
    public async Task WithoutAnOwnerInTheContextTheRunsChatOwnsIt()
    {
        var previous = ChatProcesses.Current;
        try
        {
            ChatProcesses.Current = "chat-flow";
            var id = FirstId(await Call(new ProcessStartTool(_manager), new { command = "serve" }, Chat(null)));
            Assert.Equal("chat-flow", _manager.Get(id)!.Owner);
            Assert.Contains(id, await Call(new ProcessListTool(_manager), "{}", Chat(null)));
            // An explicit owner wins over the flow's.
            Assert.Equal("No background processes.", await Call(new ProcessListTool(_manager), "{}", Chat("chat-other")));
        }
        finally
        {
            ChatProcesses.Current = previous;
        }
    }

    [Fact]
    public async Task TheEngineHandsTheChatToItsTools()
    {
        var tool = new CapturingTool();
        var client = new ScriptedClient(Turn.Calling(new ToolCall("c1", CapturingTool.ToolName, "{}")), new Turn("done"));
        var engine = new Engine(client, new ToolRegistry([tool]), "s", new EngineConfig("t") { ProcessOwner = "chat-root" },
            _tools.Root.Path, new PermissionPolicy(PermissionPreset.FullAccess, _tools.Root.Path), Gates.Allow);
        await engine.RunAsync([], "go");
        Assert.Equal("chat-root", tool.Captured?.ProcessOwner);
    }

    [Fact]
    public async Task ASubagentKeepsItsParentsProcessOwner()
    {
        var tool = new CapturingTool();
        var client = new ScriptedClient(new Turn("checking", [new ToolCall("c1", CapturingTool.ToolName, "{}")]), new Turn("report"));
        var context = Chat("chat-root") with
        {
            Client = client,
            Registry = new ToolRegistry([tool]),
            Model = "test",
            RequestPermission = Gates.Allow,
        };
        var result = await new AgentTool().ExecuteAsync("""{"description":"look","prompt":"go"}""", context, CancellationToken.None);
        Assert.Contains("report", result.Output);
        Assert.Equal("chat-root", tool.Captured?.ProcessOwner);
    }

    // MARK: Limits

    [Fact]
    public async Task LimitsPerChatAndForTheAppGiveAClearError()
    {
        var manager = new ProcessManager(_backend) { PerOwnerLimit = 2, GlobalLimit = 3, StartSettle = TimeSpan.Zero };
        var tool = new ProcessStartTool(manager);
        var sleeper = new { command = "sleep 30" };
        for (var i = 0; i < 2; i++) FirstId(await Call(tool, sleeper, Chat("chat-a")));
        var third = await Call(tool, sleeper, Chat("chat-a"));
        Assert.Equal("Error: this chat already has 2 background processes running, the most it may have. Stop one it no " +
                     "longer needs with process_stop (process_list shows them), then start this again.", third);

        FirstId(await Call(tool, sleeper, Chat("chat-b")));
        var overApp = await Call(tool, sleeper, Chat("chat-b"));
        Assert.Equal("Error: 3 background processes are running across all chats, the most the app allows. Stop one this " +
                     "chat no longer needs with process_stop (process_list shows them), or try again later.", overApp);

        // Room again once one stops.
        Assert.Equal(2, manager.StopAll("chat-a"));
        FirstId(await Call(tool, sleeper, Chat("chat-b")));
        Assert.Equal(4, _backend.Started.Count); // the refused starts launched nothing
    }

    [Fact]
    public async Task ExitedProcessesDoNotCountAgainstTheLimit()
    {
        var manager = new ProcessManager(_backend) { PerOwnerLimit = 1, GlobalLimit = 1, StartSettle = TimeSpan.Zero };
        _backend.OnStart = p => p.Exit(0);
        var first = await Call(new ProcessStartTool(manager), new { command = "true" }, Chat("chat-a"));
        Assert.Contains("already exited", first);
        var second = await Call(new ProcessStartTool(manager), new { command = "true" }, Chat("chat-a"));
        FirstId(second);
        Assert.DoesNotContain("Error:", second);
    }

    [Fact]
    public async Task StartsAtTheSameMomentCannotOvershootTheLimit()
    {
        var manager = new ProcessManager(_backend) { PerOwnerLimit = 3, GlobalLimit = 40 };
        // A slow launch widens the window between the check and the registration.
        _backend.OnStart = _ => Thread.Sleep(50);
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() =>
        {
            try
            {
                manager.Start("serve", _tools.Root.Path, owner: "chat-a");
                return true;
            }
            catch (ProcessLimitException)
            {
                return false;
            }
        })));
        Assert.Equal(3, outcomes.Count(ok => ok));
        Assert.Equal(3, manager.All("chat-a").Count);
    }

    [Fact]
    public async Task AFailedLaunchGivesItsPlaceBack()
    {
        var manager = new ProcessManager(_backend) { PerOwnerLimit = 1, GlobalLimit = 1, StartSettle = TimeSpan.Zero };
        _backend.FailWith = new InvalidOperationException("no console");
        Assert.StartsWith("Error: could not start the process", await Call(new ProcessStartTool(manager), new { command = "x" }, Chat("chat-a")));
        _backend.FailWith = null;
        FirstId(await Call(new ProcessStartTool(manager), new { command = "x" }, Chat("chat-a")));
    }

    // MARK: Exited ones listed

    [Fact]
    public async Task AChatKeepsOnlyItsNewestExitedProcessesListed()
    {
        var manager = new ProcessManager(_backend) { ExitedPerOwner = 3, StartSettle = TimeSpan.Zero };
        _backend.OnStart = p => p.Exit(0);
        var tool = new ProcessStartTool(manager);
        var elsewhere = FirstId(await Call(tool, new { command = "true" }, Chat("chat-b")));
        var ids = new List<string>();
        for (var i = 0; i < 5; i++) ids.Add(FirstId(await Call(tool, new { command = $"echo run-{i}" }, Chat("chat-a"))));
        Assert.Equal(ids.TakeLast(3), manager.All("chat-a").Select(p => p.Id)); // the newest three, oldest first
        Assert.Equal([elsewhere], manager.All("chat-b").Select(p => p.Id)); // another chat's allowance is its own
    }

    // MARK: Stopping a chat's processes

    [Fact]
    public void StopAllForAChatEndsItsProcessesAndLeavesTheOthers()
    {
        var a1 = _manager.Start("sleep 30", _tools.Root.Path, owner: "chat-a");
        var a2 = _manager.Start("sleep 30", _tools.Root.Path, owner: "chat-a");
        var b1 = _manager.Start("sleep 30", _tools.Root.Path, owner: "chat-b");
        _backend.Started[1].Exit(0); // a2 already ended by itself

        Assert.Equal(1, _manager.StopAll("chat-a"));
        Assert.Empty(_manager.All("chat-a")); // a deleted chat's processes leave the list
        Assert.Equal([false], _backend.Started[0].Stops); // politely first, the tree a moment later
        Assert.Empty(_backend.Started[1].Stops); // an exited one is never signalled
        Assert.False(a1.IsRunning);
        Assert.False(a2.IsRunning);
        Assert.True(b1.IsRunning, "another chat's process is untouched");
        Assert.Equal([b1.Id], _manager.All("chat-b").Select(p => p.Id));
        Assert.Equal(0, _manager.StopAll("chat-a"));
    }

    [Fact]
    public void StopAllSinceATimeLeavesWhatTheChatStartedBefore()
    {
        var server = _manager.Start("sleep 30", _tools.Root.Path, owner: "chat-a");
        var since = server.StartedAt.AddTicks(1);
        while (DateTimeOffset.Now < since) Thread.Sleep(1);
        var fromTask = _manager.Start("sleep 30", _tools.Root.Path, owner: "chat-a");
        var other = _manager.Start("sleep 30", _tools.Root.Path, owner: "chat-b");

        Assert.Equal(1, _manager.StopAll("chat-a", since));
        Assert.False(fromTask.IsRunning);
        Assert.True(server.IsRunning, "a server the user started before the task keeps serving");
        Assert.True(other.IsRunning, "another chat's process is untouched");
        Assert.Equal([server.Id], _manager.All("chat-a").Select(p => p.Id));
    }

    // MARK: Waiting with `until`

    [Fact]
    public async Task UntilFindsAMatchSplitAcrossReads()
    {
        var id = FirstId(await Call(new ProcessStartTool(_manager), new { command = "x" }, Chat("chat-a")));
        var process = _backend.Last;
        var read = Call(new ProcessReadTool(_manager), new { id, until = "READY-SET", timeout = 10 }, Chat("chat-a"));
        await Task.Delay(60);
        process.Emit("READY-");
        await Task.Delay(600);
        process.Emit("SET\r\n");
        var output = await read.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("Matched \"READY-SET\"", output);
    }

    [Fact]
    public async Task UntilFindsAMatchWhoseEscapeOrSpaceWasSplitAcrossReads()
    {
        var id = FirstId(await Call(new ProcessStartTool(_manager), new { command = "x" }, Chat("chat-a")));
        var process = _backend.Last;
        var read = Call(new ProcessReadTool(_manager), new { id, until = "Press any key", timeout = 10 }, Chat("chat-a"));
        await Task.Delay(60);
        process.Emit("Press any ");
        await Task.Delay(100);
        process.Emit("\u001b[3");
        await Task.Delay(100);
        process.Emit("2mkey");
        var output = await read.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("Matched \"Press any key\"", output);
    }

    [Fact]
    public async Task UntilKeepsOnlyTheEndOfAChattyProcess()
    {
        var id = FirstId(await Call(new ProcessStartTool(_manager), new { command = "x" }, Chat("chat-a")));
        var process = _backend.Last;
        var read = Call(new ProcessReadTool(_manager), new { id, until = "NEVER-PRINTED", timeout = 1 }, Chat("chat-a"));
        var line = new string('z', 99) + "\n";
        for (var i = 0; i < 20; i++)
        {
            process.Emit(string.Concat(Enumerable.Repeat(line, 100))); // 10 KB at a time, 200 KB in all
            await Task.Delay(15);
        }
        var output = await read.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.StartsWith("No line matching \"NEVER-PRINTED\" within 1s of", output);
        Assert.True(output.Length < 16_400, $"{output.Length} chars");
        Assert.True(output.Contains("[earlier output dropped]") || output.Contains("[truncated"), TextUtil.Prefix(output, 300));
    }

    [Fact]
    public async Task WaitingForOutputEndsPromptlyWhenTheTaskIsCancelled()
    {
        var manager = new ProcessManager(_backend) { StartSettle = TimeSpan.Zero };
        var id = FirstId(await Call(new ProcessStartTool(manager), new { command = "sleep 30" }, Chat("chat-a")));
        _backend.Last.Emit("partial output\r\n");
        using var cts = new CancellationTokenSource();
        var clock = Stopwatch.StartNew();
        var wait = Call(new ProcessReadTool(manager), new { id, until = "NEVER-PRINTED", timeout = 60 }, Chat("chat-a"), cts.Token);
        await Task.Delay(400);
        cts.Cancel();
        var result = await wait.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"the wait ignored the cancel ({clock.Elapsed})");
        Assert.Equal($"Stopped waiting for \"NEVER-PRINTED\" from {id}.\nOutput seen while waiting:\npartial output\n", result);
        // What it reported is consumed.
        Assert.Equal("(no new output)", await Call(new ProcessReadTool(manager), new { id }, Chat("chat-a")));
    }

    [Fact]
    public void ProcessListSaysItIsThisChats()
    {
        Assert.Equal("List this chat's background processes: id, state, pid, age, command. Use it to recover ids after a " +
                     "break or in a subagent.", new ProcessListTool(_manager).Spec.Description);
    }
}
