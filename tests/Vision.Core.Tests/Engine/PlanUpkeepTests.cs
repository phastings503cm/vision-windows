using System.Runtime.CompilerServices;

namespace Vision.Core.Tests;

/// <summary>The engine's part in keeping a plan up to date: a reminder when the work has got ahead of it, and one question when a run is
/// about to end with steps open. Neither may get in the way of the reply. Ported from PlanUpkeepTests.swift (Vision for macOS 0.26).</summary>
public sealed class PlanUpkeepTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-plan-upkeep");

    public void Dispose() => _root.Dispose();

    /// <summary>One scripted reply, or a failure.</summary>
    internal sealed record Step(string Text = "", IReadOnlyList<ToolCall>? Calls = null, Exception? Error = null);

    /// <summary>Replies in order, "done" once the script runs out.</summary>
    internal sealed class Script(IEnumerable<Step> steps) : ILlmClient
    {
        private readonly Lock _lock = new();
        private readonly Queue<Step> _steps = new(steps);
        private readonly List<LlmRequest> _sent = [];

        public IReadOnlyList<LlmRequest> Requests
        {
            get
            {
                lock (_lock) return [.. _sent];
            }
        }

        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Step step;
            lock (_lock)
            {
                _sent.Add(request);
                step = _steps.Count > 0 ? _steps.Dequeue() : new Step("done");
            }
            await Task.Yield();
            if (step.Error is not null) throw step.Error;
            if (step.Text.Length > 0) yield return new LlmStreamEvent.Text(step.Text);
            yield return new LlmStreamEvent.Done(step.Calls ?? [], "stop", null);
        }

        public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(["m"]);
    }

    /// <summary>Only looks at something: dir, git log.</summary>
    private sealed class LookTool : IToolExecutor
    {
        public string Name => "look";
        public ToolSpec Spec { get; } = new("look", "looks", """{"type":"object","properties":{}}""");
        public Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new ToolResult("main.cs"));
    }

    /// <summary>What the chat was shown of a run.</summary>
    internal sealed class Shown
    {
        private readonly Lock _lock = new();
        public string Streamed { get; private set; } = "";
        public List<string> Replies { get; } = [];
        public List<string> Tools { get; } = [];
        public List<string> Outputs { get; } = [];

        public void Note(EngineEvent e)
        {
            lock (_lock)
            {
                switch (e)
                {
                    case EngineEvent.TextDelta d: Streamed += d.Text; break;
                    case EngineEvent.AssistantMessage m when m.Text.Length > 0: Replies.Add(m.Text); break;
                    case EngineEvent.ToolStarted t: Tools.Add(t.Name); break;
                    case EngineEvent.ToolFinished f: Outputs.Add(f.Output); break;
                }
            }
        }
    }

    internal sealed record Ran(RunResult Result, Shown Shown, List<string> Asked, int Requests, List<IReadOnlyList<TodoItem>> Plans);

    private async Task<Ran> RunAsync(IEnumerable<Step> steps, IReadOnlyList<TodoItem>? plan = null, bool carriesOn = false, bool mayCarryOn = false,
                                     int iterations = 60, int depth = 0, BackgroundAgents? pool = null)
    {
        var script = new Script(steps);
        var plans = new List<IReadOnlyList<TodoItem>>();
        var engine = new Engine(script, new ToolRegistry([new EchoTool(), new LookTool(), new TodoWriteTool()]), "system",
            new EngineConfig("m") { MaxIterations = iterations, ToolTimeout = TimeSpan.FromSeconds(5), Depth = depth, Retry = new RetryPolicy { Delay = _ => TimeSpan.Zero } },
            _root.Path, new PermissionPolicy(PermissionPreset.WorkspaceWrite, _root.Path), Gates.Allow)
        {
            BackgroundAgents = pool,
            OnTodos = items =>
            {
                lock (plans) plans.Add(items);
            },
        };
        var shown = new Shown();
        var result = await engine.RunAsync([], "go", sink: shown.Note, plan: new RunPlan(plan ?? [], carriesOn, mayCarryOn));
        var asked = script.Requests.Select(r => r.Messages.LastOrDefault()).Where(m => m?.ImageSource == ClosingAsk.Source)
            .Select(m => m!.Content ?? "").ToList();
        return new Ran(result, shown, asked, script.Requests.Count, plans);
    }

    private static Step Todo(string arguments, string saying = "") =>
        new(saying, [new ToolCall("t" + arguments.Length, TodoWriteTool.ToolName, arguments)]);

    private static Step Say(string text) => new(text);

    private static Step Work(int number, string saying = "") =>
        new(saying, [new ToolCall("w" + number, "echo", $"{{\"text\":\"step {number}\"}}")]);

    private static Step Look => new("", [new ToolCall("look", "look", "{}")]);

    private static IEnumerable<Step> WorkSteps(int count, int from = 0) => Enumerable.Range(from, count).Select(n => Work(n));

    private const string TwoSteps = """{"todos":[{"content":"Build the page","status":"in_progress"},{"content":"Test it","status":"pending"}]}""";
    private const string Answer = "The page is built and its tests pass.";

    /// <summary>A run that writes its plan, does one thing, and goes on with <paramref name="rest"/>.</summary>
    private static IEnumerable<Step> Begun(params Step[] rest) => [Todo(TwoSteps), Work(0), .. rest];

    private static List<TodoItem> Items(TodoStatus first, TodoStatus second) =>
        [new TodoItem("1", "Build the page", first), new TodoItem("2", "Test it", second)];

    private static List<string> ToolOutputs(Ran ran) =>
        ran.Result.Messages.Where(m => m.Role == MessageRole.Tool).Select(m => m.Content ?? "").ToList();

    private static bool IsAssistant(LlmMessage message, string text) => message.Role == MessageRole.Assistant && message.Content == text;

    // MARK: Asked once, at the end

    [Fact]
    public async Task ARunThatEndsWithStepsOpenIsAskedToSettleThemAndItsReplyStaysTheLastWord()
    {
        var ran = await RunAsync(Begun(Say(Answer), Todo("""{"done":[1,2]}""", "Ticking them off.")));
        Assert.Single(ran.Asked);
        Assert.Contains("1. Build the page; 2. Test it", ran.Asked[0]);
        Assert.Contains("{\"done\":[1,2]}", ran.Asked[0]);
        Assert.Equal(4, ran.Requests); // once every step is settled the run ends, without another reply

        Assert.Equal(Answer, ran.Result.FinalText);
        Assert.Equal(Answer, ran.Result.LastReplyText);
        Assert.True(IsAssistant(ran.Result.Messages[^1], Answer), "the next turn finds the reply last");
        Assert.DoesNotContain(ran.Result.Messages, m => m.ImageSource == ClosingAsk.Source);
        Assert.Single(ran.Result.Messages, m => m.Content == Answer);

        Assert.Equal([Answer], ran.Shown.Replies); // the settling isn't shown
        Assert.Equal(Answer, ran.Shown.Streamed);
        Assert.Equal(["todo_write", "echo"], ran.Shown.Tools);
        Assert.Equal([TodoStatus.Completed, TodoStatus.Completed], ran.Plans[^1].Select(i => i.Status)); // but the plan's ticks are
    }

    [Fact]
    public async Task AnswersToTheQuestionDoNotReplaceTheReply()
    {
        // It says the same again: nothing new to show.
        var repeated = await RunAsync(Begun(Say(Answer), Say(Answer)));
        Assert.Equal([Answer], repeated.Shown.Replies);
        Assert.Single(repeated.Result.Messages, m => m.Content == Answer);
        // It says why a step stays open: worth showing, under the reply that still counts.
        const string why = "Step 2 stays open: the browser is missing on this PC.";
        var explained = await RunAsync(Begun(Say(Answer), Say(why)));
        Assert.Single(explained.Asked);
        Assert.Equal([Answer, why], explained.Shown.Replies);
        Assert.Equal(Answer, explained.Result.LastReplyText);
        Assert.True(IsAssistant(explained.Result.Messages[^1], why));
        Assert.Equal([TodoStatus.InProgress, TodoStatus.Pending], explained.Plans[^1].Select(i => i.Status)); // nobody ticks for the agent
    }

    [Fact]
    public async Task AGoalsVerdictSurvivesTheQuestion()
    {
        var verdict = Answer + "\n" + GoalProtocol.CompleteMarker;
        foreach (var last in new[] { Todo("""{"done":[1,2]}"""), Say("The plan is up to date.") })
        {
            var ran = await RunAsync(Begun(Say(verdict), last));
            Assert.Single(ran.Asked);
            Assert.IsType<GoalStatus.Complete>(GoalProtocol.Status(ran.Result.LastReplyText));
        }
        // Also over more work, unless that ends in a verdict of its own.
        var kept = await RunAsync(Begun(Say(verdict), Work(5), Say("Checked it once more.")));
        Assert.IsType<GoalStatus.Complete>(GoalProtocol.Status(kept.Result.LastReplyText));
        var changed = await RunAsync(Begun(Say(verdict), Work(5), Say(GoalProtocol.BlockedMarker + ": the API key")));
        Assert.Equal("the API key", Assert.IsType<GoalStatus.Blocked>(GoalProtocol.Status(changed.Result.LastReplyText)).Reason);
    }

    [Fact]
    public async Task AVerdictByToolIsAskedAboutAndStays()
    {
        // goal_complete ends a run at once (Vision for Windows' goal tools): the steps it left open are asked about all the same.
        var registryCall = new Step("All built.", [new ToolCall("g", GoalCompleteTool.ToolName, """{"summary":"built"}""")]);
        var script = new Script([Todo(TwoSteps), Work(0), registryCall, Todo("""{"done":[1,2]}""")]);
        var engine = new Engine(script, new ToolRegistry([new EchoTool(), new TodoWriteTool(), new GoalCompleteTool()]), "system",
            new EngineConfig("m") { MaxIterations = 60, ToolTimeout = TimeSpan.FromSeconds(5) },
            _root.Path, new PermissionPolicy(PermissionPreset.WorkspaceWrite, _root.Path), Gates.Allow);
        var result = await engine.RunAsync([], "go", plan: new RunPlan([]));
        Assert.Contains(script.Requests, r => r.Messages[^1].ImageSource == ClosingAsk.Source);
        Assert.IsType<GoalStatus.Complete>(result.Goal);
        Assert.Equal("All built.", result.LastReplyText);
        Assert.Equal(4, script.Requests.Count);
    }

    [Fact]
    public async Task AVerdictAloneIsNoWorkOnThePlanItCarriesOnWith()
    {
        // A resumed goal that says at once that it is done did nothing for its plan: it isn't asked to settle the steps still open,
        // whether it says so in words (the Mac's GOAL_COMPLETE line) or by goal_complete (Vision for Windows' goal tools).
        var carried = Items(TodoStatus.Completed, TodoStatus.InProgress);
        var said = await RunAsync([Say(Answer + "\n" + GoalProtocol.CompleteMarker)], plan: carried, carriesOn: true);
        Assert.Empty(said.Asked);
        Assert.Equal(1, said.Requests);

        foreach (var call in new[] { new ToolCall("g", GoalCompleteTool.ToolName, """{"summary":"built"}"""),
                                     new ToolCall("g", GoalBlockedTool.ToolName, """{"reason":"the API key"}""") })
        {
            var script = new Script([new Step("", [call])]);
            var engine = new Engine(script, new ToolRegistry([new EchoTool(), new TodoWriteTool(), new GoalCompleteTool(), new GoalBlockedTool()]),
                "system", new EngineConfig("m") { MaxIterations = 60, ToolTimeout = TimeSpan.FromSeconds(5) },
                _root.Path, new PermissionPolicy(PermissionPreset.WorkspaceWrite, _root.Path), Gates.Allow);
            var result = await engine.RunAsync([], "go", plan: new RunPlan(carried, CarriesOn: true));
            Assert.DoesNotContain(script.Requests, r => r.Messages[^1].ImageSource == ClosingAsk.Source);
            Assert.Single(script.Requests);
            Assert.NotNull(result.Goal);
        }
    }

    [Fact]
    public async Task WorkThatWasStillToDoIsShownAndAnswersAnew()
    {
        var ran = await RunAsync(Begun(Say(Answer), Work(7, "The test was still missing."), Say("Now the test is in as well.")));
        Assert.Single(ran.Asked); // asked once, though the plan is still open
        Assert.Equal([Answer, "The test was still missing.", "Now the test is in as well."], ran.Shown.Replies);
        Assert.Equal(string.Concat(ran.Shown.Replies), ran.Shown.Streamed); // what was held back is shown, once
        Assert.Equal(["todo_write", "echo", "echo"], ran.Shown.Tools);
        Assert.Equal("Now the test is in as well.", ran.Result.FinalText);
        Assert.Null(ran.Result.Unfinished);
    }

    [Fact]
    public async Task TheSettlingIsBounded()
    {
        var stubborn = Enumerable.Repeat(Todo("""{"current":2}"""), 20);
        var ran = await RunAsync([.. Begun(Say(Answer)), .. stubborn]);
        Assert.Equal(3 + ClosingAsk.MaxReplies, ran.Requests);
        Assert.Equal(Answer, ran.Result.FinalText);
        Assert.True(IsAssistant(ran.Result.Messages[^1], Answer));
        Assert.Equal(["todo_write", "echo"], ran.Shown.Tools);
    }

    [Fact]
    public async Task AServerThatFailsMeanwhileDoesNotCostTheReply()
    {
        var ran = await RunAsync(Begun(Say(Answer), new Step(Error: LlmException.Http(503, "loading"))));
        Assert.Equal(4, ran.Requests); // not tried again
        Assert.Equal(Answer, ran.Result.FinalText);
        Assert.True(IsAssistant(ran.Result.Messages[^1], Answer));
        Assert.DoesNotContain(ran.Result.Messages, m => m.ImageSource == ClosingAsk.Source);
    }

    // MARK: Not asked

    [Theory]
    [InlineData("The page is built. Which colour should the header be?")]
    [InlineData("I need your API key before I can go on.")]
    [InlineData("GOAL_BLOCKED: the API key")]
    public async Task NobodyIsAskedWhenTheUserHasTheNextWord(string reply)
    {
        var ran = await RunAsync(Begun(Say(reply)));
        Assert.Empty(ran.Asked);
        Assert.Equal(reply, ran.Result.FinalText);
    }

    [Fact]
    public async Task NobodyIsAskedAboutAPlanTheRunDidNoWorkFor()
    {
        var written = await RunAsync([Todo(TwoSteps), Say("That is how I would go about it.")]);
        Assert.Empty(written.Asked); // a plan was all that was asked for
        // One from an earlier request is none of this run's business, and goes on being there.
        var old = await RunAsync([.. WorkSteps(8), Say("Renamed.")], plan: Items(TodoStatus.InProgress, TodoStatus.Pending));
        Assert.Empty(old.Asked);
        Assert.DoesNotContain(ToolOutputs(old), o => o.Contains("Automatic note", StringComparison.Ordinal));
        // The same list, carried on with, is.
        var carried = await RunAsync([Work(0), Say(Answer)], plan: Items(TodoStatus.InProgress, TodoStatus.Pending), carriesOn: true);
        Assert.Single(carried.Asked);
        // Nothing is open: nothing to ask.
        var done = await RunAsync(Begun(Todo("""{"done":[1,2]}"""), Say(Answer)));
        Assert.Empty(done.Asked);
    }

    /// <summary>"How would you go about it?" is answered with a plan, for which it may well have looked around.</summary>
    [Fact]
    public async Task LookingAroundForAPlanIsNoWorkOnIt()
    {
        const string plan = """{"todos":[{"content":"Build the page","status":"pending"},{"content":"Test it","status":"pending"}]}""";
        var ran = await RunAsync([Todo(plan), Look, Say("That is how I would go about it.")]);
        Assert.Empty(ran.Asked);
        var built = await RunAsync([Todo(plan), Look, Work(0), Say(Answer), Todo("""{"done":[1,2]}""")]);
        Assert.Single(built.Asked); // it built it
    }

    // MARK: A plan that may be meant

    /// <summary>"Looks good, build it" after a turn that only wrote a plan, to a model that never thinks of the plan again.</summary>
    [Fact]
    public async Task APlanThatMayBeMeantIsAskedAboutWithoutInsisting()
    {
        var waiting = Items(TodoStatus.Pending, TodoStatus.Pending);
        var built = await RunAsync([Work(0), Say(Answer), Todo("""{"done":[1,2]}""")], plan: waiting, mayCarryOn: true);
        Assert.Single(built.Asked);
        Assert.Contains("The plan the user sees still has open steps: 1. Build the page; 2. Test it.", built.Asked[0]);
        Assert.Contains("If it was something else, leave the plan as it is and reply only: OK.", built.Asked[0]);
        Assert.Equal([TodoStatus.Completed, TodoStatus.Completed], built.Plans[^1].Select(i => i.Status));
        Assert.Equal(Answer, built.Result.FinalText);
        // It was something else: the user sees nothing of the question.
        var other = await RunAsync([Work(0), Say("The typo is gone."), Say("OK.")], plan: waiting, mayCarryOn: true);
        Assert.Single(other.Asked);
        Assert.Equal(["The typo is gone."], other.Shown.Replies);
        Assert.Equal("The typo is gone.", other.Result.LastReplyText);
        Assert.True(IsAssistant(other.Result.Messages[^1], "The typo is gone."));
        Assert.Empty(other.Plans); // and the plan is left alone
    }

    [Fact]
    public async Task AQuestionBesideAPlanThatWaitsIsOnlyAnswered()
    {
        var waiting = Items(TodoStatus.Pending, TodoStatus.Pending);
        Assert.Empty((await RunAsync([Say("That error means the port is taken.")], plan: waiting, mayCarryOn: true)).Asked);
        Assert.Empty((await RunAsync([Look, Look, Say("That error means the port is taken.")], plan: waiting, mayCarryOn: true)).Asked);
        // Once it ticks a step, the plan is its own.
        var taken = await RunAsync([Todo("""{"current":1}"""), Work(0), Say(Answer), Todo("""{"done":[1,2]}""")], plan: waiting, mayCarryOn: true);
        Assert.Contains("Your plan still has open steps", taken.Asked[0]);
    }

    [Fact]
    public async Task ASubagentIsNotAskedNorReminded()
    {
        var ran = await RunAsync([Todo(TwoSteps), .. WorkSteps(8), Say(Answer)], depth: 1);
        Assert.Empty(ran.Asked);
        Assert.DoesNotContain(ToolOutputs(ran), o => o.Contains("Automatic note", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARunAtItsStepLimitIsNotAsked()
    {
        var ran = await RunAsync(Begun(Say(Answer)), iterations: 3);
        Assert.Empty(ran.Asked);
        Assert.Equal(Answer, ran.Result.FinalText);
    }

    [Fact]
    public async Task BackgroundAgentsThatStillWorkKeepThePlanOpen()
    {
        var pool = new BackgroundAgents();
        var (job, error) = pool.Launch("tests", async ct =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(20), ct);
            }
            catch (OperationCanceledException) { }
            return (true, "late");
        });
        Assert.Null(error);
        try
        {
            var ran = await RunAsync(Begun(Say("The page is built; the tests are still running.")), pool: pool);
            Assert.Empty(ran.Asked); // the chat goes on when they report
        }
        finally
        {
            pool.Stop(job!.Id);
        }
    }

    // MARK: Reminded on the way

    [Fact]
    public async Task WorkThatGetsAheadOfThePlanIsRemindedUnderAToolsResult()
    {
        var ran = await RunAsync([Todo(TwoSteps), .. WorkSteps(20), Say(Answer), Todo("""{"done":[1,2]}""")]);
        var outputs = ToolOutputs(ran);
        var reminded = Enumerable.Range(0, outputs.Count).Where(i => outputs[i].Contains("[Automatic note on your plan:", StringComparison.Ordinal)).ToList();
        // (The first result is the plan's.) After six steps, then after twelve more.
        Assert.Equal([6, 18], reminded);
        var note = outputs[6];
        Assert.StartsWith("echoed: step 5\n\n[", note);
        Assert.Contains("step 1 of 2 is still marked as in progress: Build the page", note);
        Assert.Contains("todo_write {\"done\":[1],\"current\":2}", note);
        Assert.DoesNotContain(ran.Shown.Outputs, o => o.Contains("Automatic note", StringComparison.Ordinal)); // for the model, not for the card
    }

    [Fact]
    public async Task ATickStartsTheCountAgain()
    {
        var ran = await RunAsync([Todo(TwoSteps), .. WorkSteps(5), Todo("""{"done":[1],"current":2}"""), .. WorkSteps(5, 50),
                                  Todo("""{"done":[2]}"""), Say(Answer)]);
        Assert.DoesNotContain(ToolOutputs(ran), o => o.Contains("Automatic note", StringComparison.Ordinal));
        Assert.Empty(ran.Asked);
    }

    [Fact]
    public void AKeeperKnowsWhoseThePlanIs()
    {
        var keeper = new PlanKeeper(Items(TodoStatus.InProgress, TodoStatus.Pending));
        Assert.False(keeper.IsOurs);
        Assert.False(keeper.HasOpenSteps);
        keeper.Note(TodoWriteTool.ToolName, Items(TodoStatus.Completed, TodoStatus.InProgress));
        Assert.True(keeper.IsOurs); // it was taken up again
        Assert.True(keeper.HasOpenSteps);
        Assert.False(keeper.HasBegun); // one look at the list is no work
        keeper.Note("read_file", null);
        Assert.True(keeper.HasBegun); // a step is started, and it looked around for it
        keeper.Note(TodoWriteTool.ToolName, []);
        Assert.False(keeper.IsOurs); // cleared
        // Every step still to do: reading around for a plan is not working on it, changing something is.
        var fresh = new PlanKeeper();
        fresh.Note(TodoWriteTool.ToolName, Items(TodoStatus.Pending, TodoStatus.Pending));
        fresh.Note("read_file", null);
        Assert.False(fresh.HasBegun);
        fresh.Note("run_shell_command", null);
        Assert.False(fresh.HasBegun); // `git log` is a command as well
        fresh.Note("edit", null, changedFiles: true);
        Assert.True(fresh.HasBegun);
    }

    [Fact]
    public void AKeeperTakesAGuessForWhatItIs()
    {
        var keeper = new PlanKeeper(Items(TodoStatus.Pending, TodoStatus.Pending), maybeCarriedOn: true);
        Assert.True(keeper.IsAGuess);
        // Reminded only once files changed, and then without insisting.
        for (var i = 0; i < 20; i++)
        {
            keeper.Note("read_file", null);
            Assert.Null(keeper.StepEnded());
        }
        Assert.False(keeper.HasBegun);
        keeper.Note("edit", null, changedFiles: true);
        Assert.True(keeper.HasBegun);
        Assert.Contains("If this is about something else, leave it as it is.", keeper.StepEnded() ?? "");
        keeper.Note(TodoWriteTool.ToolName, Items(TodoStatus.Completed, TodoStatus.InProgress));
        Assert.False(keeper.IsAGuess); // now it has said so
        // Carried on with for certain, it never was one.
        Assert.False(new PlanKeeper(Items(TodoStatus.Pending, TodoStatus.Pending), carriedOn: true, maybeCarriedOn: true).IsAGuess);
        Assert.False(new PlanKeeper(maybeCarriedOn: true).IsOurs); // there is no plan
    }

    [Fact]
    public void WaitingIsNoWork()
    {
        var keeper = new PlanKeeper(Items(TodoStatus.InProgress, TodoStatus.Pending), carriedOn: true);
        for (var i = 0; i < 50; i++)
        {
            keeper.Note(AgentStatusTool.ToolName, null);
            Assert.Null(keeper.StepEnded());
        }
    }

    // MARK: The question itself

    [Fact]
    public void EveryReasonGoesInOneMessage()
    {
        var one = ClosingAsk.Message([new ClosingReason.OpenPlan(Items(TodoStatus.Completed, TodoStatus.Pending))]);
        Assert.StartsWith("[Automatic message, not from the user: before this ends: Your plan still has open steps: 2. Test it.", one);
        Assert.Contains("{\"done\":[2]}", one);
        var two = ClosingAsk.Message([new ClosingReason.OpenPlan(Items(TodoStatus.Completed, TodoStatus.Pending)),
                                      new ClosingReason.OpenPlan(Items(TodoStatus.Pending, TodoStatus.Pending))]);
        Assert.Contains("\n1. Your plan", two);
        Assert.Contains("\n2. Your plan", two);
        Assert.Equal(2, two.Split("Automatic message").Length); // in one message
    }

    [Theory]
    [InlineData("The page works. Which colour do you want for the header?", true)]
    [InlineData("Two ways to go on. Which one?\n1. A new column\n2. A new table", true)]
    [InlineData("Let me know which of the two you prefer.", true)]
    [InlineData("I need your approval for the migration.", true)]
    [InlineData("**Should I also change the tests?**", true)]
    [InlineData(Answer, false)]
    [InlineData("All done. Let me know if you'd like any changes!", false)]
    [InlineData("Done. Is there anything else?", false)]
    [InlineData("The check looks like this:\n```\nready?\n```", false)]
    [InlineData("It asks `are you sure?` before it deletes.", false)]
    [InlineData("All done.\nGOAL_COMPLETE", false)]
    [InlineData("", false)]
    public void WhoHasTheNextWord(string reply, bool handsBack) => Assert.Equal(handsBack, FollowThrough.HandsTurnBack(reply));

    [Theory]
    [InlineData("continue", true)]
    [InlineData("Yes please.", true)]
    [InlineData("go ahead!", true)]
    [InlineData("continue with the header instead", false)]
    [InlineData("Add a dark mode", false)]
    public void GoingOnIsNoNewRequest(string text, bool goesOn) => Assert.Equal(goesOn, Compaction.IsGoAhead(text));
}
