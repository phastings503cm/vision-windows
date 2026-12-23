using Vision.Core;

namespace Vision.App.Model;

// MARK: - Routes moved off retired models
//
// When the settings load, a saved route on a model its service retired (Kimi Code's k3 and k3-256k, Moonshot's
// kimi-k2.7-code, the Qwen Coding Plan's qwen3-coder models, Fireworks' gpt-oss-120b) moves to the replacement
// (SubscriptionPlans.MovingOffRetiredModels). A route's identity is its name and model, so whatever was stored under the old
// one follows it: its API key, being the primary, its projects' last choice, and the chats on it (MovedRoutes, read when the
// chats load). Vision for macOS does the same for the key and the main model (AppConfig.followRetiredModelMoves). What moved is
// kept as a notice until the app has shown it (PendingRouteNotice; AgentHost.RetiredModels.cs puts it in the banner).

public sealed partial class AppConfig
{
    /// <summary>Routes moved off a retired model while the settings loaded, until what was stored under their old identity
    /// has followed them.</summary>
    private IReadOnlyList<(ProviderProfile From, ProviderProfile To)> _retiredModelMoves = [];

    /// <summary>Route ids that moved off a retired model (old → new), kept so a chat stored on an old id finds its route
    /// (<see cref="MovedRoute"/>). Saved as "movedRoutes"; older builds ignore it.</summary>
    public Dictionary<string, string> MovedRoutes { get; } = new(StringComparer.Ordinal);

    /// <summary>What to tell the user about routes that moved, until the app has shown it: settings can be loaded with no window
    /// to say it in (Vision.exe --migrate-only, a start that went no further). Saved as "pendingRouteNotice"; older builds ignore
    /// it.</summary>
    public string? PendingRouteNotice { get; private set; }

    /// <summary>The notice was on screen: it isn't shown again.</summary>
    public void RouteNoticeShown()
    {
        if (PendingRouteNotice is null) return;
        PendingRouteNotice = null;
        Persist();
    }

    /// <summary>While loading: put each stored route on a retired model on its replacement.</summary>
    private void MoveOffRetiredModels()
    {
        var (routes, moves) = SubscriptionPlans.MovingOffRetiredModels(Providers.ToList());
        for (var i = 0; i < routes.Count && i < Providers.Count; i++)
        {
            if (ReferenceEquals(routes[i], Providers[i])) continue;
            Providers[i] = routes[i];
            // (A route whose subagents' model moved, and nothing else, is saved too.)
            _retiredSubagentModels = true;
        }
        if (moves.Count == 0) return;
        _retiredModelMoves = moves;
    }

    /// <summary>A route's model for subagents moved off a retired model while loading: save the settings once loaded.</summary>
    private bool _retiredSubagentModels;

    /// <summary>Once loaded: a moved route keeps everything stored under its old identity — its API key is copied to the new
    /// one (the old entry stays, harmless), it is still the primary if it was, its projects' next chats still start with it,
    /// and the chats on it follow it. The user is told (<see cref="PendingRouteNotice"/>). Then the settings are saved at
    /// once.</summary>
    private void FollowRetiredModelMoves()
    {
        if (_retiredModelMoves.Count == 0)
        {
            if (!_retiredSubagentModels) return;
            _retiredSubagentModels = false;
            SaveNow();
            return;
        }
        _retiredSubagentModels = false;
        foreach (var (from, to) in _retiredModelMoves)
        {
            var key = ApiKey(from);
            // A route that had to take a new name has the key it had, not one an earlier route of that name left behind.
            if (to.Name != from.Name ? ApiKey(to) != key : key.Length > 0 && ApiKey(to).Length == 0) SetApiKey(key, to);
            if (ActiveRoute == from.RouteId) ActiveRoute = to.RouteId;
            foreach (var (project, choice) in ProjectChoices.ToList())
                if (choice.Route == from.RouteId) ProjectChoices[project] = choice with { Route = to.RouteId };
            MovedRoutes[from.RouteId] = to.RouteId;
        }
        // One that was never shown is said along with the new one.
        PendingRouteNotice = string.Join(" ", new[] { PendingRouteNotice, SubscriptionPlans.RetiredModelNotice(_retiredModelMoves) }
            .Where(notice => !string.IsNullOrEmpty(notice)));
        _retiredModelMoves = [];
        SaveNow();
    }

    /// <summary>Where a route that moved off a retired model went (following later moves, a few at most), or null when it
    /// didn't move — or when a route with that id is set up again.</summary>
    public string? MovedRoute(string? routeId)
    {
        if (routeId is null) return null;
        var current = routeId;
        for (var hop = 0; hop < 8; hop++)
        {
            var at = current;
            if (Providers.Any(p => p.RouteId == at) || !MovedRoutes.TryGetValue(at, out var next)) break;
            current = next;
        }
        return current == routeId ? null : current;
    }
}
