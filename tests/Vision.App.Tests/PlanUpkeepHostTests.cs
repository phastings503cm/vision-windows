using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>A plan that keeps up, end to end through AgentHost against the fake model server: each step ticked off leaves a line in the
/// chat and in its file, the plan is back after a relaunch and "continue" goes on with it, and the setting for showing the work keeps
/// what the older switch meant. (Vision for macOS 0.26: PlanUpkeep, plan restore, "Show the work after each iteration".)</summary>
public sealed class PlanUpkeepHostTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-plan-{Guid.NewGuid():N}");
    private readonly FakeModelServer _server = new();

    public PlanUpkeepHostTests()
    {
        Directory.CreateDirectory(Project);
        _server.Reset((_, _) => new FakeReply.Text("Done."));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A log file still closing; the temp folder is cleaned eventually.
        }
    }

    private string Project => Path.Combine(_dir, "site");
    private string SettingsFile => Path.Combine(_dir, "settings.json");

    private AgentHost MakeHost()
    {
        var config = new AppConfig(SettingsFile);
        config.Activate(new ProviderProfile(ProviderKind.OpenAICompat, "stub", "http://stub.test/v1", "stub-model"));
        config.Preset = PermissionPreset.FullAccess.RawValue();
        config.ComputerToolsEnabled = false;
        config.BrowserToolsEnabled = false;
        config.MemoryEnabled = false;
        return new AgentHost(config, new ConversationLog(Path.Combine(_dir, "log")), Dispatcher.CurrentDispatcher,
            queueFile: Path.Combine(_dir, "task-queue.json"),
            skillLocations: new SkillLocations(_dir, Path.Combine(_dir, "support")),
            vault: new CredentialVault(Path.Combine(_dir, "vault"), new MemoryBlobStore()),
            memory: new MemoryStore(Path.Combine(_dir, "memory")))
        {
            HttpHandlerForTesting = _server,
            RetryPolicy = new RetryPolicy { Delay = _ => TimeSpan.FromMilliseconds(50) },
            AttachmentsRootForTesting = Path.Combine(_dir, "attachments"),
        };
    }

    private static async Task WaitUntil(string what, Func<bool> condition, double seconds = 20)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"timed out waiting for: {what}");
            await Task.Delay(10);
        }
    }

    private static string Plan(params (string Content, string Status)[] steps) =>
        JsonSerializer.Serialize(new { todos = steps.Select(s => new { content = s.Content, status = s.Status }) });

    [Fact]
    public void EachTickLeavesALineAndThePlanIsBackAfterARelaunch() => UiThread.Run(async () =>
    {
        var host = MakeHost();
        host.AdoptProject(Project);
        _server.Reset((request, _) => request.Messages.Count(m => m.Role == "tool") switch
        {
            0 => new FakeReply.ToolCall("todo_write", Plan(("Write the page", "in_progress"), ("Check it", "pending"))),
            1 => new FakeReply.ToolCall("todo_write", Plan(("Write the page", "completed"), ("Check it", "in_progress"))),
            _ => new FakeReply.Text("The page is written; checking it is next."),
        });
        var vm = host.NewSession(Project);
        host.Send("build the page", vm.Id);
        await WaitUntil("the turn", () => !vm.Running && _server.Seen.Count >= 3);
        var tick = Assert.Single(vm.Entries.OfType<TicksEntryVM>());
        Assert.Equal("Step 1 of 2: Write the page", tick.Line);
        Assert.True(vm.PlanIsCurrent);
        var card = Assert.Single(vm.Entries.OfType<TodosEntryVM>());
        Assert.Equal("To-do list · Ended with 1 of 2 steps open", card.Summary); // the turn is over
        // The prompt told it to keep its plan up to date.
        Assert.Contains(_server.Seen, r => r.System.Contains("--- Keeping a plan ---", StringComparison.Ordinal));

        // Kept with the chat: the plan as it was left, and the tick.
        host.Log.Flush(wait: true);
        var rows = host.Log.LoadItems(vm.Id);
        Assert.Contains(rows, r => r.Kind == "ticks" && r.Text == "✓ Step 1 of 2: Write the page");
        Assert.Equal(2, rows.Count(r => r.Kind == "todos"));
        host.StopAll();

        // After a relaunch the plan is still the chat's latest: nothing was asked after it.
        var again = MakeHost();
        var reopened = again.Sessions.Single(s => s.Id == vm.Id);
        again.Hydrate(reopened);
        Assert.Equal("Step 1 of 2: Write the page", Assert.Single(reopened.Entries.OfType<TicksEntryVM>()).Line);
        Assert.Single(reopened.Entries.OfType<TodosEntryVM>()); // the last list only
        Assert.Equal(["Write the page", "Check it"], reopened.Todos.Select(t => t.Content));
        Assert.True(reopened.PlanIsCurrent);

        // "continue" goes on with it: the model sees the plan with its numbers.
        _server.Reset((_, _) => new FakeReply.Text("Checked."));
        again.Send("continue", reopened.Id);
        await WaitUntil("the turn", () => !reopened.Running && reopened.Entries.OfType<MessageEntryVM>().Any(m => m.Text == "Checked."));
        Assert.True(reopened.PlanIsCurrent);
        Assert.Contains(_server.Seen, r => r.Messages.Any(m => (m.Content ?? "").Contains("- the plan as it stands:\n1. ✓ Write the page\n2. ◐ Check it")));
        again.StopAll();
        await Task.Delay(50);
    });

    [Fact]
    public void SomethingElseAskedSetsThePlanAside() => UiThread.Run(async () =>
    {
        var host = MakeHost();
        host.AdoptProject(Project);
        _server.Reset((request, _) => request.Messages.Count(m => m.Role == "tool") == 0 && request.AllUserText.Contains("build")
            ? new FakeReply.ToolCall("todo_write", Plan(("Write the page", "completed"), ("Check it", "pending")))
            : new FakeReply.Text("Noted."));
        var vm = host.NewSession(Project);
        host.Send("build the page", vm.Id);
        await WaitUntil("the turn", () => !vm.Running && _server.Seen.Count >= 2);
        Assert.True(vm.PlanIsCurrent);
        _server.Reset((_, _) => new FakeReply.Text("It means the port is taken."));
        host.Send("what does this error mean?", vm.Id);
        await WaitUntil("the answer", () => !vm.Running && vm.Entries.OfType<MessageEntryVM>().Any(m => m.Text == "It means the port is taken."));
        Assert.False(vm.PlanIsCurrent);
        Assert.Equal(SessionVM.Aside.Waiting, vm.PlanAside);
        Assert.Null(vm.PlanLine);
        // (Its steps are none of this turn's business: the results said nothing of them.)
        Assert.DoesNotContain(vm.Entries.OfType<MessageEntryVM>(), m => m.Role == MessageRole.Notice && m.Text.Contains("steps open"));
        host.StopAll();
        await Task.Delay(50);
    });

    // MARK: - Ended with steps open (Vision for macOS PlanUpkeepHostTests)

    /// <summary>The run was about to end and is asked to settle its plan.</summary>
    private static bool AsksAboutThePlan(SeenRequest request) =>
        request.Fresh && request.LastUser.Contains("Your plan still has open steps", StringComparison.Ordinal);

    /// <summary>Writes its plan, makes the page, ticks the first step and says it is done; <paramref name="settling"/> is what it does
    /// when asked about the two steps left.</summary>
    private void BuildAPage(FakeReply settling) => _server.Reset((request, _) =>
    {
        if (AsksAboutThePlan(request)) return settling;
        return request.Messages.Count(m => m.Role == "tool") switch
        {
            0 => new FakeReply.ToolCall("todo_write", Plan(("Read the code", "in_progress"), ("Build the page", "pending"), ("Write it up", "pending"))),
            1 => new FakeReply.ToolCall("write_file", JsonSerializer.Serialize(new { file_path = Path.Combine(Project, "page.html"), content = "<h1>Hello</h1>" })),
            2 => new FakeReply.ToolCall("todo_write", """{"done":[1],"current":2}"""),
            _ => new FakeReply.Text("The page is built."),
        };
    });

    private static List<string> Replies(SessionVM vm) =>
        vm.Entries.OfType<MessageEntryVM>().Where(m => m.Role == MessageRole.Assistant).Select(m => m.Text).ToList();

    [Fact]
    public void ARunThatEndsWithStepsOpenSaysSo() => UiThread.Run(async () =>
    {
        const string why = "Step 2 stays open: there is no browser on this PC to look at the page.";
        var host = MakeHost();
        host.AdoptProject(Project);
        BuildAPage(new FakeReply.Text(why));
        var vm = host.NewSession(Project);
        host.Send("build a page", vm.Id);
        await WaitUntil("the settling reply", () => !vm.Running && Replies(vm).Contains(why) && vm.TurnPhase is { IsOver: true });
        await Task.Delay(60);

        Assert.Equal(1, _server.Seen.Count(AsksAboutThePlan));
        Assert.Equal(["The page is built.", why], Replies(vm));
        Assert.Equal([TodoStatus.Completed, TodoStatus.InProgress, TodoStatus.Pending], vm.Todos.Select(t => t.Status)); // never ticked by the app
        Assert.False(vm.PlanIsLive); // so nothing spins
        Assert.Null(vm.PlanLine);
        Assert.Equal("Ended with 2 of 3 steps open", WorkPlan.Headline(vm.Todos, vm.PlanIsLive));

        var state = vm.TurnPhase!;
        Assert.Equal(TurnPhase.Results, state.Phase);
        Assert.Equal(2, state.StepsOpen);
        Assert.Equal("Ended with 2 of 3 steps open.", state.Steps[^1].Text);
        Assert.Equal("Ended with 2 steps open", state.Headline);
        Assert.Equal("2. Build the page\n3. Write it up", state.Evidence.Last(e => e.Title == "Open in the plan").Detail);

        // The next request is something else: that turn isn't measured by the old list, and isn't asked about it.
        _server.Reset((_, _) => new FakeReply.Text("Blue."));
        host.Send("what is the header's colour?", vm.Id);
        await WaitUntil("the answer", () => !vm.Running && Replies(vm).LastOrDefault() == "Blue.");
        await Task.Delay(60);
        Assert.DoesNotContain(_server.Seen, AsksAboutThePlan);
        Assert.False(vm.PlanIsCurrent);
        Assert.Equal(3, vm.Todos.Count); // the list itself stays
        Assert.Null(vm.TurnPhase?.StepsOpen);
        host.StopAll();
        await Task.Delay(50);
    });

    // MARK: - On screen, and read back (Vision for macOS PlanUpkeepHostTests)

    /// <summary>Three steps called "Part 1".."Part 3": <paramref name="done"/> of them done, the next one started.</summary>
    private static List<TodoItem> Steps(int done, int count = 3) =>
        Enumerable.Range(0, count).Select(index => new TodoItem($"{index + 1}", $"Part {index + 1}",
            index < done ? TodoStatus.Completed : index == done ? TodoStatus.InProgress : TodoStatus.Pending)).ToList();

    private static LogItemRow Row(int seq, string kind, string? text, string? output = null) =>
        new("s", seq, kind, text, null, null, output, false, DateTimeOffset.Now);

    [Fact]
    public void TheLineAboveThePromptBoxFollowsTheRunningTurnsPlan() => UiThread.Run(() =>
    {
        var vm = new SessionVM("s", "Chat", null);
        vm.ApplyPlan(Steps(1));
        Assert.Null(vm.PlanLine); // nothing runs
        vm.Running = true;
        Assert.Equal("Step 2 of 3: Part 2", vm.PlanLine);
        Assert.True(vm.PlanIsLive);
        vm.ApplyPlan(Steps(3));
        Assert.Null(vm.PlanLine); // every step is done
        vm.ApplyPlan(Steps(0, count: 1));
        Assert.Null(vm.PlanLine); // one item is a note, not a plan
        vm.ApplyPlan(Steps(1));
        vm.PlanIsCurrent = false;
        Assert.Null(vm.PlanLine); // left over from an earlier request
        Assert.False(vm.PlanIsLive);
        vm.Running = false;
        return Task.CompletedTask;
    });

    [Fact]
    public void ATickHasARowOfItsOwnAboveTheList() => UiThread.Run(() =>
    {
        var vm = new SessionVM("s", "Chat", null);
        Assert.Null(vm.ApplyPlan(Steps(0)));
        Assert.Equal("Steps 1 and 2 of 3: Part 1 · Part 2", vm.ApplyPlan(Steps(2))?.Line); // ticked together, said together
        vm.Entries.Add(new MessageEntryVM(MessageRole.Assistant, "On to the last one."));
        Assert.NotNull(vm.ApplyPlan(Steps(3)));
        Assert.Equal(["Steps 1 and 2 of 3: Part 1 · Part 2", "Step 3 of 3: Part 3"], vm.Entries.OfType<TicksEntryVM>().Select(t => t.Line));
        Assert.IsType<TicksEntryVM>(vm.Entries[0]); // the first stays where it was
        Assert.IsType<TodosEntryVM>(vm.Entries[^1]); // the list is where it last changed
        Assert.Null(vm.ApplyPlan([]));
        Assert.False(vm.PlanIsCurrent);
        Assert.Equal(2, vm.Entries.OfType<TicksEntryVM>().Count()); // clearing the list takes no tick back
        Assert.Empty(vm.Entries.OfType<TodosEntryVM>());
        return Task.CompletedTask;
    });

    [Fact]
    public void AChatStoredBeforeListsWereKeptStillOpens() => UiThread.Run(() =>
    {
        var host = MakeHost();
        try
        {
            var old = host.ReplayEntries([Row(1, "user", "go"), Row(2, "todos", null), Row(3, "assistant", "Done.")], "s");
            Assert.Equal(2, old.Count);
            // Of the lists only the last is shown, and none when it was cleared.
            string first = WorkPlan.Stored(Steps(0)), last = WorkPlan.Stored(Steps(1));
            var kept = host.ReplayEntries([Row(1, "user", "go"), Row(2, "todos", null, first), Row(3, "todos", null, last)], "s");
            Assert.Equal(["1 of 3 steps done"], kept.OfType<TodosEntryVM>().Select(t => WorkPlan.Headline(t.Items, live: true)));
            var cleared = host.ReplayEntries([Row(1, "todos", null, last), Row(2, "todos", null, WorkPlan.Stored([]))], "s");
            Assert.Empty(cleared);
        }
        finally
        {
            host.StopAll();
        }
        return Task.CompletedTask;
    });

    [Fact]
    public void WhatIsANewRequest()
    {
        static MessageEntryVM User(string text) => new(MessageRole.User, text);
        Assert.True(AgentHost.AsksSomethingNew(User("add a dark mode")));
        Assert.False(AgentHost.AsksSomethingNew(User("continue")));
        Assert.False(AgentHost.AsksSomethingNew(User("↻ round 3")));
        Assert.False(AgentHost.AsksSomethingNew(User(GoalScreenshot.Prompt)));
        Assert.False(AgentHost.AsksSomethingNew(User(GoalScreenshot.VideoPrompt)));
        Assert.False(AgentHost.AsksSomethingNew(new MessageEntryVM(MessageRole.Assistant, "Done.")));
    }

    [Fact]
    public void APlanReadBackKnowsWhetherItWasPassed() => UiThread.Run(() =>
    {
        static SessionVM Reopened(IReadOnlyList<TodoItem> plan, bool asked, bool worked)
        {
            var vm = new SessionVM("s", "Chat", null);
            vm.RestorePlan(plan, askedSince: asked, workedSince: worked);
            return vm;
        }
        Assert.True(Reopened(Steps(1), asked: false, worked: false).PlanIsCurrent);
        foreach (var (worked, takenUp) in new[] { (false, true), (true, false) })
        {
            var vm = Reopened(Steps(1), asked: true, worked: worked);
            Assert.False(vm.PlanIsCurrent);
            vm.BeginPlan(SessionVM.PlanPart.TakesUp);
            Assert.Equal(takenUp, vm.PlanIsCurrent);
        }
        return Task.CompletedTask;
    });

    // MARK: - The setting

    [Fact]
    public void TheOldSwitchForTheOfferIsCarriedOver()
    {
        // Written before the setting existed: an offer switched off is Off, anything else Automatically.
        File.WriteAllText(SettingsFile, """{"preset":"workspace-write","wizardCompleted":true,"offersGoalScreenshots":false}""");
        Assert.Equal(WorkPictures.Off, new AppConfig(SettingsFile).WorkPictures);
        File.WriteAllText(SettingsFile, """{"preset":"workspace-write","wizardCompleted":true}""");
        var config = new AppConfig(SettingsFile);
        Assert.Equal(WorkPictures.Automatic, config.WorkPictures);
        Assert.True(config.OffersGoalScreenshots);

        // Ask is kept as itself; an older build still offers.
        config.WorkPictures = WorkPictures.Ask;
        config.SaveNow();
        var text = File.ReadAllText(SettingsFile);
        Assert.Contains("\"workPictures\": \"ask\"", text);
        Assert.DoesNotContain("offersGoalScreenshots", text);
        Assert.Equal(WorkPictures.Ask, new AppConfig(SettingsFile).WorkPictures);

        // Off is written both ways, so an older build doesn't offer either.
        config.WorkPictures = WorkPictures.Off;
        Assert.False(config.OffersGoalScreenshots);
        config.SaveNow();
        text = File.ReadAllText(SettingsFile);
        Assert.Contains("\"workPictures\": \"off\"", text);
        Assert.Contains("\"offersGoalScreenshots\": false", text);

        // The old switch turned on again by an older build's file: back to the default.
        config.OffersGoalScreenshots = true;
        Assert.Equal(WorkPictures.Automatic, config.WorkPictures);
        config.SaveNow();
        text = File.ReadAllText(SettingsFile);
        Assert.DoesNotContain("workPictures", text);
        Assert.Equal(["Automatically", "Ask", "Off"], WorkPicturesModes.All.Select(m => m.Label()));
    }
}
