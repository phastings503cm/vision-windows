using Vision.Core;

namespace Vision.App.Model;

// MARK: - Duplicating a route (Settings › AI Models › Duplicate)

public sealed partial class AppConfig
{
    /// <summary>Duplicate a route: the copy goes right below the original, named "&lt;name&gt; copy", switched on and with no
    /// role, and gets its own Credential Manager entry holding the original's API key — written before the route appears, so
    /// nothing that rebuilds on the change finds it without one. Nothing else changes: the original keeps its key, its roles
    /// and its place, and stays the primary if it was. A saved Guardian route's key is the account's token, kept per route and
    /// refreshed on every Guardian route at that address (GuardianService), so the copy's is too. Returns the copy, or null
    /// when the route isn't in the list. (Vision for macOS: RouteDuplication.swift.)</summary>
    public ProviderProfile? DuplicateRoute(ProviderProfile original)
    {
        var index = Providers.ToList().FindIndex(p => p.RouteId == original.RouteId);
        if (index < 0) return null;
        var source = Providers[index];
        var copy = source.Duplicate(Providers);
        // Always written: with no key to copy, this clears anything a removed route of that name left behind.
        SetApiKey(ApiKey(source), copy);
        Providers.Insert(index + 1, copy);
        return copy;
    }
}
