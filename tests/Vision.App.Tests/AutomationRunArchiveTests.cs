using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>Ported from SessionHealthTests.swift (Vision for macOS 0.23): only the newest 20 runs of each automation stay in the
/// sidebar; older ones go to the Chat Archive, at most 5 per run, oldest first
/// (testOnlyTheNewestAutomationRunsStayInTheSidebar, testALongBacklogOfRunsIsArchivedAFewAtATime).</summary>
public sealed class AutomationRunArchiveTests : RunControlHarness
{
    private new void Run(Func<AgentHost, Task> body, Action<AppConfig>? configure = null) =>
        base.Run(body, configure ?? (config => config.GitSyncEnabled = false));

    /// <summary>Runs of the automation "Digest", oldest first, a second apart.</summary>
    private static List<SessionVM> Runs(AgentHost host, int count)
    {
        var made = new List<SessionVM>();
        for (var i = 0; i < count; i++)
        {
            var vm = host.NewSession(null, select: false);
            host.RenameSession(vm.Id, "Digest", TitleSource.Fixed);
            vm.UpdatedAt = DateTimeOffset.FromUnixTimeSeconds(1_000_000 + i);
            made.Add(vm);
        }
        return made;
    }

    private static List<SessionVM> Left(AgentHost host) => host.Sessions.Where(s => s.Title == "Digest").ToList();

    [Fact]
    public void OnlyTheNewestAutomationRunsStayInTheSidebar() => Run(async host =>
    {
        const int extra = 3;
        var made = Runs(host, AgentHost.AutomationRunsKept + extra);
        var other = host.NewSession(null, select: false);
        host.RenameSession(other.Id, "Digest", TitleSource.User); // renamed by the user: theirs now
        other.UpdatedAt = DateTimeOffset.UnixEpoch;

        Assert.Equal(extra, host.ArchiveOldAutomationRuns("Digest"));

        var left = Left(host);
        Assert.Equal(AgentHost.AutomationRunsKept + 1, left.Count);
        foreach (var old in made.Take(extra)) Assert.DoesNotContain(old, left); // the oldest runs go to the archive
        Assert.Contains(other, left);
        var archived = host.Archive.Chats.Single(c => c.Id == made[0].Id); // where they can be brought back
        Assert.Equal(AgentHost.OlderAutomationRunReason("Digest"), archived.Reason);
        Assert.Equal("An older run of the automation “Digest” (the newest 20 stay in the sidebar).", archived.Reason);
        await host.Archive.PendingWrite;
    });

    [Fact]
    public void ALongBacklogOfRunsIsArchivedAFewAtATime() => Run(async host =>
    {
        // An app that ran an automation every 15 minutes for weeks: the first run after the update mustn't archive (and write)
        // hundreds of chats in one go.
        const int backlog = 40;
        var made = Runs(host, AgentHost.AutomationRunsKept + backlog);
        host.ArchiveOldAutomationRuns("Digest");
        var left = Left(host);
        Assert.Equal(AgentHost.AutomationRunsKept + backlog - AgentHost.AutomationRunsArchivedPerRun, left.Count);
        Assert.DoesNotContain(made[0], left); // the oldest go first
        Assert.Contains(made[^1], left);

        // Each later run takes a few more, so the backlog drains.
        for (var i = 0; i < 20; i++) host.ArchiveOldAutomationRuns("Digest");
        Assert.Equal(AgentHost.AutomationRunsKept, Left(host).Count);
        Assert.Equal(made.TakeLast(AgentHost.AutomationRunsKept), Left(host).OrderBy(s => s.UpdatedAt));
        await host.Archive.PendingWrite;
    });

    [Fact]
    public void TheRunOnScreenAndAWorkingRunStay() => Run(async host =>
    {
        var made = Runs(host, AgentHost.AutomationRunsKept + 2);
        host.SelectedId = made[0].Id;
        made[1].Running = true;
        Assert.Equal(0, host.ArchiveOldAutomationRuns("Digest"));
        Assert.Equal(AgentHost.AutomationRunsKept + 2, Left(host).Count);
        made[1].Running = false;
        await host.Archive.PendingWrite;
    });
}
