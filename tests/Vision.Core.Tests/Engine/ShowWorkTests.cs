using System.Runtime.CompilerServices;

namespace Vision.Core.Tests;

/// <summary>A run that changed something to see and is asked, once, to show it before it ends. The picture may not cost the user
/// anything: no question, no lost reply or verdict, no run that never ends. Ported from ShowWorkTests.swift (Vision for macOS 0.26).</summary>
public sealed class ShowWorkTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-show-work");

    public void Dispose() => _root.Dispose();

    private sealed record Step(string Text = "", IReadOnlyList<ToolCall>? Calls = null, Exception? Error = null);

    /// <summary>Replies in order, the last one again once the script runs out.</summary>
    private sealed class Script(IEnumerable<Step> steps) : ILlmClient
    {
        private readonly Lock _lock = new();
        private readonly List<Step> _steps = [.. steps];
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
                step = _steps.Count > 1 ? _steps[0] : _steps.FirstOrDefault() ?? new Step("done");
                if (_steps.Count > 1) _steps.RemoveAt(0);
            }
            await Task.Yield();
            if (step.Error is not null) throw step.Error;
            if (step.Text.Length > 0) yield return new LlmStreamEvent.Text(step.Text);
            yield return new LlmStreamEvent.Done(step.Calls ?? [], "stop", null);
        }

        public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(["m"]);
    }

    /// <summary>A tool by any name, which only says that it ran (and lets something happen while it runs).</summary>
    private sealed class NamedTool(string called, Func<Task>? meanwhile = null) : IToolExecutor
    {
        public string Name => called;
        public ToolSpec Spec { get; } = new(called, "a tool", """{"type":"object","properties":{}}""");

        public async Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
        {
            if (meanwhile is not null) await meanwhile();
            return new ToolResult($"{called} ran with {arguments}");
        }
    }

    /// <summary>A subagent, as far as its questions go: it wants to look at the screen, and to run a command.</summary>
    private sealed class AskingAgent : IToolExecutor
    {
        public string Name => AgentTool.ToolName;
        public ToolSpec Spec { get; } = new(AgentTool.ToolName, "a subagent", """{"type":"object","properties":{}}""");

        public async Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
        {
            var looks = await context.RequestPermission("s1", "screenshot", "look at Edge");
            var runs = await context.RequestPermission("s2", "run_shell_command", "git push");
            return new ToolResult($"looks: {looks.ToString().ToLowerInvariant()}, runs: {runs.ToString().ToLowerInvariant()}");
        }
    }

    /// <summary>What was shown, what was asked of the user, and how often the app was asked what is owed.</summary>
    private sealed class Notes
    {
        private readonly Lock _lock = new();
        public string Streamed { get; private set; } = "";
        public List<string> Replies { get; } = [];
        public List<string> Tools { get; } = [];
        public List<string> Outputs { get; } = [];
        public List<string> Questions { get; } = [];
        public int Checks { get; private set; }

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

        public void Question(string detail)
        {
            lock (_lock) Questions.Add(detail);
        }

        public void Check()
        {
            lock (_lock) Checks++;
        }
    }

    private sealed record Ran(RunResult Result, Notes Notes, List<string> Asked, int Requests);

    private static readonly ShowWork Page = new("index.html", new GoalScreenshot.Means(false, true, false));
    private const string Answer = "The page is built and its tests pass.";
    private const string Shows = "The start page with its blue header and three cards.";
    private static readonly string Verdict = Answer + "\n" + GoalProtocol.CompleteMarker;

    private async Task<Ran> RunAsync(IEnumerable<Step> steps, bool owes = true, ShowWork? work = null, PermissionPreset preset = PermissionPreset.WorkspaceWrite,
                                     int iterations = 60, int depth = 0, bool sees = true, bool agrees = true, SteeringInbox? inbox = null,
                                     CancellationToken stop = default, Func<Task>? meanwhile = null)
    {
        var script = new Script(steps);
        var notes = new Notes();
        IToolExecutor[] tools =
        [
            new NamedTool("browser_screenshot"), new NamedTool("screenshot"), new NamedTool("run_shell_command"),
            new NamedTool("browser_navigate", meanwhile), new EchoTool(), new TodoWriteTool(), new AskingAgent(),
        ];
        var engine = new Engine(script, new ToolRegistry(tools), "system",
            new EngineConfig("m") { MaxIterations = iterations, ToolTimeout = TimeSpan.FromSeconds(5), Depth = depth, VisionEnabled = sees, Retry = new RetryPolicy { Delay = _ => TimeSpan.Zero } },
            _root.Path, new PermissionPolicy(preset, _root.Path), (_, _, detail) =>
            {
                notes.Question(detail);
                return Task.FromResult(agrees);
            })
        {
            Steering = inbox,
        };
        var result = await engine.RunAsync([], "go", sink: notes.Note, cancellationToken: stop, toShow: () =>
        {
            notes.Check();
            return Task.FromResult(owes ? work ?? Page : null);
        });
        var asked = script.Requests.Select(r => r.Messages.LastOrDefault()).Where(m => m?.ImageSource == ClosingAsk.Source).Select(m => m!.Content ?? "").ToList();
        return new Ran(result, notes, asked, script.Requests.Count);
    }

    private static Step Say(string text) => new(text);

    private static Step Call(string tool, string arguments = "{}", string saying = "") =>
        new(saying, [new ToolCall($"{tool}-{arguments.Length}", tool, arguments)]);

    private static bool IsAssistant(LlmMessage message, string text) => message.Role == MessageRole.Assistant && message.Content == text;

    // MARK: Asked once, before it ends

    [Fact]
    public async Task ARunIsAskedOnceAndItsReplyStaysTheLastWord()
    {
        var ran = await RunAsync([Call("echo"), Say(Answer), Call("browser_navigate", """{"url":"http://localhost"}"""), Call("browser_screenshot"), Say(Shows)]);
        Assert.Single(ran.Asked);
        Assert.Equal(1, ran.Notes.Checks);
        Assert.Contains("You changed index.html, and the user hasn't seen how it looks now.", ran.Asked[0]);
        Assert.Contains("`browser_screenshot`", ran.Asked[0]);
        Assert.DoesNotContain("`screenshot`", ran.Asked[0]); // only what the chat may use

        Assert.Equal(["echo", "browser_navigate", "browser_screenshot"], ran.Notes.Tools); // what it does is seen
        Assert.Equal([Answer, Shows], ran.Notes.Replies);
        Assert.Equal(Answer + Shows, ran.Notes.Streamed);
        Assert.Equal(Answer, ran.Result.FinalText); // a picture's caption doesn't take the reply's place
        Assert.Equal(Answer, ran.Result.LastReplyText);
    }

    [Fact]
    public async Task AReplyThatOnlySaysTheSameAgainIsNotShownTwice()
    {
        var ran = await RunAsync([Say(Answer), Call("browser_screenshot", saying: Answer), Say(Answer)]);
        Assert.Equal([Answer], ran.Notes.Replies);
        Assert.Equal(Answer, ran.Notes.Streamed);
        Assert.True(IsAssistant(ran.Result.Messages[^1], Answer)); // the next turn finds the reply last
        Assert.DoesNotContain(ran.Result.Messages, m => m.ImageSource == ClosingAsk.Source);
    }

    [Fact]
    public async Task AGoalsVerdictSurvivesThePicture()
    {
        foreach (var last in new[] { Say(Shows), Say(Verdict), Say("I have no way to open it here.") })
        {
            var ran = await RunAsync([Say(Verdict), Call("browser_screenshot"), last]);
            Assert.Single(ran.Asked);
            Assert.IsType<GoalStatus.Complete>(GoalProtocol.Status(ran.Result.LastReplyText));
        }
    }

    /// <summary>A picture that couldn't be taken says nothing about the goal, whatever the model makes of it.</summary>
    [Fact]
    public async Task APictureThatFailsBlocksNoGoal()
    {
        var blocked = GoalProtocol.BlockedMarker + ": I can't open a browser here.";
        foreach (var before in new[] { Verdict, Answer })
        {
            var ran = await RunAsync([Say(before), Call("browser_navigate"), Say(blocked)]);
            Assert.Contains("neither unfinished nor blocked because of it", ran.Asked[0]);
            Assert.Equal(before, ran.Result.LastReplyText);
        }
        // With a plan open beside it, the one it says is blocked may well be a step.
        var ask = new ClosingAsk([new ClosingReason.OpenPlan([new TodoItem("1", "Upload it")]), new ClosingReason.ShowsWork(Page)],
                                 LlmMessage.Assistant(Answer), Answer, Answer);
        Assert.Equal(blocked, ask.Ending(blocked, blocked, stepsOpen: true).LastReplyText);
        Assert.Equal(Answer, ask.Ending(blocked, blocked, stepsOpen: false).LastReplyText);
    }

    /// <summary>The user writes while the picture is being taken. What they get is the answer to that, also after a verdict.</summary>
    [Fact]
    public async Task TheUsersWordsMeanwhileGetTheLastReply()
    {
        var inbox = new SteeringInbox();
        var ran = await RunAsync([Say(Verdict), Call("browser_navigate"), Say("The header is red now.")], inbox: inbox, meanwhile: () =>
        {
            inbox.Post("Make the header red instead.");
            return Task.CompletedTask;
        });
        Assert.Single(ran.Asked); // asked once in a run
        Assert.Equal([Verdict, "The header is red now."], ran.Notes.Replies);
        Assert.Equal("The header is red now.", ran.Result.FinalText);
        Assert.Equal("The header is red now.", ran.Result.LastReplyText); // the goal isn't done: they want something else
    }

    [Fact]
    public async Task NothingIsAskedWhenNothingIsOwedOrSomebodyElseHasTheNextWord()
    {
        var nothing = await RunAsync([Say(Answer)], owes: false);
        Assert.Empty(nothing.Asked);
        Assert.Equal(1, nothing.Notes.Checks);
        var question = await RunAsync([Say("The page is built. Which colour do you want for the header?")]);
        Assert.Empty(question.Asked);
        var blocked = await RunAsync([Say(GoalProtocol.BlockedMarker + ": the API key")]);
        Assert.Empty(blocked.Asked);
        var subagent = await RunAsync([Say(Answer)], depth: 1);
        Assert.Empty(subagent.Asked); // nobody sees a subagent's pictures
        var capped = await RunAsync([Say(Answer)], iterations: 1);
        Assert.Empty(capped.Asked); // there is no step left to answer in
        foreach (var ran in new[] { question, blocked, subagent, capped }) Assert.Equal(0, ran.Notes.Checks);
    }

    // MARK: No question to the user

    [Fact]
    public async Task WhatNeedsAYesIsRefusedWithoutOne()
    {
        var ran = await RunAsync([Say(Answer), Call("screenshot", """{"window":"Edge"}"""), Say("I can't show it here.")]);
        Assert.Empty(ran.Notes.Questions); // nobody asked for the picture
        Assert.Equal(0, ran.Result.DeniedCount); // and so nobody turned anything down
        Assert.StartsWith("Not done:", ran.Notes.Outputs[^1]);
        // Before that, the same tool asks as ever.
        var before = await RunAsync([Call("screenshot", """{"window":"Edge"}"""), Say(Answer)], owes: false);
        Assert.Single(before.Notes.Questions);
        // And in full access nothing is a question.
        var free = await RunAsync([Say(Answer), Call("screenshot", """{"window":"Edge"}"""), Say(Shows)], preset: PermissionPreset.FullAccess);
        Assert.StartsWith("screenshot ran", free.Notes.Outputs[^1]);
    }

    /// <summary>Handing the picture to a subagent is no way around that. What else a subagent needs, it may ask for.</summary>
    [Fact]
    public async Task ASubagentDoesNotAskForThePictureEither()
    {
        var ran = await RunAsync([Say(Answer), Call(AgentTool.ToolName), Say(Shows)]);
        Assert.Single(ran.Asked);
        Assert.Equal(["git push"], ran.Notes.Questions);
        Assert.Equal("looks: false, runs: true", ran.Notes.Outputs[^1]);
        // Before the run was asked for a picture, it asks as ever.
        var before = await RunAsync([Call(AgentTool.ToolName), Say(Answer)], owes: false);
        Assert.Equal(["look at Edge", "git push"], before.Notes.Questions);
    }

    [Fact]
    public void WorkItGoesBackToMayAskButNotForLookingAtIt()
    {
        var ask = new ClosingAsk([new ClosingReason.ShowsWork(Page)], LlmMessage.Assistant(Answer), Answer, Answer);
        Assert.False(ask.MayAsk("run_shell_command"));
        ask.Called(["browser_navigate"]);
        Assert.True(ask.Showing);
        ask.Called(["edit"]);
        Assert.False(ask.Showing); // it went back to work
        Assert.True(ask.MayAsk("run_shell_command"));
        Assert.False(ask.MayAsk("screenshot"));
        // The user wrote meanwhile: what it does next may be for that.
        ask.Interrupted(byUser: true);
        Assert.True(ask.MayAsk("screenshot"));
    }

    /// <summary>A command may be for the plan or for the picture. Until something else is done, what holds for a picture holds.</summary>
    [Fact]
    public void ACommandAndATickAreNotWorkOfTheirOwn()
    {
        List<TodoItem> plan = [new TodoItem("1", "Test it", TodoStatus.InProgress)];
        var ask = new ClosingAsk([new ClosingReason.OpenPlan(plan), new ClosingReason.ShowsWork(Page)], LlmMessage.Assistant(Answer), Answer, Answer);
        ask.Called(["run_shell_command"]);
        ask.Called([TodoWriteTool.ToolName]);
        Assert.True(ask.Showing);
        Assert.False(ask.MayAsk("run_shell_command")); // nobody is asked for a picture
        Assert.Contains("leave that step open", ask.NotAsked(saidNo: false));
        // About its plan alone, a command is the step that was left.
        var settle = new ClosingAsk([new ClosingReason.OpenPlan(plan)], LlmMessage.Assistant(Answer), Answer, Answer);
        settle.Called(["run_shell_command"]);
        Assert.True(settle.Worked);
        Assert.True(settle.MayAsk("run_shell_command"));
    }

    /// <summary>The user said no to the push. The question at the end is no way around that.</summary>
    [Fact]
    public async Task WhatTheUserSaidNoToIsNotTriedAgain()
    {
        const string plan = """{"todos":[{"content":"Build the page","status":"completed"},{"content":"Push it","status":"in_progress"}]}""";
        const string push = """{"command":"git push origin main"}""";
        var ran = await RunAsync([Call(TodoWriteTool.ToolName, plan), Call("echo"), Call("run_shell_command", push), Say("The page is built. It is not pushed."),
                                  Call("run_shell_command", push), Say("Step 2 stays open, as you didn't want it pushed.")], owes: false, agrees: false);
        Assert.Single(ran.Notes.Questions); // asked once
        Assert.Equal(1, ran.Result.DeniedCount);
        Assert.Single(ran.Asked);
        Assert.Contains("The user said no to part of this, so do no more of it now", ran.Asked[0]);
        Assert.DoesNotContain("do it now", ran.Asked[0]);
        Assert.Contains("they have already said no", ran.Notes.Outputs[^1]);
    }

    // MARK: It always ends

    [Fact]
    public async Task ShowingItIsGivenUpAfterAFewTries()
    {
        var tries = Enumerable.Range(1, 40).Select(n => Call("browser_navigate", $"{{\"url\":\"http://localhost/{n}\"}}")).ToList();
        var ran = await RunAsync([Say(Answer), .. tries]);
        Assert.Equal(1 + ClosingAsk.MaxShowingReplies, ran.Requests);
        Assert.Equal(Answer, ran.Result.LastReplyText);
        Assert.True(IsAssistant(ran.Result.Messages[^1], Answer));
        Assert.False(ran.Result.HitIterationLimit);
        Assert.False(ran.Result.Stalled);

        // Also on the last step the user's cap allows, and when it goes in circles.
        var capped = await RunAsync([Say(Answer), .. tries], iterations: 4);
        Assert.False(capped.Result.HitIterationLimit); // the work itself was done
        var circles = await RunAsync([Say(Answer), Call("browser_navigate")]);
        Assert.False(circles.Result.Stalled);
        Assert.Equal(Answer, circles.Result.LastReplyText);
    }

    /// <summary>A few replies can each wait for minutes for something that never comes up.</summary>
    [Fact]
    public void ShowingItIsGivenUpAfterAWhile()
    {
        var start = DateTimeOffset.UtcNow;
        var ask = new ClosingAsk([new ClosingReason.ShowsWork(Page)], LlmMessage.Assistant(Answer), Answer, Answer, start);
        var late = start + ClosingAsk.MaxShowingTime;
        Assert.False(ask.TakesTooLong(late)); // it hasn't tried anything
        ask.Called(["browser_navigate"]);
        Assert.False(ask.TakesTooLong(late.AddSeconds(-1)));
        Assert.True(ask.TakesTooLong(late));
        ask.Called(["edit"]);
        Assert.False(ask.TakesTooLong(late)); // work takes the time it takes
    }

    /// <summary>Stop while only the picture is missing: the work was done, and its reply and verdict stand.</summary>
    [Fact]
    public async Task StopWhileItShowsItsWorkKeepsTheReplyAndTheVerdict()
    {
        using var stop = new CancellationTokenSource();
        var ran = await RunAsync([Say(Verdict), Call("browser_navigate"), Say(Shows)], stop: stop.Token, meanwhile: async () =>
        {
            await stop.CancelAsync();
            await Task.Delay(TimeSpan.FromSeconds(4));
        });
        Assert.Equal(2, ran.Requests);
        Assert.Equal(Verdict, ran.Result.LastReplyText);
        Assert.True(IsAssistant(ran.Result.Messages[^1], Verdict));
        Assert.DoesNotContain(ran.Result.Messages, m => m.ImageSource == ClosingAsk.Source);
        // Before there is a reply, Stop ends the run as it always did.
        using var early = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync([Call("browser_navigate"), Say(Answer)], stop: early.Token, meanwhile: async () =>
        {
            await early.CancelAsync();
            await Task.Delay(TimeSpan.FromSeconds(4));
        }));
    }

    [Fact]
    public async Task AServerThatFailsMeanwhileEndsItWithTheReply()
    {
        var ran = await RunAsync([Say(Answer), Call("browser_navigate"), new Step(Error: LlmException.Http(503, "busy"))]);
        Assert.Equal(3, ran.Requests); // no waiting for a picture
        Assert.Equal(Answer, ran.Result.LastReplyText);
    }

    // MARK: Together with an open plan

    [Fact]
    public async Task AnOpenPlanAndThePictureAreAskedAboutTogether()
    {
        const string plan = """{"todos":[{"content":"Build the page","status":"in_progress"},{"content":"Test it","status":"pending"}]}""";
        var ran = await RunAsync([Call(TodoWriteTool.ToolName, plan), Call("echo"), Say(Answer), Call(TodoWriteTool.ToolName, """{"done":[1,2]}"""),
                                  Call("browser_screenshot"), Say(Shows)]);
        Assert.Single(ran.Asked); // one question
        var first = ran.Asked[0].IndexOf("\n1. Your plan still has open steps", StringComparison.Ordinal);
        var second = ran.Asked[0].IndexOf("\n2. You changed index.html", StringComparison.Ordinal);
        Assert.True(first >= 0 && second > first, ran.Asked[0]); // what is left to do comes before the picture of it
        Assert.Equal([TodoWriteTool.ToolName, "echo", "browser_screenshot"], ran.Notes.Tools); // the ticking isn't shown as a call
        Assert.Equal([Answer, Shows], ran.Notes.Replies);
        Assert.Equal(Answer, ran.Result.FinalText);
    }

    // MARK: What it is told

    [Fact]
    public void TheQuestionNamesAVideoWhereItMoves()
    {
        static string Question(GoalScreenshot.Means means, bool moves, bool acts = false) =>
            ClosingAsk.Message([new ClosingReason.ShowsWork(new ShowWork("player.gd", means, moves, acts))]);
        var all = new GoalScreenshot.Means(true, true, true);
        Assert.DoesNotContain("What moves", Question(all, moves: false));
        var video = Question(all, moves: true);
        Assert.Contains("record a few seconds of it with `record_video`", video);
        Assert.Contains("Leave out `actions`", video); // they are the keyboard and the mouse
        Assert.Contains("Play it with `actions`", Question(all, moves: true, acts: true));
        // A page in the browser can't be recorded without the screen.
        Assert.DoesNotContain("record a few seconds", Question(new GoalScreenshot.Means(false, true, false), moves: true));
    }

    /// <summary>A server started with run_shell_command blocks it until it ends.</summary>
    [Fact]
    public void WhatKeepsRunningHasItsOwnTool()
    {
        Assert.Contains("start it with `process_start` and end it with `process_stop`", ClosingAsk.Message([new ClosingReason.ShowsWork(Page)]));
        Assert.Superset(new HashSet<string> { "process_start", "process_stop" }, new ClosingReason.ShowsWork(Page).Tools.ToHashSet());
    }

    /// <summary>Many local models are given no pictures. The user is, so they can still take one, but not say how it looks.</summary>
    [Fact]
    public async Task AModelThatIsGivenNoPicturesIsNotAskedToJudgeOne()
    {
        var blind = await RunAsync([Say(Answer), Call("browser_screenshot"), Say("I captured the start page.")], sees: false);
        Assert.Contains("You aren't given the picture, only the user is.", blind.Asked[0]);
        Assert.Contains("`browser_snapshot` for a page", blind.Asked[0]);
        Assert.DoesNotContain("Look at the capture", blind.Asked[0]);
        Assert.DoesNotContain("say in one sentence what it shows", blind.Asked[0]);
        var seeing = await RunAsync([Say(Answer), Call("browser_screenshot"), Say(Shows)]);
        Assert.Contains("Look at the capture", seeing.Asked[0]);
    }

    [Fact]
    public void EveryToolItMayUseExists()
    {
        var known = new HashSet<string>(StringComparer.Ordinal) { RecordVideo.ToolName, "screenshot", "list_windows", "screen_watch", "ui_tree",
            "inspect_process", "mouse", "keyboard", "focus_app", "view_image" };
        known.UnionWith(ProcessTools.All().Select(t => t.Name));
        known.UnionWith(ToolRegistry.Standard().Names);
        known.UnionWith(BrowserCatalog.Names);
        foreach (var tool in new ClosingReason.ShowsWork(Page).Tools) Assert.Contains(tool, known);
    }
}
