namespace Vision.Core.Tests;

/// <summary>vision:// links and what starts an agent from outside the window: the same cases as Vision for macOS
/// (AgentLaunchTests.swift), plus the Windows command line a link arrives on.</summary>
public sealed class VisionLinkTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "vision-links");
    private static readonly string Web = Path.Combine(Root, "web");
    private static readonly string Api = Path.Combine(Root, "Api");
    private static readonly IReadOnlyList<string> Recent = [Web, Api];

    private static VisionLinkCommand Parse(string link) => VisionLink.Parse(link, Recent);

    private static LaunchInputError Refused(string link) => Assert.Throws<LaunchInputException>(() => Parse(link)).Error;

    private static AgentLaunchRequest Started(string link) => Assert.IsType<VisionLinkCommand.StartAgent>(Parse(link)).Request;

    [Fact]
    public void AnAgentLinkStartsAnAgentWithItsPrompt()
    {
        var request = Started("vision://agent?prompt=fix%20the%20failing%20tests&project=web&mode=code");
        Assert.Equal("fix the failing tests", request.Prompt);
        Assert.Equal(Web, request.ProjectPath);
        Assert.Equal(AgentLaunchMode.Code, request.Mode);
        Assert.False(request.AsGoal);
        Assert.Equal("fix the failing tests", request.Text);
    }

    [Fact]
    public void GoalOneAndTheGoalCommandRunAGoal()
    {
        Assert.True(Started("vision://agent?prompt=ship%20it&goal=1").AsGoal);
        Assert.True(Started("vision://agent?prompt=ship%20it&goal=true").AsGoal);
        Assert.False(Started("vision://agent?prompt=ship%20it&goal=0").AsGoal);
        var goal = Started("vision://goal?text=ship%20it");
        Assert.True(goal.AsGoal);
        Assert.Equal("/goal ship it", goal.Text);
        // "/goal …" typed into the prompt means the same.
        Assert.True(Started("vision://agent?prompt=%2Fgoal%20ship%20it").AsGoal);
    }

    [Fact]
    public void TheOtherSpellingsWork()
    {
        Assert.Equal("hi", Started("vision:agent?q=hi").Prompt);
        Assert.Equal("hi", Started("VISION://New?Text=hi").Prompt);
        Assert.Equal("hi", Started("vision://start/?prompt=hi#ignored").Prompt);
        // The first value of a name wins; a plus stays a plus.
        Assert.Equal("c++", Started("vision://agent?prompt=c++&prompt=other").Prompt);
    }

    [Fact]
    public void ALinkWithoutAPromptOpensTheLauncherAndStartsNothing()
    {
        Assert.Equal(new VisionLinkCommand.OpenLauncher(null, null, false), Parse(VisionLink.NewAgent));
        Assert.Equal(new VisionLinkCommand.OpenLauncher(null, null, true), Parse(VisionLink.RunGoal));
        Assert.Equal(new VisionLinkCommand.OpenLauncher(Api, AgentLaunchMode.Chat, false), Parse("vision://agent?project=api&mode=chat&prompt=%20%20"));
    }

    [Fact]
    public void StatusStopAllAndOpen()
    {
        Assert.IsType<VisionLinkCommand.Status>(Parse("vision://status"));
        Assert.IsType<VisionLinkCommand.Status>(Parse("vision://agents"));
        Assert.IsType<VisionLinkCommand.StopAll>(Parse("vision://stop-all"));
        Assert.IsType<VisionLinkCommand.Open>(Parse("vision://"));
        Assert.IsType<VisionLinkCommand.Open>(Parse("vision://open"));
    }

    [Fact]
    public void UnknownCommandsAndOtherSchemesAreRefused()
    {
        Assert.Equal(LaunchInputError.UnknownCommand, Refused("vision://run?prompt=calc.exe"));
        Assert.Equal(LaunchInputError.UnknownCommand, Refused("vision://C:%5CWindows%5Csystem32%5Ccalc.exe"));
        Assert.Equal(LaunchInputError.UnknownCommand, Refused("vision://stop"));
        Assert.Equal(LaunchInputError.NotVisionLink, Refused("https://example.com/?prompt=hi"));
        Assert.Equal(LaunchInputError.NotVisionLink, Refused("visionary://agent?prompt=hi"));
    }

    [Fact]
    public void OnlyARecentProjectCanBeNamed()
    {
        Assert.Equal(Api, Started($"vision://agent?prompt=hi&project={Uri.EscapeDataString(Api)}").ProjectPath);
        Assert.Equal(Api, Started($"vision://agent?prompt=hi&project={Uri.EscapeDataString(Api + Path.DirectorySeparatorChar)}").ProjectPath);
        Assert.Equal(Api, Started("vision://agent?prompt=hi&project=API").ProjectPath);
        Assert.Equal(LaunchInputError.UnknownProject, Refused($"vision://agent?prompt=hi&project={Uri.EscapeDataString(Root)}"));
        Assert.Equal(LaunchInputError.UnknownProject, Refused("vision://agent?prompt=hi&project=elsewhere"));
        // A relative path names nothing, even one that ends in a recent project's name.
        Assert.Equal(LaunchInputError.UnknownProject, Refused($"vision://agent?prompt=hi&project={Uri.EscapeDataString(Path.Combine("..", "web"))}"));
        Assert.Equal(LaunchInputError.UnknownProject, Refused("vision://agent?project=elsewhere"));
    }

    [Fact]
    public void PromptsAreCheckedAndCleaned()
    {
        Assert.Equal(LaunchInputError.EmptyPrompt, Refused("vision://agent?prompt=%2Fgoal"));
        Assert.Equal(LaunchInputError.SlashCommand, Refused("vision://agent?prompt=%2Fclear"));
        Assert.Equal(LaunchInputError.UnknownMode, Refused("vision://agent?prompt=hi&mode=root"));
        var tooLong = new string('a', AgentLaunchRequest.MaxPromptLength + 1);
        Assert.Equal(LaunchInputError.PromptTooLong, Refused("vision://agent?prompt=" + tooLong));
        Assert.Equal(new string('a', AgentLaunchRequest.MaxPromptLength), Started("vision://agent?prompt=" + new string('a', AgentLaunchRequest.MaxPromptLength)).Prompt);
        Assert.Equal(LaunchInputError.LinkTooLong, Refused("vision://agent?prompt=" + new string('a', VisionLink.MaxLength)));
        // Control characters go, but not line breaks and tabs.
        Assert.Equal("line one\nline\ttwo", Started("vision://agent?prompt=%07line%20one%0D%0Aline%09two%00").Prompt);
    }

    [Fact]
    public void TheCommandLineGivesTheLinkAndNothingElse()
    {
        Assert.Equal("vision://agent?prompt=hi", VisionLink.FromArguments(["--link", "vision://agent?prompt=hi"]));
        // A quote that split the link doesn't let the rest become options.
        Assert.Equal("vision://agent?prompt=a --write-recovery-usb job.json", VisionLink.FromArguments(["--link", "vision://agent?prompt=a", "--write-recovery-usb", "job.json"]));
        Assert.Equal("vision://open", VisionLink.FromArguments(["vision://open"]));
        Assert.Equal("vision://agent?prompt=ab", VisionLink.FromArguments(["--link", "vision://agent?prompt=a\nb"]));
        Assert.Null(VisionLink.FromArguments(["C:\\src\\web"]));
        Assert.Null(VisionLink.FromArguments(["vision://open", "--background"]));
        Assert.Null(VisionLink.FromArguments([]));
        Assert.Equal("\"C:\\Program Files\\Vision\\Vision.exe\" --link \"%1\"", VisionLink.ProtocolCommand(@"C:\Program Files\Vision\Vision.exe"));
    }

    [Fact]
    public void BuiltLinksParseBack()
    {
        var link = VisionLink.Build("agent", ("prompt", "fix & ship: 100% done?"), ("project", "web"), ("mode", null), ("goal", "1"));
        Assert.Equal("vision://agent?prompt=fix%20%26%20ship%3A%20100%25%20done%3F&project=web&goal=1", link);
        var request = Started(link);
        Assert.Equal("fix & ship: 100% done?", request.Prompt);
        Assert.Equal(Web, request.ProjectPath);
        Assert.True(request.AsGoal);
    }
}
