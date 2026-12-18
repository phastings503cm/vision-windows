using System.IO;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>How the host turns its chats into the sidebar's Active Agents rows (Vision for macOS's ActiveAgentsRegistryTests), how
/// a row is stopped, which mode opens a chat, and the list's remembered fold.</summary>
public sealed class ActiveAgentsHostTests : RunControlHarness
{
    private static readonly DateTimeOffset T5 = DateTimeOffset.FromUnixTimeSeconds(5);

    private static IReadOnlyList<ActiveAgentSource> Sources(IEnumerable<SessionVM> sessions, Func<SessionVM, string?>? queueTask = null,
                                                            Func<string, bool>? isAutomation = null) =>
        AgentHost.ActiveAgentSources(sessions, queueTask ?? (_ => null), _ => "m", (_, running) => running ? T5 : null,
            isAutomation ?? (_ => false), DateTimeOffset.MinValue, TimeSpan.FromSeconds(3));

    private string ProjectFolder() => Project();

    [Fact]
    public void IdleChatsAreSkippedAndRunningOnesDescribed()
    {
        var idle = new SessionVM("idle", "Idle", null);
        var code = new SessionVM("code", "Code", ProjectFolder()) { Running = true };
        code.PendingGates.Add(new GateVM("g", "run_shell_command", "rm"));
        var thread = new SessionVM("thread", "Agent", null)
        {
            IsAgent = true, Running = true, Goal = new GoalState("ship it", 2, DateTimeOffset.FromUnixTimeSeconds(1)),
        };

        var result = Sources([idle, code, thread]);
        Assert.Equal(["code", "thread"], result.Select(s => s.Id));
        Assert.Equal(ActiveAgentPlace.Code, result[0].Place);
        Assert.Equal("m", result[0].Model);
        Assert.True(result[0].WaitingForPermission);
        Assert.Equal("Waiting for your permission", result[0].Phase);
        Assert.Equal(T5, result[0].StartedAt); // no goal or phase: when it began running
        Assert.Equal(ActiveAgentPlace.AgentThread, result[1].Place);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1), result[1].StartedAt); // a goal's clock starts with the goal
        Assert.Equal("Goal round 2", result[1].Phase);
    }

    /// <summary>A stopped turn keeps its phase card; a later run that begins none (/compact) must not take its clock.</summary>
    [Fact]
    public void AStaleTurnPhaseDoesNotSetTheClock()
    {
        var vm = new SessionVM("c", "Chat", null) { Running = true };
        var seen = DateTimeOffset.FromUnixTimeSeconds(10_000);
        var watching = DateTimeOffset.FromUnixTimeSeconds(1_000);
        ActiveAgentSource RunWith(DateTimeOffset phaseStart, DateTimeOffset since)
        {
            var state = new TurnPhaseState();
            state.BeginPlanning(TaskKind.OpenEnded, 1, phaseStart);
            vm.TurnPhase = state;
            // A turn that shows its plan card (Settings › General › Planning): its phase is named.
            vm.TurnPlanned = true;
            return AgentHost.ActiveAgentSources([vm], _ => null, _ => null, (_, _) => since, _ => false, watching, TimeSpan.FromSeconds(3))[0];
        }
        var stale = RunWith(DateTimeOffset.FromUnixTimeSeconds(100), seen);
        Assert.Equal(seen, stale.StartedAt); // the last turn's phase start is not this run's
        Assert.Equal("Working", stale.Phase); // nor is its phase
        var fresh = RunWith(seen.AddSeconds(-1), seen);
        Assert.Equal(seen.AddSeconds(-1), fresh.StartedAt); // this turn's phases give its real start
        Assert.Equal("Planning", fresh.Phase);
        // Already running when the host began watching: any earlier start may be this turn's.
        var early = RunWith(seen.AddSeconds(-1), watching);
        Assert.Equal(seen.AddSeconds(-1), early.StartedAt);
        // A turn whose card is over is the last one's, whenever it started.
        vm.TurnPhase!.End("Stopped before finishing.", seen);
        Assert.Equal(seen, AgentHost.ActiveAgentSources([vm], _ => null, _ => null, (_, _) => seen, _ => false, watching, TimeSpan.FromSeconds(3))[0].StartedAt);
    }

    [Fact]
    public void QueueTaskAndAutomationRunsAreRecognised()
    {
        var queued = new SessionVM("q", "Task", null) { Running = true };
        var automation = new SessionVM("a", "Nightly", null) { Running = true };
        var result = Sources([queued, automation], vm => vm.Id == "q" ? "Fix the build" : null, id => id == "a");
        Assert.Equal("Fix the build", result[0].QueueTaskTitle);
        Assert.False(result[0].IsAutomation);
        Assert.Null(result[1].QueueTaskTitle);
        Assert.True(result[1].IsAutomation);
        var agents = ActiveAgents.Collect(result);
        Assert.All(agents, a => Assert.Equal(ActiveAgentGroup.Unattended, a.Group));
        Assert.Equal(new ActiveAgentStop.Queue("q"), agents.Single(a => a.Id == "q").Stop);
        Assert.Equal("Automation", agents.Single(a => a.Id == "a").Detail);
    }

    [Fact]
    public void AChatWhoseTurnEndedStillShowsItsRunningSubagents()
    {
        var vm = new SessionVM("c", "Chat", null);
        vm.UpsertAgent(new AgentRunInfo("a1", "explore", "explore", false, DateTimeOffset.Now));
        vm.UpsertAgent(new AgentRunInfo("a2", "done", "explore", false, DateTimeOffset.Now) { Status = AgentRunStatus.Done });
        var result = Sources([vm]);
        var source = Assert.Single(result);
        Assert.False(source.Running);
        Assert.Equal(["a1"], source.Runs.Select(r => r.Id)); // only running runs are carried
    }

    [Fact]
    public void ARunningTurnIsListedWithItsModelAndGoesWhenDone() => Run(async host =>
    {
        Server.Reset((_, _) => new FakeReply.Slow(TimeSpan.FromMilliseconds(700), "Done."));
        var vm = Chat(host);
        Assert.Empty(host.ActiveAgentList());
        host.Send("hi", vm.Id);
        await WaitUntil("running", () => vm.Running);
        await WaitUntil("its model known", () => host.ActiveAgentList().SingleOrDefault()?.Model == "stub-model");
        var agent = Assert.Single(host.ActiveAgentList());
        Assert.Equal(vm.Id, agent.SessionId);
        Assert.Equal(ActiveAgentGroup.Code, agent.Group); // a chat with a project
        Assert.NotNull(agent.StartedAt);
        Assert.Equal(new ActiveAgentStop.Session(vm.Id), agent.Stop);
        await WaitUntil("finished", () => !vm.Running);
        Assert.Empty(host.ActiveAgentList());
    });

    [Fact]
    public void AnEarlierTurnsPhaseCardDoesNotSetTheActivityClock() => Run(async host =>
    {
        var vm = Chat(host);
        var old = new TurnPhaseState();
        old.BeginPlanning(TaskKind.OpenEnded, 1, DateTimeOffset.Now.AddHours(-1));
        old.End("Stopped before finishing.", DateTimeOffset.Now.AddMinutes(-59));
        vm.TurnPhase = old;
        // A run that begins no phases of its own (as /compact does).
        vm.Running = true;
        try
        {
            var work = host.CurrentWorkFor(vm);
            Assert.NotNull(work);
            Assert.True(work.StartedAt > DateTimeOffset.Now.AddSeconds(-5), $"started {work.StartedAt}");
            Assert.True(Assert.Single(host.ActiveAgentList()).StartedAt > DateTimeOffset.Now.AddSeconds(-5));
        }
        finally
        {
            vm.Running = false;
        }
        await Task.CompletedTask;
    });

    [Fact]
    public void StoppingARowStopsItTheWayItsOwnControlsWould() => Run(async host =>
    {
        Server.Reset((_, _) => new FakeReply.Slow(TimeSpan.FromSeconds(10), "late"));
        var vm = Chat(host);
        host.Send("long job", vm.Id);
        await WaitUntil("request in flight", () => Server.Seen.Count == 1);
        host.StopActiveAgent(Assert.Single(host.ActiveAgentList()));
        await WaitUntil("stopped", () => !vm.Running);

        var task = host.QueueAdd(vm.Id, "Queued work");
        host.StartQueue(vm.Id);
        await WaitUntil("task running", () => host.ActiveAgentList().SingleOrDefault()?.Stop is ActiveAgentStop.Queue);
        Assert.Equal("Queue task: Queued work", host.ActiveAgentList().Single().Detail);
        host.StopActiveAgent(host.ActiveAgentList().Single());
        await WaitUntil("list stopped", () => !vm.Running && !host.IsQueueRunning(vm.Id) && !host.IsQueueStopping(vm.Id));
        Assert.Equal(QueueTaskStatus.Queued, host.Queue.Find(task.Id)?.Status); // back in line
    });

    // MARK: Which mode opens a chat

    [Theory]
    [InlineData(WorkspaceMode.Chat, true, WorkspaceMode.Agent)]
    [InlineData(WorkspaceMode.Code, true, WorkspaceMode.Agent)]
    [InlineData(WorkspaceMode.Automations, false, WorkspaceMode.Chat)]
    [InlineData(WorkspaceMode.Agent, false, WorkspaceMode.Chat)]
    [InlineData(WorkspaceMode.Code, false, WorkspaceMode.Code)]
    [InlineData(WorkspaceMode.Chat, false, WorkspaceMode.Chat)]
    public void AChatOpensInTheModeThatListsIt(WorkspaceMode current, bool agentThread, WorkspaceMode opens) =>
        Assert.Equal(opens, AppModel.RevealMode(current, agentThread));

    // MARK: The remembered fold

    [Fact]
    public void TheListStartsFoldedAndRemembersItsFold()
    {
        var path = Path.Combine(Dir, "fold-settings.json");
        File.WriteAllText(path, """{"wizardCompleted":true}""");
        var config = new AppConfig(path);
        Assert.True(config.SidebarActiveAgentsCollapsed); // folded by default, and in a settings file from before it existed
        config.SidebarActiveAgentsCollapsed = false;
        config.SaveNow();
        Assert.False(new AppConfig(path).SidebarActiveAgentsCollapsed);
        Assert.Contains("sidebarActiveAgentsCollapsed", File.ReadAllText(path));
    }
}
