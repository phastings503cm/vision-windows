using System.IO;
using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>The tests that shorten <see cref="AgentHost.UnattendedGateTimeout"/> (a setting every host shares) run on their own.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class UnattendedGateSerial
{
    public const string Name = "Unattended permission timeout";
}

/// <summary>Automations are runs like any other (Vision for macOS's RunControlTests): the chat shows as working, Stop, Stop All,
/// Force Stop and deleting the chat reach it, how it ended is recorded once, the automation can always run again, and a
/// permission question nobody answers is denied after a few minutes — but not one in an interactive /goal.</summary>
[Collection(UnattendedGateSerial.Name)]
public sealed class AutomationRunTests : RunControlHarness
{
    private Automation Nightly(AgentHost host, string prompt = "Check the thing")
    {
        host.StartAutomations(Path.Combine(Dir, "automations.json"), tick: false);
        var automation = new Automation { Name = "Nightly", Prompt = prompt, Schedule = new AutomationSchedule.Cron("0 3 * * *", "UTC"), ProjectPath = Project() };
        host.PutAutomation(automation);
        return automation;
    }

    /// <summary>Run it now and wait for its chat.</summary>
    private static async Task<SessionVM> RunNow(AgentHost host, Automation automation)
    {
        var before = host.Sessions.Select(s => s.Id).ToHashSet();
        Assert.True(host.RunAutomation(automation.Id, null));
        await WaitUntil("its chat", () => host.Sessions.Any(s => !before.Contains(s.Id) && s.Title == automation.Name));
        return host.Sessions.First(s => !before.Contains(s.Id) && s.Title == automation.Name);
    }

    /// <summary><see cref="RunControlHarness.Texts"/> for an automation's chat: a finished run lets go of its timeline (EndAutomationRun
    /// evicts it once the run winds down), so it is read back from disk first, as opening the chat would.</summary>
    private static List<string> RunTexts(AgentHost host, SessionVM vm, params MessageRole[] roles)
    {
        if (!vm.Loaded) host.Hydrate(vm);
        return Texts(vm, roles);
    }

    /// <summary>How each of its runs ended, oldest first (the "running" line a run starts with left out).</summary>
    private static List<string> Endings(AgentHost host, Automation automation) =>
        host.Automations.Automation(automation.Id)!.History.Where(r => r.Status != "running").Select(r => r.Status).ToList();

    [Fact]
    public void AnAutomationRunShowsAsRunningAndTheBoxSendsNothingBesideIt() => Run(async host =>
    {
        Server.Reset((_, n) => n == 1 ? new FakeReply.Slow(TimeSpan.FromSeconds(3), "late") : new FakeReply.Text("Done.\nGOAL_COMPLETE"));
        var automation = Nightly(host);
        var vm = await RunNow(host, automation);
        Assert.True(vm.Running); // marked running the moment it starts
        Assert.True(host.AnythingRunning);
        Assert.True(host.IsAutomationChat(vm.Id));
        await WaitUntil("request in flight", () => Server.Seen.Count == 1);
        host.Send("me too", vm.Id);
        Assert.Contains(Texts(vm, MessageRole.Notice), t => t.Contains("still working", StringComparison.Ordinal));
        Assert.DoesNotContain("me too", Texts(vm, MessageRole.User)); // no second run in the same transcript
        await WaitUntil("done", () => host.AutomationChatIds.Count == 0);
        Assert.Equal(["completed"], Endings(host, automation));
    });

    [Fact]
    public void StopReachesAnAutomationAndItCanRunAgain() => Run(async host =>
    {
        Server.Reset((_, n) => n == 1 ? new FakeReply.Slow(TimeSpan.FromSeconds(10), "late") : new FakeReply.Text("Done.\nGOAL_COMPLETE"));
        var automation = Nightly(host);
        var vm = await RunNow(host, automation);
        await WaitUntil("request in flight", () => Server.Seen.Count == 1);
        host.StopSession(vm.Id);
        await WaitUntil("stopped", () => !vm.Running);
        Assert.Empty(host.AutomationChatIds); // the automation can run again
        Assert.Equal(["stopped"], Endings(host, automation));
        Assert.Equal("stopped", host.Automations.Automation(automation.Id)!.LastStatus);
        Assert.Equal(PromptOutcome.Stopped, vm.PromptHistory.Last().Outcome);
        await Task.Delay(300);
        Assert.Single(Server.Seen); // no more rounds after Stop

        var again = await RunNow(host, automation);
        await WaitUntil("ran again", () => !again.Running && host.AutomationChatIds.Count == 0);
        Assert.Equal(["stopped", "completed"], Endings(host, automation));
    });

    [Fact]
    public void StopAllReachesAnAutomation() => Run(async host =>
    {
        Server.Reset((_, _) => new FakeReply.Slow(TimeSpan.FromSeconds(10), "late"));
        var automation = Nightly(host);
        var vm = await RunNow(host, automation);
        await WaitUntil("request in flight", () => Server.Seen.Count == 1);
        host.StopAll();
        await WaitUntil("stopped", () => !vm.Running && host.AutomationChatIds.Count == 0);
        Assert.Equal(["stopped"], Endings(host, automation));
    });

    [Fact]
    public void DeletingTheChatEndsTheAutomationsRun() => Run(async host =>
    {
        Server.Reset((_, _) => new FakeReply.Slow(TimeSpan.FromSeconds(10), "late"));
        var automation = Nightly(host);
        var vm = await RunNow(host, automation);
        await WaitUntil("request in flight", () => Server.Seen.Count == 1);
        host.DeleteSession(vm.Id);
        Assert.Empty(host.AutomationChatIds); // let go of at once
        Assert.Equal(["stopped"], Endings(host, automation));
        Assert.Equal("The chat was deleted.", host.Automations.Automation(automation.Id)!.History[^1].Detail);
        await Task.Delay(400);
        Assert.Single(Server.Seen); // no more rounds for a deleted chat
        Assert.Equal(["stopped"], Endings(host, automation)); // recorded once
    });

    [Fact]
    public void ForceStopOnAnAutomationRecordsItOnce() => Run(async host =>
    {
        Server.Reset((_, _) => new FakeReply.Slow(TimeSpan.FromSeconds(10), "late"));
        var automation = Nightly(host);
        var vm = await RunNow(host, automation);
        await WaitUntil("request in flight", () => Server.Seen.Count == 1);
        host.ForceStopSession(vm.Id);
        Assert.Empty(host.AutomationChatIds);
        Assert.False(vm.Running);
        await Task.Delay(300);
        Assert.Equal(["stopped"], Endings(host, automation));
        Assert.Equal("Force-stopped.", host.Automations.Automation(automation.Id)!.History[^1].Detail);
    });

    [Fact]
    public void AnAutomationHoldsThePcAwakeUntilItsRunIsRecorded() => Run(async host =>
    {
        var holds = new List<bool>();
        host.KeepAwakeSetterForTesting = holds.Add;
        host.WatchKeepAwake();
        Server.Reset((_, _) => new FakeReply.Slow(TimeSpan.FromMilliseconds(400), "Done.\nGOAL_COMPLETE"));
        var automation = Nightly(host);
        var vm = await RunNow(host, automation);
        Assert.True(host.NeedsToStayAwake);
        Assert.True(host.IsKeepingAwake);
        await WaitUntil("automation done", () => host.AutomationChatIds.Count == 0 && !vm.Running);
        await WaitUntil("let go", () => !host.IsKeepingAwake);
        Assert.Equal([true, false], holds);
    });

    [Fact]
    public void ABlockedAutomationIsRecordedBlockedAndCanRunAgain() => Run(async host =>
    {
        Server.Reset((_, _) => new FakeReply.Text("Two candidates.\nGOAL_BLOCKED: Which branch should I merge?"));
        var automation = Nightly(host);
        var vm = await RunNow(host, automation);
        await WaitUntil("paused for an answer", () => !vm.Running && host.AutomationChatIds.Count == 0);
        Assert.Equal(["blocked"], Endings(host, automation));
        // The reason as the goal protocol reads it: a marker line's trailing punctuation is decoration (GoalProtocol.Status).
        Assert.Contains("Which branch should I merge", host.Automations.Automation(automation.Id)!.History[^1].Detail);
        Assert.NotNull(vm.BlockedGoal);

        Server.Reset((_, _) => new FakeReply.Text("Done.\nGOAL_COMPLETE"));
        var again = await RunNow(host, automation);
        await WaitUntil("ran again", () => !again.Running && host.AutomationChatIds.Count == 0);
        Assert.Equal(["blocked", "completed"], Endings(host, automation));
    });

    [Fact]
    public void AnAutomationsUnansweredPermissionPromptIsDenied() => Run(async host =>
    {
        var before = AgentHost.UnattendedGateTimeout;
        AgentHost.UnattendedGateTimeout = TimeSpan.FromMilliseconds(200);
        try
        {
            host.Config.AutomationsPreset = PermissionPreset.Plan.RawValue(); // every command asks
            Server.Reset((seen, _) => AsksForACommand(seen, "Couldn't run it.\nGOAL_COMPLETE"));
            var automation = Nightly(host);
            var vm = await RunNow(host, automation);
            Assert.Equal(PermissionPreset.Plan, vm.Preset);
            await WaitUntil("asked", () => vm.PendingGates.Count > 0);
            await WaitUntil("denied and finished", () => !vm.Running);
            Assert.Contains(RunTexts(host, vm, MessageRole.Error),
                t => t.Contains("auto-denied", StringComparison.Ordinal) && t.Contains("automations run unattended", StringComparison.Ordinal));
            Assert.Empty(host.AutomationChatIds);
            Assert.Equal(["completed"], Endings(host, automation));
        }
        finally
        {
            AgentHost.UnattendedGateTimeout = before;
        }
    });

    [Fact]
    public void AnInteractiveGoalsPermissionPromptWaitsForTheUser() => Run(async host =>
    {
        var before = AgentHost.UnattendedGateTimeout;
        AgentHost.UnattendedGateTimeout = TimeSpan.FromMilliseconds(200);
        try
        {
            Server.Reset((seen, _) => AsksForACommand(seen, "Ran it.\nGOAL_COMPLETE"));
            var vm = host.NewSession(Project(), PermissionPreset.Plan);
            host.Send("/goal tidy up", vm.Id);
            await WaitUntil("asked", () => vm.PendingGates.Count > 0);
            await Task.Delay(600);
            Assert.NotEmpty(vm.PendingGates); // the user started it: not denied for them
            Assert.True(vm.Running);
            host.AnswerGate(vm.Id, vm.PendingGates[0].Id, allow: false);
            await WaitUntil("finished", () => !vm.Running);
        }
        finally
        {
            AgentHost.UnattendedGateTimeout = before;
        }
    });
}
