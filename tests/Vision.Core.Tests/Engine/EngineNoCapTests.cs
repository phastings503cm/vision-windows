namespace Vision.Core.Tests;

/// <summary>Chats run until they're done (Vision for macOS 0.25): no step cap unless one is set, follow-ups counted in a row
/// rather than per run, a blank reply mid-work asked again and then reported, a long cycle of the same results stopped by the
/// circle watch, and the user shown what a tool captured even when the model can't take pictures — at the size it was captured.
/// (Ports of FollowThroughEngineTests, ToolImageEngineTests and CircleWatch's cases.)</summary>
public sealed class EngineNoCapTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-nocap");

    public void Dispose() => _root.Dispose();

    private Engine MakeEngine(ILlmClient client, EngineConfig config, params IToolExecutor[] tools) =>
        new(client, new ToolRegistry(tools.Length == 0 ? [new EchoTool()] : tools), "system", config, _root.Path,
            new PermissionPolicy(PermissionPreset.FullAccess, _root.Path), Gates.Allow);

    /// <summary>A chat turn with no cap: checkpoints every 30 steps, never stops at one.</summary>
    private static EngineConfig NoCap() =>
        new("test") { MaxIterations = 30, ContinueAfterLimit = true, MaxCheckpoints = 0, ToolTimeout = TimeSpan.FromSeconds(5) };

    private static EngineConfig Cap(int steps) => new("test") { MaxIterations = steps, ToolTimeout = TimeSpan.FromSeconds(5) };

    /// <summary><paramref name="count"/> steps that each call the tool with something different.</summary>
    private static IEnumerable<Turn> Work(int count, int from = 0) =>
        Enumerable.Range(from, count).Select(n => Turn.Calling(new ToolCall($"w{n}", "echo", $$"""{"text":"step {{n}}"}""")));

    private static List<LlmMessage> FollowUps(RunResult result) =>
        result.Messages.Where(m => m.ImageSource == FollowThrough.Source).ToList();

    // MARK: - The step cap

    [Fact]
    public async Task WithoutAStepCapARunGoesOnUntilTheModelIsDone()
    {
        var result = await MakeEngine(new ScriptedClient(Work(260).Append(new Turn("All 260 done."))), NoCap()).RunAsync([], "go");

        Assert.Equal("All 260 done.", result.FinalText);
        Assert.False(result.HitIterationLimit);
        Assert.Equal(260, result.Messages.Count(m => m.Role == MessageRole.Tool));
    }

    [Fact]
    public async Task AStepCapStillPausesTheRun()
    {
        var result = await MakeEngine(new ScriptedClient(Work(20)), Cap(5)).RunAsync([], "go");

        Assert.True(result.HitIterationLimit);
        Assert.Equal(5, result.Messages.Count(m => m.Role == MessageRole.Tool));
        Assert.NotNull(result.Circles); // handed on to whatever carries on with the same work
    }

    // MARK: - Following through

    [Fact]
    public async Task ALongRunIsFollowedThroughAsOftenAsItNeeds()
    {
        // Stops short now and then over a long run: each one led to more work, so none of them may end it.
        var turns = new List<Turn>();
        for (var block = 0; block < 8; block++)
        {
            turns.AddRange(Work(30, block * 100));
            turns.Add(new Turn("Now let me echo the next batch."));
        }
        turns.AddRange(Work(1, 9_000));
        turns.Add(new Turn("Every batch is done."));
        var result = await MakeEngine(new ScriptedClient(turns), NoCap()).RunAsync([], "go");

        Assert.Equal("Every batch is done.", result.FinalText);
        Assert.Equal(8, FollowUps(result).Count); // more than the six a run used to allow
        Assert.Null(result.Unfinished);
    }

    [Fact]
    public async Task AReplyThatKeepsStoppingShortEndsTheRunAndSaysSo()
    {
        var turns = Work(1).Concat(Enumerable.Repeat(new Turn("Now let me run the tests."), 3));
        var result = await MakeEngine(new ScriptedClient(turns), NoCap()).RunAsync([], "go");

        Assert.Equal(FollowThrough.MaxInARow, FollowUps(result).Count);
        Assert.IsType<FollowThrough.Gap.Announced>(result.Unfinished);
    }

    [Fact]
    public async Task ABlankReplyInTheMiddleOfTheWorkIsAskedAgainThenReported()
    {
        var turns = Work(1).Concat(Enumerable.Repeat(new Turn(""), 3));
        var client = new ScriptedClient(turns);
        var result = await MakeEngine(client, NoCap()).RunAsync([], "go");

        Assert.Equal(4, client.Requests.Count);
        Assert.Equal(2, result.Messages.Count(m => m.ImageSource == "empty reply"));
        Assert.Contains("your last reply was empty", result.Messages.First(m => m.ImageSource == "empty reply").Content);
        Assert.IsType<FollowThrough.Gap.Silent>(result.Unfinished);
        // The chat can go on from here: the turn says as much instead of being blank.
        Assert.Equal("(No reply.)", result.Messages[^1].Content);
        Assert.Equal(MessageRole.Assistant, result.Messages[^1].Role);
    }

    [Fact]
    public async Task ABlankReplyAfterAConclusionIsTheEnd()
    {
        // The model wrote its conclusion beside its last call, then nothing: that is a finished turn.
        var turns = new[] { new Turn("All done: the file is fixed.", [new ToolCall("w0", "echo", """{"text":"x"}""")]), new Turn("") };
        var client = new ScriptedClient(turns);
        var result = await MakeEngine(client, NoCap()).RunAsync([], "go");

        Assert.Equal(2, client.Requests.Count);
        Assert.Null(result.Unfinished);
        Assert.Equal("All done: the file is fixed.", result.LastReplyText);
    }

    [Fact]
    public async Task ALongAnswerCutOffByTheOutputLimitIsCarriedOnTenTimes()
    {
        var turns = Enumerable.Repeat(new Turn("more of the answer") { Finish = "length" }, 12);
        var client = new ScriptedClient(turns);
        var result = await MakeEngine(client, NoCap()).RunAsync([], "write it all");

        Assert.Equal(FollowThrough.MaxCutOffInARow + 1, client.Requests.Count);
        Assert.IsType<FollowThrough.Gap.CutOff>(result.Unfinished);
    }

    [Fact]
    public async Task AReplyCutOffBeforeItWroteAWordIsAskedOnlyTwice()
    {
        var turns = Work(1).Concat(Enumerable.Repeat(new Turn("") { Finish = "length" }, 5));
        var client = new ScriptedClient(turns);
        var result = await MakeEngine(client, NoCap()).RunAsync([], "go");

        Assert.Equal(1 + FollowThrough.MaxInARow + 1, client.Requests.Count);
        Assert.IsType<FollowThrough.Gap.CutOff>(result.Unfinished);
        // No blank assistant turn is left in the transcript for a server to refuse, and no two user messages in a row.
        for (var i = 1; i < result.Messages.Count; i++)
            Assert.False(result.Messages[i].Role == MessageRole.User && result.Messages[i - 1].Role == MessageRole.User);
    }

    // MARK: - Going in circles

    /// <summary>Fails with its own message for each different text: a dozen of them in turn never look alike to the short
    /// windows, but go round and round.</summary>
    private sealed class PickyTool : IToolExecutor
    {
        public string Name => "picky";
        public ToolSpec Spec { get; } = new("picky", "fails", """{"type":"object","properties":{"text":{"type":"string"}}}""");

        public Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new ToolResult($"Error: {JsonArgs.String(arguments, "text")} does not match."));
    }

    [Fact]
    public async Task ALongCycleOfTheSameFailuresIsStopped()
    {
        // Twelve different failing calls, over and over: no StallTracker window sees one repeat often enough.
        var turns = Enumerable.Range(0, 400).Select(n => Turn.Calling(new ToolCall($"p{n}", "picky", $$"""{"text":"guess {{n % 12}}"}""")));
        var client = new ScriptedClient(turns);
        var result = await MakeEngine(client, NoCap(), new PickyTool()).RunAsync([], "fix it");

        Assert.True(result.Stalled);
        Assert.Equal(CircleWatch.StopText, result.LastReplyText);
        Assert.Equal(12 + CircleWatch.Limit, client.Requests.Count);
    }

    [Fact]
    public async Task ACircleIsNoticedAcrossRounds()
    {
        ToolCall Guess(int n) => new($"p{n}", "picky", $$"""{"text":"guess {{n % 12}}"}""");
        var first = await MakeEngine(new ScriptedClient(Enumerable.Range(0, 30).Select(n => Turn.Calling(Guess(n)))), Cap(30), new PickyTool())
            .RunAsync([], "fix it");
        Assert.True(first.HitIterationLimit);
        var client = new ScriptedClient(Enumerable.Range(30, 100).Select(n => Turn.Calling(Guess(n))));
        var second = await MakeEngine(client, Cap(100), new PickyTool()).RunAsync(first.Messages, "keep going", circles: first.Circles);

        Assert.True(second.Stalled);
        // The first round had already repeated 18 of the 30.
        Assert.Equal(CircleWatch.Limit - 18, client.Requests.Count);
    }

    [Fact]
    public void TheWatchCountsOnlyWhatIsSeenAgain()
    {
        var watch = new CircleWatch();
        for (var i = 0; i < 200; i++) watch.Note("run_shell_command", $$"""{"command":"step {{i}}"}""", "ok", failed: false);
        Assert.False(watch.IsStuck); // new every time

        watch = new CircleWatch();
        for (var i = 0; i < 200; i++) watch.Note("run_shell_command", """{"command":"curl localhost"}""", "pending", failed: false);
        Assert.False(watch.IsStuck); // a success of a tool that can change by waiting is never counted

        watch = new CircleWatch();
        for (var i = 0; i < CircleWatch.Limit; i++) watch.Note("edit", """{"file_path":"a.cs"}""", "Error: no match", failed: true);
        Assert.False(watch.IsStuck); // the first one was new
        watch.Note("edit", """{"file_path":"a.cs"}""", "Error: no match", failed: true);
        Assert.True(watch.IsStuck);
        Assert.Equal(CircleWatch.Limit + 1, watch.SameFailureInARow);
        watch.StartOver();
        Assert.False(watch.IsStuck);
    }

    [Fact]
    public void AFailureWhoseNumbersKeepChangingHasMoreRope()
    {
        var watch = new CircleWatch();
        for (var i = 0; i <= CircleWatch.Limit + 5; i++)
            watch.Note("run_shell_command", """{"command":"make"}""", $"Command exited with code 2. ({i}%)", failed: true);
        Assert.False(watch.IsStuck);
        for (var i = 0; i < CircleWatch.MovingLimit; i++)
            watch.Note("run_shell_command", """{"command":"make"}""", $"Command exited with code 2. ({i + 100}%)", failed: true);
        Assert.True(watch.IsStuck);
    }

    [Fact]
    public void LookingAtTheSameFewFilesAgainAndAgainIsACircle()
    {
        var watch = new CircleWatch();
        for (var round = 0; round < 12 && !watch.IsStuck; round++)
        {
            foreach (var file in new[] { "a.cs", "b.cs", "c.cs" })
                watch.Note("read_file", $$"""{"file_path":"{{file}}"}""", "text of " + file, failed: false);
        }
        Assert.True(watch.IsStuck);

        // Thirty-five different files read once more after a compaction are thirty-five repeats, and no circle.
        watch = new CircleWatch();
        for (var pass = 0; pass < 2; pass++)
        {
            for (var i = 0; i < 35; i++) watch.Note("read_file", $$"""{"file_path":"f{{i}}.cs"}""", "text " + i, failed: false);
        }
        Assert.False(watch.IsStuck);
    }

    // MARK: - Pictures

    /// <summary>A capture whose model copy is small and whose original is big.</summary>
    private sealed class DoubleShotTool : IToolExecutor
    {
        public string Name => "screenshot";
        public ToolSpec Spec { get; } = new("screenshot", "fake", "{}");

        public Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new ToolResult("Captured")
            {
                Images = [new MessageAttachment(AttachmentKind.Image, "shot.png", TestImages.Png(16, 12))],
                Originals = [new MessageAttachment(AttachmentKind.Image, "shot.png", TestImages.Png(64, 48))],
            });
    }

    [Fact]
    public async Task TheUserSeesWhatWasCapturedEvenWhenTheModelCant()
    {
        var events = new EventRecorder();
        var client = new ScriptedClient(Turn.Calling(new ToolCall("c1", "screenshot", "{}")), new Turn("ok"));
        var result = await MakeEngine(client, Cap(8) with { VisionEnabled = false }, new FakeShotTool()).RunAsync([], "look", sink: events.Record);

        Assert.DoesNotContain(result.Messages, m => m.ImageSource is not null);
        Assert.Single(Assert.Single(events.Of<EngineEvent.ToolImages>()).Images);
        Assert.Contains("shown to the user but not to you", result.Messages.First(m => m.Role == MessageRole.Tool).Content);
    }

    [Fact]
    public async Task TheUserIsShownTheCaptureAtItsOwnSize()
    {
        var events = new EventRecorder();
        var client = new ScriptedClient(Turn.Calling(new ToolCall("c1", "screenshot", "{}")), new Turn("ok"));
        var result = await MakeEngine(client, Cap(8), new DoubleShotTool()).RunAsync([], "look", sink: events.Record);

        var shown = Assert.Single(Assert.Single(events.Of<EngineEvent.ToolImages>()).Images);
        Assert.Equal((64, 48), ImageSize.Dimensions(shown.Data)!.Value);
        var sent = Assert.Single(result.Messages.Single(m => m.ImageSource is not null).Attachments!);
        Assert.Equal((16, 12), ImageSize.Dimensions(sent.Data)!.Value); // the model gets its own copy
    }

    [Fact]
    public void AScreenshotIsNamedByWhatItIsOf()
    {
        Assert.Equal("Godot", Engine.Preview(new ToolCall("c", "screenshot", """{"description":"the score","window":"Godot"}""")));
        Assert.Equal("10,20,300,200", Engine.Preview(new ToolCall("c", "screenshot", """{"window":" ","area":"10,20,300,200"}""")));
        Assert.Equal("screenshot", Engine.Preview(new ToolCall("c", "screenshot", """{"question":"is it blue?"}""")));
        Assert.Equal("http://localhost:3000", Engine.Preview(new ToolCall("c", BrowserCatalog.Navigate, """{"tab":"t1","url":"http://localhost:3000"}""")));
        Assert.Equal(@"C:\art\icon.png", Engine.Preview(new ToolCall("c", "view_image", """{"file_path":"C:\\art\\icon.png","question":"q"}""")));
    }

    [Fact]
    public void SeveralResultsOfOneStepShareTheWindow()
    {
        var one = ToolResultBudget.For(32_000);
        var four = ToolResultBudget.For(32_000, calls: 4);
        Assert.True(four.Head + four.Tail < one.Head + one.Tail);
        Assert.Equal(32_000 * 4 * 4 / 10 / 4, four.Head + four.Tail);
        var many = ToolResultBudget.For(8_000, calls: 12);
        Assert.Equal(ToolResultBudget.LeastShared, many.Head + many.Tail);
        Assert.Equal(ToolResultBudget.For(null, calls: 12), ToolResultBudget.For(null)); // no window, no sharing
    }

    [Fact]
    public void AnApprovalLentForOneRunCanBeTakenBack()
    {
        var grants = new ComputerGrants();
        grants.Grant(ComputerAccess.Observe);
        Assert.True(grants.Has(ComputerAccess.Observe));
        grants.Revoke(ComputerAccess.Observe);
        Assert.False(grants.Has(ComputerAccess.Observe));
    }
}
