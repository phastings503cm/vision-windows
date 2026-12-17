namespace Vision.Core.Tests;

/// <summary>A subagent whose model call waits for a free model slot says so on its Background activity row — and stops saying
/// so once it has the slot, instead of showing the wait for the whole reply.</summary>
public sealed class SubagentSlotWaitTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-slot-wait");

    public void Dispose() => _root.Dispose();

    [Fact]
    public async Task ASubagentWaitingForAModelSlotSaysSoUntilItHasOne()
    {
        // The worker's request waits behind two others, then next in line, then gets its slot and answers.
        var worker = new ScriptedClient
        {
            Intercept = request =>
            {
                request.OnSlotWait?.Invoke(2);
                request.OnSlotWait?.Invoke(0);
                request.OnSlotWait?.Invoke(null);
                return new Turn("worker report");
            },
        };
        var fleet = new AgentFleet();
        fleet.Configure([FleetTestSupport.Server("main", worker, primary: true)]);
        var roster = new AgentRoster();
        var context = new ToolContext
        {
            Workspace = _root.Path,
            Policy = new PermissionPolicy(PermissionPreset.WorkspaceWrite, _root.Path),
            Client = new ScriptedClient(),
            Registry = ToolRegistry.Standard(0),
            Model = "parent-model",
            Fleet = fleet,
            Roster = roster,
            Retry = RetryPolicy.Standard with { Delay = _ => TimeSpan.Zero },
        };

        var result = await new AgentTool().ExecuteAsync("""{"description":"scan","prompt":"p"}""", context, default);

        Assert.Contains("worker report", result.Output);
        var log = roster.All.Single().Log.Select(l => l.Text).ToList();
        var waiting = log.IndexOf("waiting for a free model slot (2 ahead)");
        Assert.True(waiting >= 0, string.Join(" | ", log));
        Assert.Equal(["waiting for a free model slot (2 ahead)", "waiting for a free model slot (next in line)", "working"],
            log.Skip(waiting).Take(3));
    }
}
