using System.Text.RegularExpressions;

namespace Vision.Core;

// MARK: - Duplicating a route
//
// Settings › AI Models can duplicate a route: the same server, headers, model, context window, thinking, privacy,
// certificate and plan terms under a new name ("Fireworks AI copy"), so trying another model on the same account is a change
// of one field instead of a second trip through a guide. A route is identified by its name and model (RouteId), so the new
// name alone gives the copy an identity of its own; its API key is a separate Credential Manager entry, copied from the
// original's (see AppConfig.DuplicateRoute), so removing either one never takes the other's key with it. The same rules as
// Vision for macOS (RouteDuplicate.swift).

public static partial class RouteDuplicate
{
    /// <summary>A copy of <paramref name="route"/> to sit beside it in <paramref name="routes"/>: every setting carried over,
    /// under a name no route there has. It starts out like a route that was just added — switched on, with no role (not a
    /// subagent server, not a backup; never the primary, which isn't stored on the route) — and without the key, which lives
    /// in Credential Manager, not on the route.
    ///
    /// Two things about subagents need a choice. A "no" to them is kept: like the plan's terms it says what may be done with
    /// this account, and a copy that quietly allowed it again (as a chat's own model with nothing chosen does) would undo it.
    /// The separate model for subagents is not: a copy is made to try another model, and its subagents should use that one
    /// until the user picks something else.</summary>
    public static ProviderProfile Duplicate(this ProviderProfile route, IEnumerable<ProviderProfile> routes)
    {
        var copy = route.DeepCopy();
        copy.Name = CopyName(route.Name, routes);
        copy.ApiKey = null;
        copy.Enabled = null;
        copy.SubagentWorker = false;
        copy.SubagentsOff = route.SubagentChoice() == false ? true : null;
        copy.SubagentModel = null;
        copy.Backup = null;
        return copy;
    }

    /// <summary>"Spark copy", then "Spark copy 2", "Spark copy 3" … — the first that no route in <paramref name="routes"/> is
    /// called, whatever its model (names compared trimmed, ignoring case). A copy of a copy counts on from the same base
    /// ("Spark copy 2", not "Spark copy copy"); a blank name gives "Copy".</summary>
    public static string CopyName(string name, IEnumerable<ProviderProfile> routes)
    {
        var baseName = CopySuffix().Replace(name.Trim(), "");
        var taken = routes.Select(r => r.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var first = baseName.Length == 0 ? "Copy" : $"{baseName} copy";
        if (!taken.Contains(first)) return first;
        var n = 2;
        while (taken.Contains($"{first} {n}")) n++;
        return $"{first} {n}";
    }

    /// <summary>A trailing " copy" or " copy N".</summary>
    [GeneratedRegex(@"\s+copy(\s+\d+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CopySuffix();
}
