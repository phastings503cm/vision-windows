using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>Vision for macOS 0.23's quiet-model signal (SessionProgressTests): quiet is measured from the last sign of life a
/// running turn sent, and silence that something else explains — a tool running, a retry, a question for the user, stopping, a
/// wait for a free model slot — isn't called quiet.</summary>
public sealed class SessionProgressTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);

    private static SessionVM Running()
    {
        var vm = new SessionVM("s1", "Long job", null) { Running = true };
        vm.NoteProgress(Start);
        return vm;
    }

    [Fact]
    public void QuietIsMeasuredFromTheLastSignOfLife()
    {
        var vm = Running();
        Assert.Null(vm.QuietFor(Start.AddSeconds(29)));
        Assert.Equal(TimeSpan.FromSeconds(45), vm.QuietFor(Start.AddSeconds(45)));
        Assert.Equal(" · model quiet for 45s", vm.QuietSuffix(Start.AddSeconds(45)));
        Assert.Equal(" · model quiet for 2m 5s", vm.QuietSuffix(Start.AddSeconds(125)));
        // A delta (any event) is a sign of life.
        vm.NoteProgress(Start.AddSeconds(40));
        Assert.Null(vm.QuietFor(Start.AddSeconds(45)));
        Assert.Equal("", vm.QuietSuffix(Start.AddSeconds(45)));
        // A run that ended has nothing to be quiet about, and a sign of life while idle is ignored.
        vm.Running = false;
        Assert.Null(vm.LastProgressAt);
        Assert.Null(vm.QuietFor(Start.AddMinutes(10)));
        vm.NoteProgress(Start.AddSeconds(50));
        Assert.Null(vm.LastProgressAt);
        // A run that starts is its own first sign of life.
        vm.Running = true;
        Assert.NotNull(vm.LastProgressAt);
    }

    [Fact]
    public void SilenceThatSomethingElseExplainsIsNotCalledQuiet()
    {
        var later = Start.AddSeconds(120);
        var tool = Running();
        tool.RunningTool = new ToolEntryVM("run_shell_command", "dotnet test");
        Assert.Null(tool.QuietFor(later));

        var retry = Running();
        retry.Retry = new RetryState(1, "timed out", later.AddSeconds(5));
        Assert.Null(retry.QuietFor(later));

        var gate = Running();
        gate.PendingGates.Add(new GateVM("g1", "write_file", "src/a.cs"));
        Assert.Null(gate.QuietFor(later));

        var stopping = Running();
        stopping.Stopping = true;
        Assert.Null(stopping.QuietFor(later));

        Assert.Equal(TimeSpan.FromSeconds(120), Running().QuietFor(later));
    }

    [Fact]
    public void AChatWaitingForAModelSlotIsNotCalledQuiet()
    {
        var vm = Running();
        AgentHost.ShowSlotWait(vm, 2);
        Assert.StartsWith(SessionVM.ModelSlotActivityPrefix, vm.Activity);
        Assert.Null(vm.QuietFor(Start.AddSeconds(300)));
        Assert.Null(vm.QuietFor(Start.AddSeconds(300), SessionVM.InactiveAfter));
        AgentHost.ShowSlotWait(vm, null);
        Assert.NotNull(vm.QuietFor(Start.AddSeconds(300)));
    }

    [Fact]
    public void ActiveAgentsAndBackgroundActivityMarkAChatQuietForAMinute()
    {
        var vm = Running();
        Assert.Null(vm.QuietFor(Start.AddSeconds(59), SessionVM.InactiveAfter));
        Assert.NotNull(vm.QuietFor(Start.AddSeconds(61), SessionVM.InactiveAfter));
        var sources = AgentHost.ActiveAgentSources([vm], _ => null, _ => "m", (_, running) => running ? Start : null, _ => false,
            DateTimeOffset.MinValue, TimeSpan.FromSeconds(3), now: () => Start.AddSeconds(61));
        var agent = Assert.Single(ActiveAgents.Collect(sources));
        Assert.Equal(Start, agent.QuietSince);
        Assert.Equal("no activity for 1 min", agent.Inactivity(Start.AddSeconds(61)));
        var early = AgentHost.ActiveAgentSources([vm], _ => null, _ => "m", (_, running) => running ? Start : null, _ => false,
            DateTimeOffset.MinValue, TimeSpan.FromSeconds(3), now: () => Start.AddSeconds(59));
        Assert.Null(Assert.Single(early).QuietSince);
    }

    [Fact]
    public void TheBackgroundAgentsBarIsBoundedLikeThePool()
    {
        var vm = new SessionVM("s1", "Orchestrator", null);
        vm.UpsertBackgroundJob(new BackgroundAgentJob("bg-running", "still going", Start));
        for (var n = 0; n < BackgroundAgents.MaxFinishedKept + 5; n++)
            vm.UpsertBackgroundJob(new BackgroundAgentJob($"bg-{n}", "job", Start) { Status = BackgroundAgentStatus.Done });
        Assert.Equal(BackgroundAgents.MaxFinishedKept + 1, vm.BackgroundJobs.Count);
        Assert.Equal("bg-running", vm.BackgroundJobs[0].Id);
        Assert.DoesNotContain(vm.BackgroundJobs, j => j.Id == "bg-0");
        Assert.Contains(vm.BackgroundJobs, j => j.Id == $"bg-{BackgroundAgents.MaxFinishedKept + 4}");
    }
}
