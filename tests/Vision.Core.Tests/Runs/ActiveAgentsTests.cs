namespace Vision.Core.Tests;

/// <summary>The sidebar's Active Agents list: which chats and runs it lists, under which heading, in what order, and how each
/// is stopped (Vision for macOS's ActiveAgentsTests).</summary>
public sealed class ActiveAgentsTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1_000_000);

    private static AgentRunInfo Run(string id, string description, bool background = false, AgentRunStatus status = AgentRunStatus.Running,
                                    string? server = null, double offset = 0) =>
        new(id, description, "explore", background, T0.AddSeconds(offset)) { Server = server, Status = status, Activity = "grep: TODO" };

    private static BackgroundAgentJob Job(string id, string description, BackgroundAgentStatus status = BackgroundAgentStatus.Running) =>
        new(id, description, T0) { Status = status };

    [Fact]
    public void IdleChatsListNothing()
    {
        var sources = new[]
        {
            new ActiveAgentSource("a", "Idle"),
            new ActiveAgentSource("b", "Finished subagents")
            {
                Runs = [Run("a1", "done", status: AgentRunStatus.Done)],
                BackgroundJobs = [Job("bg-1", "x", BackgroundAgentStatus.Done)],
            },
        };
        Assert.Empty(ActiveAgents.Collect(sources));
    }

    [Fact]
    public void RunningChatsGoUnderTheirModeAndCarryWhatTheyKnow()
    {
        var sources = new[]
        {
            new ActiveAgentSource("c", "Code chat") { Place = ActiveAgentPlace.Code, Running = true, StartedAt = T0, Phase = "Execution", Model = "glm-4.6" },
            new ActiveAgentSource("p", "Plain chat") { Place = ActiveAgentPlace.Chat, Running = true, StartedAt = T0 },
            new ActiveAgentSource("t", "Agent") { Place = ActiveAgentPlace.AgentThread, Running = true, WaitingForPermission = true },
        };
        var agents = ActiveAgents.Collect(sources);
        Assert.Equal([ActiveAgentGroup.Chats, ActiveAgentGroup.Code, ActiveAgentGroup.AgentThreads], agents.Select(a => a.Group));
        var code = agents[1];
        Assert.Equal("Code chat", code.Title);
        Assert.Equal("glm-4.6", code.Model);
        Assert.Equal("Execution", code.Phase);
        Assert.Equal(T0, code.StartedAt);
        Assert.Equal("c", code.SessionId);
        Assert.Equal(new ActiveAgentStop.Session("c"), code.Stop);
        Assert.True(agents[2].NeedsAttention);
    }

    [Fact]
    public void QueueTasksAndAutomationsAreUnattendedAndStopTheirOwnWay()
    {
        var sources = new[]
        {
            new ActiveAgentSource("q", "Fix the build") { Running = true, QueueTaskTitle = "Fix the build" },
            new ActiveAgentSource("q2", "Chat") { Place = ActiveAgentPlace.Code, Running = true, QueueTaskTitle = "Write docs" },
            new ActiveAgentSource("z", "Nightly") { Running = true, IsAutomation = true },
        };
        var agents = ActiveAgents.Collect(sources);
        Assert.Equal([ActiveAgentGroup.Unattended, ActiveAgentGroup.Unattended, ActiveAgentGroup.Unattended], agents.Select(a => a.Group));
        Assert.Equal(new ActiveAgentStop.Queue("q"), agents[0].Stop);
        Assert.Equal("Queue task", agents[0].Detail);
        Assert.Equal("Queue task: Write docs", agents[1].Detail);
        Assert.Equal(new ActiveAgentStop.Session("z"), agents[2].Stop);
        Assert.Equal("Automation", agents[2].Detail);
    }

    [Fact]
    public void SubagentsAreListedEvenAfterTheirChatsTurnEnds()
    {
        var source = new ActiveAgentSource("c", "Audit")
        {
            Running = false,
            Runs = [Run("a1", "audit the tests", server: "Spark 2"), Run("a2", "old", status: AgentRunStatus.Done)],
        };
        var agents = ActiveAgents.Collect([source]);
        var agent = Assert.Single(agents);
        Assert.Equal(ActiveAgentGroup.Subagents, agent.Group);
        Assert.Equal("c/a1", agent.Id);
        Assert.Equal("audit the tests", agent.Title);
        Assert.Equal("Spark 2", agent.Model);
        Assert.Equal("grep: TODO", agent.Phase);
        Assert.Equal("c", agent.SessionId); // a subagent opens the chat that started it
        Assert.Null(agent.Stop); // a foreground subagent stops with its chat's turn
        Assert.Equal("explore · from “Audit”", agent.Detail);
    }

    /// <summary>A background subagent is in the subagent list and the background pool both: listed once, with the pool's stop.</summary>
    [Fact]
    public void BackgroundRunsAreMatchedToTheirPoolJobOnce()
    {
        var source = new ActiveAgentSource("c", "Chat")
        {
            Running = true,
            Runs = [Run("a1", "same", background: true), Run("a2", "same", background: true)],
            BackgroundJobs = [Job("bg-1", "same"), Job("bg-2", "same"), Job("bg-3", "only in the pool"), Job("bg-4", "finished", BackgroundAgentStatus.Done)],
        };
        var agents = ActiveAgents.Collect([source]);
        Assert.Equal(4, agents.Count); // the chat, two matched runs, and the pool-only job
        var subagents = agents.Where(a => a.Group == ActiveAgentGroup.Subagents).ToList();
        Assert.Equal(
            new ActiveAgentStop?[] { new ActiveAgentStop.BackgroundJob("c", "bg-1"), new ActiveAgentStop.BackgroundJob("c", "bg-2"), new ActiveAgentStop.BackgroundJob("c", "bg-3") },
            subagents.Select(a => a.Stop).ToArray());
        Assert.Equal("only in the pool", subagents[^1].Title);
        Assert.Equal("Background agent · from “Chat”", subagents[^1].Detail);
        Assert.Equal("Working", subagents[^1].Phase);
        Assert.Equal("explore, in the background · from “Chat”", subagents[0].Detail);
        Assert.Equal(agents.Count, agents.Select(a => a.Id).Distinct().Count()); // ids are unique
    }

    [Fact]
    public void WithinAGroupTheLongestRunningComesFirst()
    {
        var sources = new[]
        {
            new ActiveAgentSource("new", "New") { Running = true, StartedAt = T0.AddSeconds(60) },
            new ActiveAgentSource("unknown", "Unknown") { Running = true },
            new ActiveAgentSource("old", "Old") { Running = true, StartedAt = T0 },
        };
        Assert.Equal(["old", "new", "unknown"], ActiveAgents.Collect(sources).Select(a => a.Id));
    }

    [Fact]
    public void GroupedKeepsGroupOrderAndSkipsEmptyGroups()
    {
        var sources = new[]
        {
            new ActiveAgentSource("s", "S") { Running = false, Runs = [Run("a1", "x")] },
            new ActiveAgentSource("c", "C") { Place = ActiveAgentPlace.Code, Running = true },
            new ActiveAgentSource("p", "P") { Running = true },
        };
        var sections = ActiveAgents.Grouped(ActiveAgents.Collect(sources));
        Assert.Equal([ActiveAgentGroup.Chats, ActiveAgentGroup.Code, ActiveAgentGroup.Subagents], sections.Select(s => s.Group));
        Assert.Equal([1, 1, 1], sections.Select(s => s.Agents.Count));
        Assert.Equal(["Chats", "Code Agents", "Agent Threads", "Queue & Automations", "Subagents & Background"],
            ActiveAgentGroups.All.Select(g => g.Label()));
    }

    [Fact]
    public void PhaseSaysTheMostTellingThing()
    {
        Assert.Equal("Working", ActiveAgents.Phase());
        Assert.Equal("Waiting for your permission", ActiveAgents.Phase(waitingForPermission: true, stopping: true));
        Assert.Equal("Stopping…", ActiveAgents.Phase(stopping: true, retryAttempt: 2));
        Assert.Equal("Retrying (attempt 2)", ActiveAgents.Phase(retryAttempt: 2, activity: "Compacting"));
        Assert.Equal("Compacting conversation…", ActiveAgents.Phase(activity: "Compacting conversation…", runningTool: "bash"));
        Assert.Equal("Running bash", ActiveAgents.Phase(activity: "  ", runningTool: "bash"));
        Assert.Equal("Goal round 3 · Execution · Running edit_file",
            ActiveAgents.Phase(goalRound: 3, turnPhase: TurnPhase.Execution, runningTool: "edit_file"));
        Assert.Equal("Thinking", ActiveAgents.Phase(turnPhase: TurnPhase.Results, thinking: true));
    }

    [Fact]
    public void AnUnchangedListComparesEqual()
    {
        ActiveAgentSource Source() => new("c", "Chat") { Running = true, StartedAt = T0, Phase = "Planning", Model = "m" };
        Assert.Equal(ActiveAgents.Collect([Source()]), ActiveAgents.Collect([Source()]));
        Assert.NotEqual(ActiveAgents.Collect([Source()]), ActiveAgents.Collect([Source() with { Phase = "Execution" }]));
    }

    [Fact]
    public void AnInterruptedTurnSaysWhereItWasCutOff()
    {
        Assert.Equal("Interrupted: the app quit or crashed while this chat was working, so its last reply may be incomplete. " +
                     "Send “continue” to pick it back up.", InterruptedTurn.Notice(taskResumes: false, steerRestored: false));
        var resumes = InterruptedTurn.Notice(taskResumes: true, steerRestored: true);
        Assert.StartsWith(InterruptedTurn.Prefix, resumes);
        Assert.Contains("Its task is back in line and this chat's task list picks it up by itself.", resumes);
        Assert.DoesNotContain("continue", resumes);
        Assert.EndsWith("What you sent into the turn that the agent hadn't read yet is back in the box.", resumes);
    }
}
