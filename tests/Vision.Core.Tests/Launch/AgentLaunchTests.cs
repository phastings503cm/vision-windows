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
        Assert.Equal("Started ‘fix it’ on web in Vision.", LaunchReplies.Started(Request(), "web"));
        Assert.Equal("Started the goal ‘fix it’ in Vision.", LaunchReplies.Started(Request(goal: true), null));
        Assert.Equal("Stopped all 3 agents.", LaunchReplies.Stopped(3));
        Assert.Equal("Stopped the agent that was working.", LaunchReplies.Stopped(1));
        Assert.Equal("Nothing was working in Vision.", LaunchReplies.Stopped(0));
        Assert.Equal("fix the failing tests in the web…", AgentLaunchRequest.Shorten("fix the failing tests in the web project\nand more", 33));
        // Vision for macOS's cases: a long line is cut with an ellipsis, and only the first line counts.
        Assert.Equal("word word w…", AgentLaunchRequest.Shorten(string.Concat(Enumerable.Repeat("word ", 20)), 12));
        Assert.Equal("first line", AgentLaunchRequest.Shorten("first line\nsecond"));
    }

    /// <summary>Characters as they are seen, as the Mac counts them: an emoji (two UTF-16 units) or a letter with a combining
    /// accent is one, and a cut never leaves half of one in a balloon or on the launcher's result line.</summary>
    [Fact]
    public void ShorteningCountsCharactersAsTheyAreSeen()
    {
        Assert.Equal("👍👍👍👍", AgentLaunchRequest.Shorten("👍👍👍👍", 4));
        Assert.Equal("👍👍👍…", AgentLaunchRequest.Shorten("👍👍👍👍👍", 4));
        Assert.Equal("e\u0301e\u0301…", AgentLaunchRequest.Shorten("e\u0301e\u0301e\u0301e\u0301", 3));
    }

    /// <summary>Stop All from outside the window asks first, saying how much stops (Vision for macOS's StopAllAgentsIntent).</summary>
    [Fact]
    public void StopAllSaysWhatItStops()
    {
        Assert.Equal("Stop the agent that is working in Vision, the task lists included? Work in progress is lost.", LaunchReplies.StopQuestion(1));
        Assert.Equal("Stop all 3 agents in Vision, the task lists included? Work in progress is lost.", LaunchReplies.StopQuestion(3));
        // Nothing listed, but a task list or a background agent still going.
        Assert.Contains("everything that is working", LaunchReplies.StopQuestion(0));
    }

    [Fact]
    public void WhatIsWorkingNamesEachAgent()
    {
        Assert.Equal("Nothing is working in Vision right now.", LaunchReplies.Active([]));
        List<ActiveAgent> agents =
        [
            new("1", ActiveAgentGroup.Chats, "Fix tests", "1") { Phase = "Execution" },
            new("2", ActiveAgentGroup.Code, "Docs", "2") { Phase = "Waiting for your permission", NeedsAttention = true },
            new("3", ActiveAgentGroup.Code, "Lint", "3"),
        ];
        Assert.Equal("3 agents are working: ‘Fix tests’ (Execution), ‘Docs’ (waiting for you), and 1 more.", LaunchReplies.Active(agents, limit: 2));
        Assert.Equal("3 agents are working: ‘Fix tests’ (Execution), ‘Docs’ (waiting for you), ‘Lint’.", LaunchReplies.Active(agents));
        Assert.Equal("1 agent is working: ‘Lint’.", LaunchReplies.Active([agents[2]]));
        // A long title is shortened to 40 characters.
        Assert.Equal($"1 agent is working: ‘{new string('a', 39)}…’.", LaunchReplies.Active([new ActiveAgent("4", ActiveAgentGroup.Chats, new string('a', 60), "4")]));
    }

    [Fact]
    public void TheTrayTooltipSaysWhatWorksAndWhatNeedsYou()
    {
        Assert.Equal("Vision", LaunchReplies.Tooltip(0));
        Assert.Equal("Vision — 1 agent working", LaunchReplies.Tooltip(1));
        Assert.Equal("Vision — 2 agents working · 1 needs you", LaunchReplies.Tooltip(2, 1));
        Assert.Equal("Vision — 3 need you", LaunchReplies.Tooltip(0, 3));
    }

    // MARK: Vision for macOS's AgentLaunchTests cases not covered above

    [Fact]
    public void LooseModeNames()
    {
        Assert.Equal(AgentLaunchMode.Code, AgentLaunchModes.Parse(" Coding "));
        Assert.Equal(AgentLaunchMode.Chat, AgentLaunchModes.Parse("conversation"));
        Assert.Equal(AgentLaunchMode.Agent, AgentLaunchModes.Parse("thread"));
        Assert.Equal(AgentLaunchMode.Code, AgentLaunchModes.Parse("project"));
        Assert.Null(AgentLaunchModes.Parse("automations"));
        Assert.Null(AgentLaunchModes.Parse(null));
    }

    [Fact]
    public void ProjectsMatchByPathOrFolderNameOnly()
    {
        IReadOnlyList<string> recent = [Web, Open];
        Assert.Equal(Web, AgentLaunchRequest.MatchProject("WEB", recent));
        // A path that goes up and back down is the same folder.
        Assert.Equal(Web, AgentLaunchRequest.MatchProject(Path.Combine(Root, "..", Path.GetFileName(Root), "web"), recent));
        // The folder they are in is not one of them, and nothing names nothing.
        Assert.Null(AgentLaunchRequest.MatchProject(Path.GetFileName(Root), recent));
        Assert.Null(AgentLaunchRequest.MatchProject(Root, recent));
        Assert.Null(AgentLaunchRequest.MatchProject("  ", recent));
        // ~ is the user's own folder.
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var proj = Path.Combine(home, "proj");
        Assert.Equal(proj, AgentLaunchRequest.MatchProject($"~{Path.DirectorySeparatorChar}proj", [proj]));
    }

    [Fact]
    public void PromptsAreCleanedOfControlCharacters()
    {
        var request = AgentLaunchRequest.Validated("  line one\u0007\nline\ttwo\u001B  ", null, null, false, []);
        Assert.Equal("line one\nline\ttwo", request.Prompt);
        Assert.False(request.AsGoal);
        // "/goal" on its own line, then the task.
        var goal = AgentLaunchRequest.Validated("/goal\nship it", null, null, false, []);
        Assert.Equal("ship it", goal.Prompt);
        Assert.True(goal.AsGoal);
    }

    [Fact]
    public void TheLauncherStartsWhereTheWindowIs()
    {
        // A worktree that isn't in the recents comes first, and the open project moves to the top.
        Assert.Equal(["/wt", "/a"], LauncherChoices.Projects("/wt", ["/a"]));
        Assert.Equal(["/b", "/a", "/c"], LauncherChoices.Projects("/b", ["/a", "/b", "/c"]));
        // An Agent thread never takes the project; Code with "No project" is a chat without one.
        IReadOnlyList<string> projects = [Web];
        Assert.Equal(new AgentLaunchRequest("x", null, AgentLaunchMode.Agent, true), LauncherChoices.Request("x", Web, AgentLaunchMode.Agent, true, projects));
        Assert.Equal(new AgentLaunchRequest("x", Web, AgentLaunchMode.Code, false), LauncherChoices.Request("x", Web, AgentLaunchMode.Code, false, projects));
    }
}
