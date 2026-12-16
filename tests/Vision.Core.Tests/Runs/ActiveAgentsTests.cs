namespace Vision.Core.Tests;

/// <summary>The sidebar's Active Agents list: what each chat's state turns into (group, model, phase, clock, stop), the order,
/// a stopped turn's phases not setting a later run's clock, the first-seen clock, and the monotonic refresh throttle.</summary>
public sealed class ActiveAgentsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void EachKindOfChatLandsInItsGroupInGroupOrder()
    {
        var agents = ActiveAgents.Collect(
        [
            new ActiveAgentSource("auto", "Nightly report") { Running = true, IsAutomation = true, SeenRunningAt = T0 },
            new ActiveAgentSource("thread", "Agent") { Running = true, Place = ActiveAgentPlace.AgentThread, SeenRunningAt = T0 },
            new ActiveAgentSource("cc", "Refactor") { Running = true, Place = ActiveAgentPlace.Code, SeenRunningAt = T0 },
            new ActiveAgentSource("task", "Docs") { Running = true, QueueTaskTitle = "Write the README", SeenRunningAt = T0 },
            new ActiveAgentSource("chat", "Question") { Running = true, SeenRunningAt = T0 },
            new ActiveAgentSource("idle", "Nothing"),
        ]);

        Assert.Equal(["chat", "cc", "thread", "auto", "task"], agents.Select(a => a.Id));
        Assert.Equal([ActiveAgentGroup.Chats, ActiveAgentGroup.Code, ActiveAgentGroup.AgentThreads, ActiveAgentGroup.Unattended, ActiveAgentGroup.Unattended],
            agents.Select(a => a.Group));
        var task = agents.Single(a => a.Id == "task");
        Assert.Equal("Task: Write the README", task.Detail);
        Assert.Equal(new ActiveAgentStop(ActiveAgentStopKind.Queue, "task"), task.Stop);
        Assert.Equal("Automation", agents.Single(a => a.Id == "auto").Detail);
        Assert.Equal(new ActiveAgentStop(ActiveAgentStopKind.Session, "chat"), agents.Single(a => a.Id == "chat").Stop);

        var sections = ActiveAgents.Grouped(agents);
        Assert.Equal(["Chats", "Code Agents", "Agent Threads", "Task Lists & Automations"], sections.Select(s => s.Group.Label()));
        Assert.Equal(2, sections[^1].Agents.Count);
    }

    [Fact]
    public void WithinAGroupTheLongestRunningComesFirst()
    {
        var agents = ActiveAgents.Collect(
        [
            new ActiveAgentSource("new", "B") { Running = true, SeenRunningAt = T0.AddMinutes(5) },
            new ActiveAgentSource("unknown", "C") { Running = true },
            new ActiveAgentSource("old", "A") { Running = true, SeenRunningAt = T0 },
        ]);
        Assert.Equal(["old", "new", "unknown"], agents.Select(a => a.Id));
    }

    [Fact]
    public void SubagentsAreListedFromTheirChatAndABackgroundOneStopsThroughThePool()
    {
        var source = new ActiveAgentSource("c", "Ship it")
        {
            Runs =
            [
                new AgentRunInfo("r1", "Find callers", "explore", false, T0) { Route = "Spark 2", Activity = "grep: Remove" },
                new AgentRunInfo("r2", "Review the change", "review", true, T0.AddSeconds(5)) { Server = "kimi" },
                new AgentRunInfo("r3", "Done already", "explore", false, T0) { Status = AgentRunStatus.Done },
            ],
            BackgroundJobs =
            [
                new BackgroundAgentJob("j1", "Review the change", T0.AddSeconds(5)),
                new BackgroundAgentJob("j2", "Audit the tests", T0.AddSeconds(9)),
                new BackgroundAgentJob("j3", "Old", T0) { Status = BackgroundAgentStatus.Done },
            ],
        };
        // The chat's own turn is over: its subagents and background agents are still listed.
        var agents = ActiveAgents.Collect([source]);

        Assert.Equal(["c/r1", "c/r2", "c/j2"], agents.Select(a => a.Id));
        Assert.All(agents, a => Assert.Equal((ActiveAgentGroup.Subagents, "c"), (a.Group, a.SessionId)));
        var foreground = agents[0];
        Assert.Equal(("Spark 2", "grep: Remove", "explore · from “Ship it”"), (foreground.Model, foreground.Phase, foreground.Detail));
        Assert.Null(foreground.Stop); // it stops with its chat's turn, and there is none here
        Assert.Equal(new ActiveAgentStop(ActiveAgentStopKind.BackgroundJob, "c", "j1"), agents[1].Stop);
        Assert.Equal("review, in the background · from “Ship it”", agents[1].Detail);
        Assert.Equal(("Background agent · from “Ship it”", "Working"), (agents[2].Detail, agents[2].Phase));
        Assert.Equal(new ActiveAgentStop(ActiveAgentStopKind.BackgroundJob, "c", "j2"), agents[2].Stop);
    }

    /// <summary>A foreground subagent runs inside its chat's turn: its stop is the chat row's own, whatever that stops.</summary>
    [Fact]
    public void AForegroundSubagentsStopIsItsChatsOwn()
    {
        AgentRunInfo[] runs =
        [
            new AgentRunInfo("r1", "Find callers", "explore", false, T0),
            new AgentRunInfo("r2", "Review", "review", true, T0),
        ];
        var chat = new ActiveAgentSource("c", "Ship it") { Running = true, SeenRunningAt = T0, Runs = runs };
        var agents = ActiveAgents.Collect([chat]);
        Assert.Equal(["c", "c/r1", "c/r2"], agents.Select(a => a.Id));
        Assert.Equal(new ActiveAgentStop(ActiveAgentStopKind.Session, "c"), agents[1].Stop);
        Assert.Null(agents[2].Stop); // a background one stops through its pool job, and this one has none yet

        var task = ActiveAgents.Collect([chat with { QueueTaskTitle = "Write the README" }]);
        Assert.Equal(new ActiveAgentStop(ActiveAgentStopKind.Queue, "c"), task.Single(a => a.Id == "c/r1").Stop);
    }

    [Fact]
    public void ThePhaseSaysTheMostTellingThingFirst()
    {
        Assert.Equal("Waiting for your permission", ActiveAgents.Phase(waitingForPermission: true, stopping: true));
        Assert.Equal("Stopping…", ActiveAgents.Phase(stopping: true, retryAttempt: 2));
        Assert.Equal("Retrying (attempt 2)", ActiveAgents.Phase(retryAttempt: 2, activity: "Compacting…"));
        Assert.Equal("Compacting conversation…", ActiveAgents.Phase(activity: " Compacting conversation… ", goalRound: 2));
        Assert.Equal("Goal round 2 · Execution · Running grep",
            ActiveAgents.Phase(goalRound: 2, turnPhase: TurnPhase.Execution, runningTool: "grep", thinking: true));
        Assert.Equal("Planning · Thinking", ActiveAgents.Phase(turnPhase: TurnPhase.Planning, thinking: true));
        Assert.Equal("Working", ActiveAgents.Phase(turnPhase: TurnPhase.Results));
    }

    [Fact]
    public void AChatWaitingForAYesOrNoNeedsAttention()
    {
        var agent = Assert.Single(ActiveAgents.Collect([new ActiveAgentSource("c", "Chat") { Running = true, WaitingForPermission = true, Model = "glm-4.6" }]));
        Assert.True(agent.NeedsAttention);
        Assert.Equal(("glm-4.6", "Waiting for your permission"), (agent.Model, agent.Phase));
    }

    /// <summary>A stopped turn keeps its phases; a later run that begins none (/compact) must not take its clock (Mac e2ffee8).</summary>
    [Fact]
    public void AStaleTurnPhaseDoesNotSetTheClock()
    {
        var watching = T0;
        var seen = T0.AddHours(2);
        ActiveAgent Run(DateTimeOffset phaseStart, DateTimeOffset seenAt) => Assert.Single(ActiveAgents.Collect(
            [new ActiveAgentSource("c", "Chat") { Running = true, Phase = TurnPhase.Planning, PhaseStartedAt = phaseStart, SeenRunningAt = seenAt }],
            watching));

        var stale = Run(T0.AddMinutes(10), seen);
        Assert.Equal(seen, stale.StartedAt); // the last turn's phase start is not this run's
        Assert.Equal("Working", stale.Phase); // nor is its phase

        var fresh = Run(seen.AddSeconds(-1), seen);
        Assert.Equal(seen.AddSeconds(-1), fresh.StartedAt); // this turn's phases give its real start
        Assert.Equal("Planning", fresh.Phase);

        // Already running when the list began watching: any earlier start may be this turn's.
        var early = Run(T0.AddMinutes(-30), watching);
        Assert.Equal(T0.AddMinutes(-30), early.StartedAt);
    }

    [Fact]
    public void APhaseThatIsOverDescribesNoRunningTurn()
    {
        var agent = Assert.Single(ActiveAgents.Collect(
            [new ActiveAgentSource("c", "Chat") { Running = true, Phase = TurnPhase.Execution, PhaseStartedAt = T0, PhaseOver = true, SeenRunningAt = T0.AddSeconds(1) }]));
        Assert.Equal(("Working", T0.AddSeconds(1)), (agent.Phase, agent.StartedAt));
        // A /goal's own start wins over everything.
        var goal = Assert.Single(ActiveAgents.Collect(
            [new ActiveAgentSource("c", "Chat") { Running = true, GoalStartedAt = T0.AddMinutes(-5), GoalRound = 3, SeenRunningAt = T0 }]));
        Assert.Equal((T0.AddMinutes(-5), "Goal round 3"), (goal.StartedAt, goal.Phase));
    }

    [Fact]
    public void TheSameChatsGiveTheSameList()
    {
        IReadOnlyList<ActiveAgentSource> sources = [new ActiveAgentSource("c", "Chat") { Running = true, SeenRunningAt = T0, Model = "m" }];
        Assert.True(ActiveAgents.Same(ActiveAgents.Collect(sources), ActiveAgents.Collect(sources)));
        Assert.False(ActiveAgents.Same(ActiveAgents.Collect(sources),
            ActiveAgents.Collect([sources[0] with { RunningTool = "grep" }])));
    }

    [Fact]
    public void TheRunningClockRemembersTheFirstSightingUntilTheChatGoesIdle()
    {
        var now = T0;
        var clock = new RunningClock(() => now);
        Assert.Equal(T0, clock.Seen("c", true));
        now = T0.AddSeconds(30);
        Assert.Equal(T0, clock.Seen("c", true));
        Assert.Null(clock.Seen("c", false));
        Assert.Equal(now, clock.Seen("c", true)); // a new run, a new clock
        clock.Keep([]);
        now = T0.AddMinutes(5);
        Assert.Equal(now, clock.Seen("c", true)); // a deleted chat was forgotten

        // Watching again: what was seen before the pause may have ended and started again unseen.
        now = T0.AddMinutes(20);
        clock.Clear();
        Assert.Equal(now, clock.Seen("c", true));
    }

    [Fact]
    public void TheThrottleRefreshesAtMostOncePerIntervalOnAMonotonicClock()
    {
        var time = TimeSpan.FromSeconds(100);
        var throttle = new RefreshThrottle(TimeSpan.FromMilliseconds(500), () => time);

        Assert.Equal(TimeSpan.FromMilliseconds(50), throttle.Changed()); // never refreshed: soon
        Assert.Null(throttle.Changed()); // one on its way already
        throttle.Refreshed();

        time += TimeSpan.FromMilliseconds(100);
        Assert.Equal(TimeSpan.FromMilliseconds(400), throttle.Changed()); // the rest of the interval
        Assert.True(throttle.Pending);
        throttle.Refreshed();

        time += TimeSpan.FromSeconds(10);
        Assert.Equal(TimeSpan.FromMilliseconds(50), throttle.Changed()); // long since the last: soon
        throttle.Refreshed();

        // A clock that went back (it can't, monotonic — but a bad source must not stall refreshes): never longer than the interval.
        time -= TimeSpan.FromHours(1);
        Assert.Equal(TimeSpan.FromMilliseconds(500), throttle.Changed());
        throttle.Cancel();
        Assert.False(throttle.Pending);
    }
}
