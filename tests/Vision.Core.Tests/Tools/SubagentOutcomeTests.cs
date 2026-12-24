namespace Vision.Core.Tests;

/// <summary>Subagents that gave up say so, and what they changed shows as changed — also when they were stopped half way, or
/// worked in the background. Around that: a goal's question keeps its question mark, and a failed call with files it reports
/// still lists them. (Vision for macOS AgentToolTests, SubagentEngineTests, BackgroundAgentsTests, 0.25.)</summary>
public sealed class SubagentOutcomeTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-subagent-outcome");

    public void Dispose() => _root.Dispose();

    private ToolContext Context(ILlmClient client, FilesSoFar? files = null) => new()
    {
        Workspace = _root.Path,
        Policy = new PermissionPolicy(PermissionPreset.FullAccess, _root.Path),
        Client = client,
        Registry = ToolRegistry.Standard(),
        Model = "test",
        RequestPermission = Gates.Allow,
        FilesSoFar = files,
    };

    private static RunResult Ended(string finalText, FollowThrough.Gap? unfinished, string? lastReply = null) =>
        new([], null, 0, finalText, LastReply: lastReply, Unfinished: unfinished);

    // MARK: - What a run comes to

    [Fact]
    public void ASubagentThatStoppedAnsweringHasFailed()
    {
        var (ok, report) = AgentTool.Outcome(Ended("", new FollowThrough.Gap.Silent(), lastReply: "Found it, fixing now."));
        Assert.False(ok);
        Assert.StartsWith("It stopped answering before it was done. Its tool work (if any) has already been applied in the workspace.", report);
        Assert.EndsWith("The last it said:\nFound it, fixing now.", report);
        Assert.False(AgentTool.Outcome(Ended("", new FollowThrough.Gap.UnreadableToolCall())).Ok);
    }

    [Fact]
    public void AReportCutOffByTheOutputLimitSaysSo()
    {
        var (ok, report) = AgentTool.Outcome(Ended("Half the report", new FollowThrough.Gap.CutOff()));
        Assert.True(ok);
        Assert.Equal("Half the report\n\n[The report was cut off here by the output-token limit.]", report);
        // Before it wrote a report at all, it has failed.
        var (none, why) = AgentTool.Outcome(Ended("", new FollowThrough.Gap.CutOff()));
        Assert.False(none);
        Assert.StartsWith("It ran into the output-token limit before it was done.", why);
    }

    [Fact]
    public void AReportThatEndsOnWhatItWouldDoNextSaysSo()
    {
        var (ok, report) = AgentTool.Outcome(Ended("Checked a and b. Now let me check c.", new FollowThrough.Gap.Announced("Now let me check c.")));
        Assert.True(ok);
        Assert.EndsWith("[It ended here, without doing what it says last.]", report);
        Assert.Equal((true, "All good."), AgentTool.Outcome(Ended("All good.", null)));
        Assert.Contains("without a final report", AgentTool.Outcome(Ended("", null)).Report);
    }

    [Fact]
    public async Task ASubagentThatGoesSilentIsReportedAsFailedAndItsFilesShow()
    {
        var file = Path.Combine(_root.Path, "made.txt");
        var write = new ToolCall("w1", WriteFileTool.ToolName, Args.Json(new { file_path = file, content = "hi" }));
        var client = new ScriptedClient(Turn.Calling(write), new Turn(""), new Turn(""), new Turn(""));
        var roster = new AgentRoster();
        var seen = new List<bool>();
        roster.Changed += run =>
        {
            if (run.Edits == 1) seen.Add(File.Exists(file));
        };
        var result = await new AgentTool().ExecuteAsync("""{"description":"maker","prompt":"make a file"}""", Context(client) with { Roster = roster },
            CancellationToken.None);
        Assert.True(seen[0]); // its row says so as soon as the file is there, for the panel that lists it

        Assert.StartsWith("Subagent 'maker' failed: It stopped answering before it was done.", result.Output);
        var change = Assert.Single(result.Files);
        Assert.Equal(file, change.Path);
        Assert.Equal(FileChangeKind.Created, change.Kind);
    }

    // MARK: - Files a stopped call left behind

    /// <summary>Notes a file it changed, then works until it is given up on.</summary>
    private sealed class HangingWriter(string path) : IToolExecutor
    {
        public string Name => "slow_writer";
        public ToolSpec Spec { get; } = new("slow_writer", "writes, then hangs", "{}");

        public async Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
        {
            context.FilesSoFar?.Note([new FileChange(path, FileChangeKind.Modified)]);
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return "never";
        }
    }

    [Fact]
    public async Task WhatACallChangedBeforeItWasGivenUpOnStillShows()
    {
        var file = Path.Combine(_root.Path, "half.txt");
        var events = new EventRecorder();
        var client = new ScriptedClient(Turn.Calling(new ToolCall("s1", "slow_writer", "{}")), new Turn("gave up on it"));
        var engine = new Engine(client, new ToolRegistry([new HangingWriter(file)]), "s",
            // (Long enough for the tool to get its turn on a busy machine: the limit counts from before it starts.)
            new EngineConfig("t") { MaxIterations = 4, ToolTimeout = TimeSpan.FromSeconds(5) }, _root.Path,
            new PermissionPolicy(PermissionPreset.FullAccess, _root.Path), Gates.Allow);
        await engine.RunAsync([], "go", sink: events.Record);

        Assert.Equal(file, Assert.Single(Assert.Single(events.Of<EngineEvent.FilesChanged>()).Changes).Path);
        var finished = Assert.Single(events.Of<EngineEvent.ToolFinished>());
        Assert.False(finished.Ok);
        Assert.Equal(file, Assert.Single(finished.Edits ?? []).Path); // a failed call keeps what it reports itself
    }

    [Fact]
    public void AFailedCallListsOnlyTheFilesItReports()
    {
        Assert.Empty(FileEdits.OfFinishedCall(WriteFileTool.ToolName, """{"file_path":"/p/a.txt","content":"x"}""", "Error: no", false, [], "/p", ShellKind.Bash));
        var edits = FileEdits.OfFinishedCall(AgentTool.ToolName, "{}", "Error: cancelled by user.", false,
            [new FileChange("/p/a.txt", FileChangeKind.Created)], "/p", ShellKind.Bash);
        Assert.Equal(FileEditOperation.Created, Assert.Single(edits).Operation);
    }

    [Fact]
    public void ChangesToOneFileAreMerged()
    {
        var merged = new MergedFileChanges();
        merged.Add([new FileChange("/p/a", FileChangeKind.Created), new FileChange("/p/b", FileChangeKind.Modified)]);
        merged.Add([new FileChange("/p/a", FileChangeKind.Modified), new FileChange("/p/b", FileChangeKind.Deleted),
                    new FileChange("/p/c", FileChangeKind.Deleted), new FileChange("/p/c", FileChangeKind.Created)]);
        Assert.Equal([("/p/a", FileChangeKind.Created), ("/p/b", FileChangeKind.Deleted), ("/p/c", FileChangeKind.Modified)],
            merged.All.Select(c => (c.Path, c.Kind)));
    }

    // MARK: - Background agents

    [Fact]
    public async Task ABackgroundAgentsFilesAreKnownWhenItEndsEvenWhenStopped()
    {
        var pool = new BackgroundAgents();
        var (done, _) = pool.Launch("writer", _ => Task.FromResult((true, "ok")), files: () => [new FileChange("/p/a", FileChangeKind.Created)]);
        await pool.WaitAsync(done!.Id, TimeSpan.FromSeconds(5));
        Assert.Equal("/p/a", Assert.Single(pool.Job(done.Id)!.Files).Path);
        Assert.Single(pool.WaitingToReport);
        Assert.Single(pool.WaitingToReport); // looking doesn't mark it seen
        Assert.Single(pool.TakeUnreported());
        Assert.Empty(pool.WaitingToReport);

        var (stopped, _) = pool.Launch("slow", async ct => { await Task.Delay(Timeout.Infinite, ct); return (true, "never"); },
            files: () => [new FileChange("/p/half", FileChangeKind.Modified)]);
        pool.Stop(stopped!.Id);
        Assert.Equal("/p/half", Assert.Single(pool.Job(stopped.Id)!.Files).Path);
    }

    // MARK: - A goal's question

    [Fact]
    public void AGoalThatAsksKeepsItsQuestionMark()
    {
        Assert.Equal(new GoalStatus.Blocked("which database?"), GoalProtocol.Status("I need to know one thing.\nGOAL_BLOCKED: which database?"));
        Assert.Equal(new GoalStatus.Blocked("the API key"), GoalProtocol.Status("GOAL_BLOCKED: the API key."));
    }
}
