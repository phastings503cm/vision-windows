using Vision.Core;

namespace Vision.App.Model;

// MARK: - Allow subagents, per provider (Settings › AI Models)
//
// Every route has its own "Allow subagents" answer (ProviderSubagents): yes, no, or never chosen. Here "leading" is the primary —
// what new chats start with — as Settings and the editor show it; a chat's own model leads that chat (AgentHost.Subagents.cs).
// Both answers are stored, so a route the user said no to stays off subagents whoever leads. Nothing is written until the user
// chooses: a route saved by an earlier version keeps behaving as it did.

public sealed partial class AppConfig
{
    /// <summary>Raised when a route's subagent settings change (allowed, how many at once, their model): the fleet and the chats'
    /// pools follow.</summary>
    public event Action? SubagentSettingsChanged;

    /// <summary>Whether subagents may run on <paramref name="route"/> as Settings shows it: the user's choice on it or, when they
    /// never made one, whether it is the primary (a lone model has always run its own subagents). A switched-off route still says
    /// what its switch says; it just takes none.</summary>
    public bool AllowsSubagents(ProviderProfile route) => route.AllowsSubagents(leading: route.RouteId == ActiveRoute);

    /// <summary>How many subagents may work on <paramref name="route"/> at once, as Settings shows it.</summary>
    public int SubagentLimit(ProviderProfile route) => route.SubagentLimit(leading: route.RouteId == ActiveRoute);

    /// <summary>Allow subagents on a route, or not. Both answers are stored.</summary>
    public void SetSubagentWorker(string routeId, bool on)
    {
        if (Providers.FirstOrDefault(p => p.RouteId == routeId) is not { } route || route.SubagentChoice() == on) return;
        route.ChooseSubagents(on);
        SubagentsChanged();
    }

    /// <summary>How many subagents may work on a route at once (null = the default).</summary>
    public void SetSubagentParallel(string routeId, int? count)
    {
        if (Providers.FirstOrDefault(p => p.RouteId == routeId) is not { } route || route.SubagentParallel == count) return;
        route.SubagentParallel = count;
        SubagentsChanged();
    }

    /// <summary>The model subagents use on a route; null, a blank or the route's own model = the route's own.</summary>
    public void SetSubagentModel(string routeId, string? model)
    {
        if (Providers.FirstOrDefault(p => p.RouteId == routeId) is not { } route) return;
        var probe = route.DeepCopy();
        probe.SubagentModel = model;
        var value = probe.OtherSubagentModel();
        if (route.SubagentModel == value) return;
        route.SubagentModel = value;
        SubagentsChanged();
    }

    private void SubagentsChanged()
    {
        Persist();
        SubagentSettingsChanged?.Invoke();
    }
}
