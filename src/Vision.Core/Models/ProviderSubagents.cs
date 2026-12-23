namespace Vision.Core;

// MARK: - Allow subagents, per provider
//
// Every model route has its own "Allow subagents" answer (Vision for macOS 0.26): yes, no, or never chosen. A route nobody
// decided about behaves as it always has — a chat's own model runs that chat's subagents next to it, and the other routes
// take none — so settings saved before the switch existed mean what they meant. A "no" holds wherever the route stands: it
// runs no subagents for chats on other models, and none for a chat on itself either. Under a route that allows them, how many
// work at a time and, optionally, another model of the same provider for them (a cheaper or faster one).
//
// The answer is stored in two fields, because settings files have always written SubagentWorker as true or false: true is a
// yes, SubagentsOff a no, and neither is "never chosen".

public static class ProviderSubagents
{
    /// <summary>How many subagents work at once on a chat's own model when nobody chose a number.</summary>
    public const int DefaultLeading = 4;
    /// <summary>How many work at once on another route that allows them when nobody chose a number.</summary>
    public const int DefaultOther = 2;
    /// <summary>The most a route takes at once, whatever is chosen.</summary>
    public const int MostAtOnce = 16;

    /// <summary>The user's "Allow subagents" answer: true, false, or null when it was never chosen.</summary>
    public static bool? SubagentChoice(this ProviderProfile route) =>
        route.SubagentsOff == true ? false : route.SubagentWorker ? true : null;

    /// <summary>Whether subagents may run on <paramref name="route"/> — while it leads (<paramref name="leading"/>: it is the
    /// chat's own model, or for Settings the primary) or while it doesn't: the user's choice, else yes for the one that leads
    /// and no for the others.</summary>
    public static bool AllowsSubagents(this ProviderProfile route, bool leading) => route.SubagentChoice() ?? leading;

    /// <summary>Store an "Allow subagents" answer. Both answers are kept, so a no stays a no whoever leads.</summary>
    public static void ChooseSubagents(this ProviderProfile route, bool allow)
    {
        route.SubagentWorker = allow;
        route.SubagentsOff = allow ? null : true;
    }

    /// <summary>A route a guide saves again (a new key, another sign-in) keeps what the user set for subagents on the one it
    /// replaces: the answer (unless the guide was told one of its own, "Subagent server"), how many at once, and their model.</summary>
    public static void KeepSubagentSettings(this ProviderProfile route, ProviderProfile existing)
    {
        if (route.SubagentChoice() is null)
        {
            route.SubagentWorker = existing.SubagentWorker;
            route.SubagentsOff = existing.SubagentsOff;
        }
        route.SubagentParallel ??= existing.SubagentParallel;
        route.SubagentModel ??= existing.SubagentModel;
    }

    /// <summary>How many subagents may work on <paramref name="route"/> at once: the user's number (4 while it leads and 2
    /// otherwise when none was chosen), from 1 to 16, and never more than its server takes at a time
    /// (<see cref="ProviderProfile.MaxParallelRequests"/>).</summary>
    public static int SubagentLimit(this ProviderProfile route, bool leading) =>
        Limit(route.SubagentParallel, leading, route.MaxParallelRequests);

    /// <summary>The same from the raw numbers (the pool's facts carry them).</summary>
    public static int Limit(int? chosen, bool leading, int? maxRequests)
    {
        var wanted = Math.Clamp(chosen ?? (leading ? DefaultLeading : DefaultOther), 1, MostAtOnce);
        return maxRequests is > 0 and var requests ? Math.Min(wanted, requests) : wanted;
    }

    /// <summary>The model subagents use on <paramref name="route"/> when it isn't the route's own; null when it is (nothing
    /// set, a blank, or the same model again).</summary>
    public static string? OtherSubagentModel(this ProviderProfile route)
    {
        var model = (route.SubagentModel ?? "").Trim();
        return model.Length == 0 || model == route.Model ? null : model;
    }

    /// <summary>How a route is named next to a subagent: its own name, else its model.</summary>
    public static string Label(ProviderProfile route) => route.Name.Length > 0 ? route.Name : route.Model;

    /// <summary>Whether more work at once on a route costs more or runs into a limit sooner: a service that bills by use, a plan
    /// with a quota, Guardian (your organisation's account) or Claude Code (your Claude plan). Your own hardware is neither.</summary>
    public static bool IsMetered(this ProviderProfile route) =>
        route.Kind == ProviderKind.Bedrock || GuardianRoutes.IsGuardian(route) || ClaudeCodeRoutes.IsClaudeCode(route)
        || route.IsInteractiveOnly || !route.IsSelfHosted;

    /// <summary>A route as subagents use it with another model: the same service, address and key, without the settings that
    /// describe the route's own model (its window, output limit, thinking, and whether it takes pictures).</summary>
    public static ProviderProfile SubagentProfile(this ProviderProfile route, string model)
    {
        var profile = route.DeepCopy();
        profile.Model = model;
        profile.ContextWindow = null;
        profile.MaxOutputTokens = null;
        profile.ReasoningEffort = null;
        profile.Vision = null;
        return profile;
    }

    /// <summary>Whether a server that listed <paramref name="models"/> serves <paramref name="wanted"/> beside others: with one
    /// model there is no choice to make. Names match as in the server probe: "vendor/model" is "model".</summary>
    public static bool Serves(IReadOnlyList<string> models, string wanted)
    {
        static string Base(string name) => name.Split('/')[^1];
        return models.Count > 1 && models.Any(m => m == wanted || Base(m) == Base(wanted));
    }

    /// <summary>The numbers offered for "how many at once" on a route: never more than its server takes, and always the one
    /// that holds now.</summary>
    public static IReadOnlyList<int> Choices(ProviderProfile route, bool leading)
    {
        var most = MostAtOnce;
        if (route.MaxParallelRequests is > 0 and var requests) most = Math.Min(most, requests);
        var choices = new List<int> { 1, 2, 3, 4, 5, 6, 7, 8, 10, 12, 16 }.Where(n => n <= most).ToList();
        var current = route.SubagentLimit(leading);
        if (!choices.Contains(current))
        {
            choices.Add(current);
            choices.Sort();
        }
        return choices;
    }

    /// <summary>The other models offered for a route's subagents: what its server is known to serve, and the one that is set.</summary>
    public static IReadOnlyList<string> ModelChoices(ProviderProfile route, IReadOnlyList<string> served)
    {
        var choices = served.Where(m => m.Length > 0 && m != route.Model).Distinct(StringComparer.Ordinal).ToList();
        if (route.OtherSubagentModel() is { } current && !choices.Contains(current)) choices.Insert(0, current);
        return choices;
    }

    /// <summary>For a server of the user's own: Vision can't see how many requests it works on at once.</summary>
    public const string OneSlotAdvice =
        "Choose 1 for a server that works on one request at a time (Ollama or llama.cpp with a single slot): more would only wait in line.";

    /// <summary>One honest line about more subagents at once on services that bill or have a limit; null when none of
    /// <paramref name="routes"/> does.</summary>
    public static string? Cost(IEnumerable<ProviderProfile> routes)
    {
        var metered = routes.Where(r => r.IsMetered()).ToList();
        if (metered.Count == 0) return null;
        var names = string.Join(", ", metered.Select(Label));
        if (metered.All(r => r.Kind == ProviderKind.Bedrock))
            return $"Subagents on {names} are billed to your AWS account: more at once, a faster bill.";
        if (metered.All(r => r.IsInteractiveOnly)) return $"More subagents at once use up your plan faster: {names}.";
        return $"More subagents at once use up the plan or the bill faster: {names}.";
    }
}
