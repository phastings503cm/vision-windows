using Vision.Core;
using Xunit;

namespace Vision.Core.Tests.Automations;

/// <summary>The schedule engine: strict-enough cron, the next fire time, the store's bookkeeping, OpenClaw's jobs.json both
/// ways, and the scheduler's reference rule. The same cases as Vision for macOS's AutomationTests.</summary>
public sealed class AutomationTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-automations");

    public void Dispose() => _root.Dispose();

    private static DateTimeOffset At(int year, int month, int day, int hour, int minute) =>
        new(year, month, day, hour, minute, 0, TimeSpan.Zero);

    // MARK: Cron

    [Theory]
    [InlineData("30 8 * * 1-5", true)]
    [InlineData("*/15 * * * *", true)]
    [InlineData("0 4 1,15 * *", true)]
    [InlineData("5 0 * 8 *", true)]
    [InlineData("60 8 * * *", false)]   // minute 60 doesn't exist
    [InlineData("0 24 * * *", false)]   // hour 24 doesn't exist
    [InlineData("0 8 * *", false)]      // four fields
    [InlineData("nope", false)]
    public void TheParserKnowsWhatItTakes(string expr, bool valid) => Assert.Equal(valid, CronParser.IsValid(expr));

    [Fact]
    public void TheNextWeekdayMorningIsFound()
    {
        // Friday 2026-01-09 07:00 UTC → the same morning at 08:30.
        var next = CronParser.Next(At(2026, 1, 9, 7, 0), "30 8 * * 1-5", "UTC");
        Assert.Equal(At(2026, 1, 9, 8, 30), next);
    }

    [Fact]
    public void TheWeekendIsSkipped()
    {
        // Friday 2026-01-09 09:00 UTC (after the fire time) → Monday 2026-01-12 08:30.
        var next = CronParser.Next(At(2026, 1, 9, 9, 0), "30 8 * * 1-5", "UTC");
        Assert.Equal(At(2026, 1, 12, 8, 30), next);
    }

    [Fact]
    public void TheNextTimeIsStrictlyAfter()
    {
        var next = CronParser.Next(At(2026, 1, 9, 8, 30), "30 8 * * *", "UTC");
        Assert.Equal(At(2026, 1, 10, 8, 30), next);
    }

    [Fact]
    public void EveryFifteenMinutesStepsFromTheNextSlot()
    {
        var next = CronParser.Next(At(2026, 1, 9, 8, 31), "*/15 * * * *", "UTC");
        Assert.Equal(At(2026, 1, 9, 8, 45), next);
    }

    [Fact]
    public void ASparseMonthIsJumpedTo()
    {
        // January → 5 August at 00:00.
        var next = CronParser.Next(At(2026, 1, 20, 12, 0), "0 0 5 8 *", "UTC");
        Assert.Equal(At(2026, 8, 5, 0, 0), next);
    }

    [Fact]
    public void ANeverMatchingExpressionSaysSo()
    {
        // 30 February: nothing in four years.
        Assert.Null(CronParser.Next(At(2026, 1, 1, 0, 0), "0 0 30 2 *", "UTC"));
    }

    [Fact]
    public void TheDayOfMonthAndDayOfWeekAreOredWhenBothAreRestricted()
    {
        // "the 1st or every Monday": from Wed 2026-01-07 the next Monday is the 12th.
        var next = CronParser.Next(At(2026, 1, 7, 0, 0), "0 0 1 * 1", "UTC");
        Assert.Equal(At(2026, 1, 12, 0, 0), next);
    }

    [Fact]
    public void TheDescriptionsReadLikeSentences()
    {
        Assert.Equal("Every minute", CronParser.Describe("* * * * *"));
        Assert.Equal("every day at 08:30", CronParser.Describe("30 8 * * *"));
        Assert.Equal("on Mon, Tue, Wed, Thu, Fri at 08:30", CronParser.Describe("30 8 * * 1-5"));
        Assert.Equal("Hourly at minute 0", CronParser.Describe("0 * * * *"));
        Assert.Equal("on day 1,15 at 04:00", CronParser.Describe("0 4 1,15 * *"));
    }

    // MARK: Next-run

    [Fact]
    public void AnIntervalCountsFromItsAnchor()
    {
        var anchor = At(2026, 1, 1, 0, 0);
        var schedule = new AutomationSchedule.Interval(900, anchor);
        Assert.Equal(At(2026, 1, 1, 0, 15), AutomationNext.Next(schedule, At(2026, 1, 1, 0, 1)));
    }

    [Fact]
    public void AnIntervalWithoutAnAnchorCountsFromNow()
    {
        var now = At(2026, 1, 1, 0, 0);
        var next = AutomationNext.Next(new AutomationSchedule.Interval(60, null), now);
        Assert.Equal(now.AddMinutes(1), next);
    }

    [Fact]
    public void AOnceInThePastNeverFiresAgain()
    {
        var once = new AutomationSchedule.Once(At(2026, 1, 1, 0, 0));
        Assert.Null(AutomationNext.Next(once, At(2026, 1, 2, 0, 0)));
        Assert.Equal(At(2026, 1, 1, 0, 0), AutomationNext.Next(once, At(2025, 12, 31, 0, 0)));
    }

    [Fact]
    public void AOnceScheduleReadsAsItsDate()
    {
        var label = new AutomationSchedule.Once(At(2026, 3, 4, 5, 6)).Label;
        Assert.StartsWith("Once —", label);
    }

    // MARK: The file

    [Fact]
    public void TheStoreRoundTripsThroughItsFile()
    {
        var store = new AutomationStore([
            new Automation { Name = "Ticket sync", Prompt = "Sync the tickets.", Schedule = new AutomationSchedule.Cron("30 8 * * 1-5", "UTC"), ProjectPath = @"C:\work" },
            new Automation { Name = "Check", Prompt = "Check it.", Schedule = new AutomationSchedule.Interval(1800, null) },
        ]);
        var path = Path.Combine(_root.Path, "automations.json");
        AutomationFile.Save(store, path);

        var loaded = AutomationFile.Load(path)!;
        Assert.Equal(2, loaded.Automations.Count);
        var sync = loaded.Automations.First(a => a.Name == "Ticket sync");
        Assert.Equal("Sync the tickets.", sync.Prompt);
        Assert.Equal(@"C:\work", sync.ProjectPath);
        var cron = Assert.IsType<AutomationSchedule.Cron>(sync.Schedule);
        Assert.Equal(("30 8 * * 1-5", "UTC"), (cron.Expr, cron.TimeZone));
        Assert.IsType<AutomationSchedule.Interval>(loaded.Automations.First(a => a.Name == "Check").Schedule);
    }

    [Fact]
    public void AFileThatIsNotThereIsNoStore()
    {
        Assert.Null(AutomationFile.Load(Path.Combine(_root.Path, "nope.json")));
    }

    [Fact]
    public void OneBadRecordDoesNotCostTheLibrary()
    {
        var path = Path.Combine(_root.Path, "automations.json");
        File.WriteAllText(path, """
            {"automations":[
              {"name":"Good","prompt":"Do it.","schedule":{"kind":"cron","expr":"0 9 * * *","tz":"UTC"}},
              {"name":"Odd schedule","prompt":"Odd.","schedule":{"kind":"martian"}},
              {"name":"Good two","prompt":"Also.","schedule":{"kind":"every","everyMs":60000}}
            ]}
            """);
        var loaded = AutomationFile.Load(path)!;
        Assert.Equal(3, loaded.Automations.Count);
        var odd = Assert.IsType<AutomationSchedule.Cron>(loaded.Automations.First(a => a.Name == "Odd schedule").Schedule);
        Assert.Equal("* * * * *", odd.Expr);
    }

    // MARK: Bookkeeping

    [Fact]
    public void ARecordedRunCountsAndKeepsItsHistoryCapped()
    {
        var store = new AutomationStore([new Automation { Name = "A", Prompt = "p", RunCount = 0 }]);
        var id = store.Automations[0].Id;
        for (var i = 0; i < 55; i++)
            store.RecordRun(id, DateTimeOffset.Now, "completed", 1.5, "chat", null);

        var automation = store.Automation(id)!;
        Assert.Equal(55, automation.RunCount);
        Assert.Equal(Automation.MaxHistory, automation.History.Count);
        Assert.Equal("completed", automation.LastStatus);
        Assert.Equal("chat", automation.SessionId);
        Assert.Equal(1.5, automation.LastDuration);
    }

    [Fact]
    public void AOnceAutomationDisablesItselfAfterRunning()
    {
        var store = new AutomationStore([new Automation { Name = "One", Prompt = "p", Schedule = new AutomationSchedule.Once(DateTimeOffset.Now) }]);
        var id = store.Automations[0].Id;
        store.RecordRun(id, DateTimeOffset.Now, "completed", null, null, null);
        Assert.False(store.Automation(id)!.Enabled);
    }

    [Fact]
    public void AnOrdinaryAutomationStaysOn()
    {
        var store = new AutomationStore([new Automation { Name = "A", Prompt = "p" }]);
        var id = store.Automations[0].Id;
        store.RecordRun(id, DateTimeOffset.Now, "failed", null, null, "boom");
        Assert.True(store.Automation(id)!.Enabled);
        Assert.Equal("boom", store.Automation(id)!.History[0].Detail);
    }

    [Fact]
    public void TogglingFlipsIt()
    {
        var store = new AutomationStore([new Automation { Name = "A", Prompt = "p" }]);
        var id = store.Automations[0].Id;
        store.Toggle(id);
        Assert.False(store.Automation(id)!.Enabled);
        store.Toggle(id);
        Assert.True(store.Automation(id)!.Enabled);
    }

    // MARK: The scheduler

    [Fact]
    public void ADueAutomationIsHandedOutOnceTheClockReachesIt()
    {
        var createdAt = At(2026, 1, 1, 0, 0);
        var store = new AutomationStore([
            new Automation { Name = "A", Prompt = "p", CreatedAt = createdAt, Schedule = new AutomationSchedule.Interval(600, createdAt) },
        ]);
        var scheduler = new AutomationScheduler();
        scheduler.ReplaceStore(store);

        Assert.Empty(scheduler.Due(createdAt.AddSeconds(30)));
        var due = scheduler.Due(createdAt.AddSeconds(600));
        Assert.Equal("A", Assert.Single(due).Name);
    }

    [Fact]
    public void ARunMissedWhileThePcWasOffDoesNotStampede()
    {
        // Created Monday, last ran Monday; the PC was off for a week. The next run is computed from the last run, so when
        // the clock comes back it fires once for the hour that is waiting — not 168 times.
        var monday = At(2026, 1, 5, 8, 0);
        var store = new AutomationStore([
            new Automation { Name = "A", Prompt = "p", CreatedAt = monday, LastRunAt = monday,
                             Schedule = new AutomationSchedule.Cron("0 * * * *", "UTC") },
        ]);
        var scheduler = new AutomationScheduler();
        scheduler.ReplaceStore(store);
        // Polled on Monday: the next hour is what is cached, and nothing is due yet.
        Assert.Empty(scheduler.Due(monday));
        // A week later the cached hour is long past: one automation is due, once.
        Assert.Single(scheduler.Due(monday.AddDays(7)));
    }

    [Fact]
    public void TheNextRunIsComputedFromWhenItLastRanNotTheCronsGrid()
    {
        var monday = At(2026, 1, 5, 8, 0);
        var automation = new Automation
        {
            Name = "A", Prompt = "p", CreatedAt = monday, LastRunAt = monday,
            Schedule = new AutomationSchedule.Cron("0 9 * * *", "UTC"),
        };
        var scheduler = new AutomationScheduler();
        scheduler.ReplaceStore(new AutomationStore([automation]));

        // Last ran on Monday; asked a week later, the next run is the next 09:00 after that moment, not a backlog.
        var next = scheduler.NextRun(automation, monday.AddDays(7));
        Assert.Equal(At(2026, 1, 12, 9, 0), next);
    }

    [Fact]
    public void ADisabledAutomationIsNeverDue()
    {
        var createdAt = At(2026, 1, 1, 0, 0);
        var store = new AutomationStore([
            new Automation { Name = "A", Prompt = "p", Enabled = false, CreatedAt = createdAt,
                             Schedule = new AutomationSchedule.Interval(60, createdAt) },
        ]);
        var scheduler = new AutomationScheduler();
        scheduler.ReplaceStore(store);
        Assert.Empty(scheduler.Due(createdAt.AddDays(1)));
    }

    [Fact]
    public void TheCalendarListsEveryOccurrenceInOrder()
    {
        var createdAt = At(2026, 1, 1, 0, 0);
        var store = new AutomationStore([
            new Automation { Name = "Hourly", Prompt = "p", CreatedAt = createdAt, Schedule = new AutomationSchedule.Cron("0 * * * *", "UTC") },
            new Automation { Name = "Daily", Prompt = "p", CreatedAt = createdAt, Schedule = new AutomationSchedule.Cron("30 8 * * *", "UTC") },
        ]);
        var scheduler = new AutomationScheduler();
        scheduler.ReplaceStore(store);
        var upcoming = scheduler.Upcoming(createdAt, TimeSpan.FromDays(1), perAutomation: 30);

        Assert.NotEmpty(upcoming);
        Assert.Equal(upcoming.OrderBy(u => u.At).Select(u => u.At), upcoming.Select(u => u.At));
        Assert.Contains(upcoming, u => u.Automation.Name == "Daily");
    }

    [Fact]
    public void AOnceAutomationAppearsOnceInTheCalendar()
    {
        var createdAt = At(2026, 1, 1, 0, 0);
        var store = new AutomationStore([
            new Automation { Name = "One", Prompt = "p", CreatedAt = createdAt,
                             Schedule = new AutomationSchedule.Once(At(2026, 1, 2, 12, 0)) },
        ]);
        var scheduler = new AutomationScheduler();
        scheduler.ReplaceStore(store);
        Assert.Single(scheduler.Upcoming(createdAt, TimeSpan.FromDays(10)));
    }

    // MARK: OpenClaw's jobs.json

    [Fact]
    public void AnOpenClawJobsFileComesInAsAutomations()
    {
        var path = Path.Combine(_root.Path, "jobs.json");
        File.WriteAllText(path, """
            {"version":1,"jobs":[
              {"id":"j1","name":"Ticket sync","enabled":true,"createdAtMs":1767225600000,
               "schedule":{"kind":"cron","expr":"30 8 * * 1-5","tz":"UTC"},
               "payload":{"kind":"agentTurn","message":"Sync the tickets."}},
              {"id":"j2","name":"Heartbeat","enabled":false,"schedule":{"kind":"every","everyMs":900000},
               "payload":{"kind":"agentTurn","message":"Say hi."}},
              {"id":"j3","name":"System event","schedule":{"kind":"cron","expr":"0 0 * * *","tz":"UTC"},
               "payload":{"kind":"systemEvent","message":"x"}},
              {"id":"j4","name":"Bad cron","schedule":{"kind":"cron","expr":"nope","tz":"UTC"},
               "payload":{"kind":"agentTurn","message":"y"}}
            ]}
            """);
        var automations = OpenClawJobs.ImportJobs(path);

        Assert.Equal(2, automations.Count);
        var sync = automations.First(a => a.Name == "Ticket sync");
        Assert.Equal("Sync the tickets.", sync.Prompt);
        Assert.True(sync.Enabled);
        var cron = Assert.IsType<AutomationSchedule.Cron>(sync.Schedule);
        Assert.Equal("30 8 * * 1-5", cron.Expr);
        var heartbeat = automations.First(a => a.Name == "Heartbeat");
        Assert.False(heartbeat.Enabled);
        Assert.Equal(900, Assert.IsType<AutomationSchedule.Interval>(heartbeat.Schedule).Seconds);
    }

    [Fact]
    public void TheExportIsAJobsFileOpenClawCanReadAndWeCanImportBack()
    {
        var automations = new List<Automation>
        {
            new() { Name = "Ticket sync", Prompt = "Sync.", Schedule = new AutomationSchedule.Cron("30 8 * * 1-5", "UTC") },
            new() { Name = "Every half hour", Prompt = "Check.", Schedule = new AutomationSchedule.Interval(1800, null) },
            new() { Name = "One off", Prompt = "Once.", Schedule = new AutomationSchedule.Once(At(2026, 4, 1, 9, 0)) },
        };
        var path = Path.Combine(_root.Path, "jobs.json");
        OpenClawJobs.Export(automations, path);

        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal(1, (int)json["version"]!);
        Assert.Equal(3, json["jobs"]!.AsArray().Count);

        var back = OpenClawJobs.ImportJobs(path);
        Assert.Equal(3, back.Count);
        Assert.Contains(back, a => a.Name == "Ticket sync");
        Assert.Contains(back, a => a.Schedule is AutomationSchedule.Interval { Seconds: 1800 });
        Assert.Contains(back, a => a.Schedule is AutomationSchedule.Once);
    }

    [Fact]
    public void AJobsFileThatIsNotThereImportsNothing()
    {
        Assert.Empty(OpenClawJobs.ImportJobs(Path.Combine(_root.Path, "nope.json")));
    }
}
