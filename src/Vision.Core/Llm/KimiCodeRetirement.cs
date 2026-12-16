namespace Vision.Core;

// MARK: - K3's retirement on Kimi Code
//
// Kimi retires k3 and k3-256k on Kimi Code on 2026-12-18 at 20:00 (UTC+8); K3.1 Pro (k3.1-pro) succeeds them
// (kimi.com/code/docs, 2026-12-15). A saved Kimi Code route on either moves to k3.1-pro when settings load — once — and
// Vision says why. A k3-256k route keeps its 262,144-token window. (Left alone, a retired id would stop working.)

public static class KimiCodeRetirement
{
    /// <summary>When k3 and k3-256k stop answering on Kimi Code.</summary>
    public static readonly DateTimeOffset RetiresAt = new(2026, 12, 18, 20, 0, 0, TimeSpan.FromHours(8));

    /// <summary>The model a retired route moves to.</summary>
    public const string Replacement = "k3.1-pro";

    /// <summary>The window a k3-256k route keeps.</summary>
    public const int SmallWindow = 262_144;

    /// <summary>The retiring Kimi Code models.</summary>
    public static IReadOnlyList<string> RetiredModels { get; } = ["k3", "k3-256k"];

    /// <summary>The route is on Kimi Code with a retiring model.</summary>
    public static bool IsRetired(ProviderProfile route) =>
        KnownProviders.Of(route) == KnownProvider.KimiCode && RetiredModels.Contains(route.Model.Trim().ToLowerInvariant());

    /// <summary>The route moved to K3.1 Pro (a copy; the same name, so the caller decides about clashes), or null when it isn't
    /// on a retiring model. A window the user set is kept; k3-256k's route gets 262,144 when it had none.</summary>
    public static ProviderProfile? Moved(ProviderProfile route)
    {
        if (!IsRetired(route)) return null;
        var moved = route.DeepCopy();
        moved.Model = Replacement;
        if (route.Model.Trim().Equals("k3-256k", StringComparison.OrdinalIgnoreCase)) moved.ContextWindow ??= SmallWindow;
        return moved;
    }

    /// <summary>What the app says once it has moved routes: which, from what, and why. <paramref name="moved"/> holds each
    /// route's name, the model it was on, and the context window it has now (said when set: k3-256k's 256K, or the user's own).</summary>
    public static string Notice(IReadOnlyList<(string Name, string Model, int? Window)> moved)
    {
        var routes = string.Join("; ", moved.Select(m =>
            $"“{m.Name}” (was {m.Model}{(m.Window is { } window ? $", and keeps its {Fmt.Short(window)} context window" : "")})"));
        var which = moved.Count == 1 ? "the route" : "the routes";
        return $"Kimi retires K3 on Kimi Code on 18 December 2026 at 20:00 Beijing time, so Vision moved {which} {routes} to its successor, K3.1 Pro (k3.1-pro). K3.1 Pro always thinks: the thinking setting picks how much.";
    }
}
