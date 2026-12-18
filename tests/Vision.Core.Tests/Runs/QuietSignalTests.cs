namespace Vision.Core.Tests;

/// <summary>Vision for macOS 0.23's quiet-model signal, as the lists show it: "no activity for N min" once a turn has shown no
/// sign of life for a minute, in Background activity and in Active Agents (testActiveAgentsMarksAChatQuietForAMinute).</summary>
public sealed class QuietSignalTests
{
    private static readonly DateTimeOffset Quiet = new(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void InactivityIsSaidInWholeMinutesFromTheFirst()
    {
        Assert.Null(RunActivity.Inactivity(null, Quiet.AddMinutes(10)));
        Assert.Null(RunActivity.Inactivity(Quiet, Quiet.AddSeconds(30)));
        Assert.Equal("no activity for 1 min", RunActivity.Inactivity(Quiet, Quiet.AddSeconds(61)));
        Assert.Equal("no activity for 3 min", RunActivity.Inactivity(Quiet, Quiet.AddSeconds(185)));
    }

    [Fact]
    public void BackgroundActivityCarriesTheQuietTimeOfTheMainAgent()
    {
        var items = RunActivity.Build([new ChatActivity("c1", "Long job") { Running = true, QuietSince = Quiet }]);
        var main = Assert.Single(items, i => i.Kind == ActivityKind.MainAgent);
        Assert.Equal(Quiet, main.QuietSince);
        Assert.Null(RunActivity.Build([new ChatActivity("c2", "Busy") { Running = true }]).Single().QuietSince);
    }

    [Fact]
    public void ActiveAgentsCarriesItToo()
    {
        var agent = Assert.Single(ActiveAgents.Collect([new ActiveAgentSource("c1", "Long job") { Running = true, QuietSince = Quiet }]));
        Assert.Equal(Quiet, agent.QuietSince);
        Assert.Null(agent.Inactivity(Quiet.AddSeconds(59)));
        Assert.Equal("no activity for 1 min", agent.Inactivity(Quiet.AddSeconds(61)));
        Assert.Equal("no activity for 3 min", agent.Inactivity(Quiet.AddSeconds(185)));
        // A list that didn't change compares equal; one whose chat went quiet doesn't.
        var busy = ActiveAgents.Collect([new ActiveAgentSource("c1", "Long job") { Running = true }]).Single();
        Assert.NotEqual(busy, agent);
    }
}
