namespace Vision.Core.Tests;

/// <summary>Where an agent started from outside the window runs, what the tray launcher sends, and what is said back.</summary>
public sealed class AgentLaunchTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "vision-launch");
    private static readonly string Web = Path.Combine(Root, "web");
    private static readonly string Open = Path.Combine(Root, "open");
    private static readonly string AgentFolder = Path.Combine(Root, "agent");

    private static AgentLaunchRequest Request(string? project = null, AgentLaunchMode? mode = null, bool goal = false) => new("fix it", project, mode, goal);

    [Fact]
    public void NoModeMeansCodeWhereThereIsAProject()
    {
        Assert.Equal(new AgentLaunchPlan(Web, AgentLaunchMode.Code, "fix it"), AgentLaunchPlan.Make(Request(Web), Open, AgentFolder));
        Assert.Equal(new AgentLaunchPlan(Open, AgentLaunchMode.Code, "fix it"), AgentLaunchPlan.Make(Request(), Open, AgentFolder));
        Assert.Equal(new AgentLaunchPlan(null, AgentLaunchMode.Chat, "fix it"), AgentLaunchPlan.Make(Request(), null, AgentFolder));
    }

    [Fact]
    public void EachModeRunsWhereItShould()
    {
        Assert.Equal(new AgentLaunchPlan(AgentFolder, AgentLaunchMode.Agent, "/goal fix it"), AgentLaunchPlan.Make(Request(Web, AgentLaunchMode.Agent, goal: true), Open, AgentFolder));
        // Code mode with nothing to work in is a chat without a project.
        Assert.Equal(new AgentLaunchPlan(null, AgentLaunchMode.Chat, "fix it"), AgentLaunchPlan.Make(Request(mode: AgentLaunchMode.Code), null, AgentFolder));
        // Chat mode never takes the open project: only one asked for.
        Assert.Equal(new AgentLaunchPlan(null, AgentLaunchMode.Chat, "fix it"), AgentLaunchPlan.Make(Request(mode: AgentLaunchMode.Chat), Open, AgentFolder));
        Assert.Equal(new AgentLaunchPlan(Web, AgentLaunchMode.Chat, "fix it"), AgentLaunchPlan.Make(Request(Web, AgentLaunchMode.Chat), Open, AgentFolder));
    }

    [Fact]
    public void TheConfirmationSaysWhereItRunsAndThatIsWhereItRuns()
    {
        var plan = AgentLaunchPlan.Make(Request(), Open, AgentFolder);
        Assert.Equal($"in open ({Open})", plan.Place);
        var pinned = Request().PinnedTo(plan);
        Assert.Equal(Open, pinned.ProjectPath);
        // The open project changes while the confirmation waits: the folder shown is still the one it runs in.
        Assert.Equal(plan, AgentLaunchPlan.Make(pinned, Web, AgentFolder));
        Assert.Equal("without a project", AgentLaunchPlan.Make(Request(), null, AgentFolder).Place);
        Assert.Equal("in an Agent thread (its own folder)", AgentLaunchPlan.Make(Request(mode: AgentLaunchMode.Agent), Open, AgentFolder).Place);
        Assert.Null(Request(mode: AgentLaunchMode.Chat).PinnedTo(AgentLaunchPlan.Make(Request(mode: AgentLaunchMode.Chat), Open, AgentFolder)).ProjectPath);
    }

    /// <summary>The kind of chat is pinned too, not only a code chat's folder: a confirmation that said "without a project"
    /// doesn't start a code chat in a project opened while it waited.</summary>
    [Fact]
    public void WhatTheConfirmationShowedStartsWhateverOpensMeanwhile()
    {
        foreach (var request in new[] { Request(), Request(mode: AgentLaunchMode.Code), Request(mode: AgentLaunchMode.Chat) })
        {
            var plan = AgentLaunchPlan.Make(request, null, AgentFolder);
            Assert.Equal(new AgentLaunchPlan(null, AgentLaunchMode.Chat, "fix it"), plan);
            Assert.Equal(plan, AgentLaunchPlan.Make(request.PinnedTo(plan), Open, AgentFolder));
        }
        var agent = AgentLaunchPlan.Make(Request(Web, AgentLaunchMode.Agent), Open, AgentFolder);
        var pinned = Request(Web, AgentLaunchMode.Agent).PinnedTo(agent);
        Assert.Equal(AgentLaunchMode.Agent, pinned.Mode);
        Assert.Null(pinned.ProjectPath);
        Assert.Equal(agent, AgentLaunchPlan.Make(pinned, Web, AgentFolder));
        var chatInWeb = AgentLaunchPlan.Make(Request(Web, AgentLaunchMode.Chat), Open, AgentFolder);
        Assert.Equal(chatInWeb, AgentLaunchPlan.Make(Request(Web, AgentLaunchMode.Chat).PinnedTo(chatInWeb), null, AgentFolder));
    }

    [Fact]
    public void TheConfirmationSaysHowLongTheTaskIs()
    {
        Assert.Equal("1 line, 6 characters", LaunchReplies.TaskSize("fix it"));
        Assert.Equal("3 lines, 5 characters", LaunchReplies.TaskSize("a\nb\nc"));
        // An emoji is one character.
        Assert.Equal("1 line, 1 character", LaunchReplies.TaskSize("👍"));
    }

    [Fact]
    public void TheLauncherOffersTheOpenProjectFirst()
    {
        Assert.Equal([Open, Web], LauncherChoices.Projects(Open, [Web, Open]));
        Assert.Equal([Web], LauncherChoices.Projects(null, [Web]));
    }

    [Fact]
    public void TheLauncherSendsAProjectOnlyWhereTheModeUsesOne()
    {
        IReadOnlyList<string> projects = [Web];
        Assert.Equal(new AgentLaunchRequest("fix it", Web, AgentLaunchMode.Code, false), LauncherChoices.Request(" fix it ", Web, AgentLaunchMode.Code, false, projects));
        Assert.Equal(new AgentLaunchRequest("fix it", null, AgentLaunchMode.Chat, true), LauncherChoices.Request("fix it", null, AgentLaunchMode.Code, true, projects));
        Assert.Equal(new AgentLaunchRequest("fix it", null, AgentLaunchMode.Agent, false), LauncherChoices.Request("fix it", Web, AgentLaunchMode.Agent, false, projects));
        Assert.Throws<LaunchInputException>(() => LauncherChoices.Request("   ", Web, AgentLaunchMode.Code, false, projects));
    }

    [Fact]
    public void RepliesSayWhatHappened()
    {
        Assert.Equal("Started ‘fix it’ on web.", LaunchReplies.Started(Request(), "web"));
        Assert.Equal("Started the goal ‘fix it’.", LaunchReplies.Started(Request(goal: true), null));
        Assert.Equal("Stopped all 3 agents.", LaunchReplies.Stopped(3));
        Assert.Equal("Nothing was working in Vision.", LaunchReplies.Stopped(0));
        Assert.Equal("Stop the agent that is working in Vision, the task lists included? Work in progress is lost.", LaunchReplies.StopQuestion(1));
        Assert.Equal("fix the failing tests in the web…", AgentLaunchRequest.Shorten("fix the failing tests in the web project\nand more", 33));
    }

    [Fact]
    public void WhatIsWorkingNamesEachChatOnce()
    {
        Assert.Equal("Nothing is working in Vision right now.", LaunchReplies.Active([]));
        Assert.Equal("Vision", LaunchReplies.Tooltip([]));
        List<ActivityItem> items =
        [
            new("main-1", ActivityKind.MainAgent, "1", "Fix tests", "Main agent") { Status = "Planning" },
            new("agent-1-a", ActivityKind.Subagent, "1", "Fix tests", "Explore (explore)"),
            new("list-2", ActivityKind.QueueRunner, "2", "Docs", "Task list"),
            new("tasks-3", ActivityKind.ChatTasks, "3", "Later", "2 tasks up next") { Running = false },
        ];
        Assert.Equal("2 agents are working: ‘Fix tests’ (Planning), ‘Docs’.", LaunchReplies.Active(items));
        Assert.Equal("Vision — 2 agents working", LaunchReplies.Tooltip(items));
        Assert.Equal("2 agents are working: ‘Fix tests’ (Planning), and 1 more.", LaunchReplies.Active(items, limit: 1));
    }
}
