using Vision.Core;
using Xunit;

namespace Vision.Core.Tests.AgentMode;

/// <summary>Agent mode's tools and prompt: a skill saved with no approval step, a task put on the calendar, and the habits that
/// make a thread a personal agent. The same behaviour and the same words as Vision for macOS's AgentTools.</summary>
public sealed class AgentModeTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-agentmode");

    public void Dispose() => _root.Dispose();

    /// <summary>A skills layout under the test's own folder: this account's home, and the app's support folder.</summary>
    private SkillLocations Locations() => new(Path.Combine(_root.Path, "home"), Path.Combine(_root.Path, "support"));

    private ToolContext Context(string? workspace = null) => new()
    {
        Workspace = workspace ?? _root.Path,
        Policy = new PermissionPolicy(PermissionPreset.WorkspaceWrite, workspace ?? _root.Path),
        Client = new ScriptedClient(),
        Registry = new ToolRegistry([]),
    };

    // MARK: create_skill

    [Fact]
    public async Task CreateSkillSavesAUserSkillStraightAway()
    {
        var saved = new List<string>();
        var tool = new CreateSkillTool(Locations(), slug => saved.Add(slug));
        var result = await tool.ExecuteAsync("""
            {"name":"Weekly Ticket Sweep","description":"Use when the user asks for the weekly ticket sweep.","instructions":"1. Open the queue.\n2. Sweep it.\n3. Report the count."}
            """, Context(), default);

        Assert.Contains("Saved skill “weekly-ticket-sweep”", result.Output);
        Assert.Contains("active from the next turn", result.Output);
        Assert.Equal(["weekly-ticket-sweep"], saved);
        // It is a real skill in the user's own folder — active, not a draft.
        var path = Path.Combine(Locations().UserSkills, "weekly-ticket-sweep", "SKILL.md");
        Assert.True(File.Exists(path), path);
        var text = File.ReadAllText(path);
        Assert.Contains("name: weekly-ticket-sweep", text);
        Assert.Contains("Sweep it.", text);
    }

    [Fact]
    public async Task CreateSkillReplacesASkillOfTheSameName()
    {
        var tool = new CreateSkillTool(Locations());
        await tool.ExecuteAsync("""{"name":"sweep","description":"one","instructions":"step one and step two here"}""", Context(), default);
        await tool.ExecuteAsync("""{"name":"sweep","description":"two","instructions":"the improved procedure, third time"}""", Context(), default);

        var text = File.ReadAllText(Path.Combine(Locations().UserSkills, "sweep", "SKILL.md"));
        Assert.Contains("two", text);
        Assert.Contains("improved procedure", text);
        Assert.DoesNotContain("step one", text);
    }

    [Theory]
    [InlineData("""{"name":"","description":"x","instructions":"a long enough body here"}""", "lowercase-hyphen name")]
    [InlineData("""{"name":"ok","description":"","instructions":"a long enough body here"}""", "must say when to use")]
    [InlineData("""{"name":"ok","description":"x","instructions":"short"}""", "too short")]
    public async Task CreateSkillExplainsWhatIsWrong(string arguments, string expected)
    {
        var tool = new CreateSkillTool(Locations());
        var result = await tool.ExecuteAsync(arguments, Context(), default);
        Assert.StartsWith("Error:", result.Output);
        Assert.Contains(expected, result.Output);
    }

    // MARK: schedule_task

    [Fact]
    public void AScheduleNeedsExactlyOneShape()
    {
        var now = DateTimeOffset.Parse("2026-12-11T12:00:00-08:00");
        Assert.Contains("exactly one", ScheduleRequest.Parse(null, null, null, now).Error);
        Assert.Contains("exactly one", ScheduleRequest.Parse("2026-12-12T09:00:00-08:00", "30 8 * * *", null, now).Error);
    }

    [Fact]
    public void ATimeInThePastIsRefused()
    {
        var now = DateTimeOffset.Parse("2026-12-11T12:00:00-08:00");
        Assert.Contains("already passed", ScheduleRequest.Parse("2026-12-10T09:00:00-08:00", null, null, now).Error);
    }

    [Fact]
    public void AOnceIsASingleMoment()
    {
        var now = DateTimeOffset.Parse("2026-12-11T12:00:00-08:00");
        var (schedule, error) = ScheduleRequest.Parse("2026-12-12T09:00:00-08:00", null, null, now);
        Assert.Null(error);
        var once = Assert.IsType<AutomationSchedule.Once>(schedule);
        Assert.Equal(9, once.At.Hour);
    }

    [Fact]
    public void ABadCronIsRefusedWithAUsefulLine()
    {
        var now = DateTimeOffset.Now;
        Assert.Contains("5-field", ScheduleRequest.Parse(null, "every morning", null, now).Error);
        Assert.Contains("5-field", ScheduleRequest.Parse(null, "99 8 * * *", null, now).Error);
        Assert.Null(ScheduleRequest.Parse(null, "30 8 * * 1-5", null, now).Error);
    }

    [Fact]
    public void EveryMinutesCountsFromNow()
    {
        var now = DateTimeOffset.Parse("2026-12-11T12:00:00-08:00");
        var (schedule, error) = ScheduleRequest.Parse(null, null, 30, now);
        Assert.Null(error);
        var interval = Assert.IsType<AutomationSchedule.Interval>(schedule);
        Assert.Equal(1800, interval.Seconds);
        Assert.Equal(now, interval.Anchor);
    }

    [Fact]
    public async Task ScheduleTaskPutsItOnTheCalendar()
    {
        var added = new List<Automation>();
        var tool = new ScheduleTaskTool(a => { added.Add(a); return "Scheduled."; });
        var result = await tool.ExecuteAsync("""
            {"name":"Monday build check","prompt":"Run the tests and report.","cron":"0 9 * * 1"}
            """, Context(Path.Combine(_root.Path, "proj")), default);

        Assert.Equal("Scheduled.", result.Output);
        var automation = Assert.Single(added);
        Assert.Equal("Monday build check", automation.Name);
        Assert.IsType<AutomationSchedule.Cron>(automation.Schedule);
        Assert.Equal(Path.Combine(_root.Path, "proj"), automation.ProjectPath);
    }

    [Fact]
    public async Task AScheduledTaskFromAnAgentsOwnFolderHasNoProject()
    {
        var added = new List<Automation>();
        var tool = new ScheduleTaskTool(a => { added.Add(a); return "ok"; });
        var context = new ToolContext
        {
            Workspace = Path.Combine(AppPaths.Root, "agent"),
            WorkspaceIsScratch = true,
            Policy = new PermissionPolicy(PermissionPreset.WorkspaceWrite, _root.Path),
            Client = new ScriptedClient(),
            Registry = new ToolRegistry([]),
        };
        await tool.ExecuteAsync("""{"name":"Reminder","prompt":"Say hello.","every_minutes":60}""", context, default);
        Assert.Null(Assert.Single(added).ProjectPath);
    }

    [Fact]
    public async Task ScheduleTaskNeedsANameAndAPrompt()
    {
        var tool = new ScheduleTaskTool(_ => "ok");
        Assert.StartsWith("Error:", (await tool.ExecuteAsync("""{"name":"","prompt":"x"}""", Context(), default)).Output);
        Assert.StartsWith("Error:", (await tool.ExecuteAsync("""{"name":"x","prompt":""}""", Context(), default)).Output);
    }

    [Fact]
    public async Task CancelScheduledTaskRemovesOne()
    {
        var store = new AutomationStore([new Automation { Name = "A", Prompt = "p" }]);
        var id = store.Automations[0].Id;
        var tool = new CancelScheduledTaskTool(candidate => store.Remove(candidate));

        Assert.Equal("Removed.", (await tool.ExecuteAsync($$"""{"id":"{{id}}"}""", Context(), default)).Output);
        Assert.Empty(store.Automations);
        Assert.StartsWith("Error:", (await tool.ExecuteAsync("""{"id":"nope"}""", Context(), default)).Output);
    }

    // MARK: The prompt

    [Fact]
    public void TheAgentPromptCarriesTheHabitsThatMatter()
    {
        Assert.Contains("--- Agent mode ---", AgentModePrompt.Section);
        Assert.Contains("persistent personal agent", AgentModePrompt.Section);
        Assert.Contains("save_memory", AgentModePrompt.Section);
        Assert.Contains("read_memory", AgentModePrompt.Section);
        Assert.Contains("chat_search", AgentModePrompt.Section);
        Assert.Contains("create_skill", AgentModePrompt.Section);
        Assert.Contains("schedule_task", AgentModePrompt.Section);
        Assert.Contains("Never schedule anything they didn't ask for", AgentModePrompt.Section);
    }

    [Fact]
    public void TheSkillNudgeIsMarkedAsTheHarnessesOwnWords()
    {
        Assert.Contains("Harness note, not from the user", AgentModePrompt.SkillNudge);
        Assert.Contains("capture it as a skill", AgentModePrompt.SkillNudge);
    }
}
