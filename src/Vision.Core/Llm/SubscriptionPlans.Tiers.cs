namespace Vision.Core;

// MARK: - The memberships a plan is sold in
//
// Kimi Code comes with four memberships — Plus, Pro, Max and Ultra. Which one the user has decides which models the plan
// answers with and how long a chat may get: Plus has K3.1 Pro with a 256K window and none of the HighSpeed models; from Pro
// up it is 1M and all of them, and Max and Ultra add quota, not models. The plan guide asks, offers what the membership
// includes, and keeps the answer on the route (ProviderProfile.PlanTier); the route editor can set it on a route that is
// already there. A route without one — saved before Vision asked, or set up by hand — works as it always did.
// Checked on 2026-12-23: models and windows at kimi.com/code/docs (models, error reference), prices and quotas at
// kimi.ai/help/membership (international) and kimi.com/help/membership (China).

/// <summary>A membership of a plan: "Ultra". <paramref name="Models"/> are the plan's models it includes, the recommended one
/// first, with the context window this membership gets. <paramref name="Terms"/>: what it costs and how much it may be used, by
/// region id — the prices, and what each membership is worth, differ between them.</summary>
public sealed record PlanTier(string Id, string Label, IReadOnlyList<PlanModel> Models, IReadOnlyDictionary<string, string> Terms)
{
    /// <summary>What it costs and how much it may be used in <paramref name="region"/> ("" when that isn't known).</summary>
    public string TermsIn(string? region) => Terms.GetValueOrDefault(region ?? "") ?? "";
}

/// <summary>Kimi Code's memberships and models. (A class of its own: <see cref="SubscriptionPlans.All"/> reads them while it is
/// being made, and fields of one class spread over several files are filled in no order to rely on.)</summary>
internal static class KimiMemberships
{
    /// <summary>What a Plus membership's K3.1 Pro holds; more is refused ("supports only k3.1-pro up to 256K context").</summary>
    public const int PlusWindow = 262_144;

    private static readonly IReadOnlyList<PlanModel> PlusModels =
    [
        new("k3.1-pro", "K3.1 Pro, the flagship; always thinks; 256K on Plus", PlusWindow),
        new("kimi-for-coding", "K2.8 Preview, up to 1M", 1_000_000),
    ];

    /// <summary>Every Kimi Code model Vision offers: what Pro, Max and Ultra include, and what a route without a membership may
    /// be on.</summary>
    public static readonly IReadOnlyList<PlanModel> Models =
    [
        new("k3.1-pro", "K3.1 Pro, the flagship; always thinks; 1M from Pro up", 1_048_576),
        new("k3.1-pro-highspeed", "K3.1 Pro, 2–3× faster for about twice the quota; Pro and up", 1_048_576),
        new("kimi-for-coding", "K2.8 Preview, up to 1M", 1_000_000),
        new("kimi-for-coding-highspeed", "K2.7 Code HighSpeed; Pro and up", 262_144),
    ];

    public static readonly IReadOnlyList<PlanTier> Tiers =
    [
        Tier("plus", "Plus", PlusModels,
            "$19 a month, or $15 a month paid yearly. K3.1 Pro with a 256K window, and K2.8. The HighSpeed models start at Pro.",
            "¥99 a month, or ¥79 a month paid yearly. K3.1 Pro with a 256K window, and K2.8. The HighSpeed models start at Pro."),
        Tier("pro", "Pro", Models,
            "$39 a month, or $31 a month paid yearly. K3.1 Pro with a 1M window, K2.8 and the HighSpeed models. Twice Plus's quota.",
            "¥199 a month, or ¥159 a month paid yearly. K3.1 Pro with a 1M window, K2.8 and the HighSpeed models. Twice Plus's quota."),
        Tier("max", "Max", Models,
            "$99 a month, or $79 a month paid yearly. The same models as Pro. 5 times Plus's quota.",
            "¥699 a month, or ¥559 a month paid yearly. The same models as Pro. 7 times Plus's quota."),
        Tier("ultra", "Ultra", Models,
            "$199 a month, or $159 a month paid yearly. The same models as Pro. The most quota Kimi sells: 10 times Plus's, twice Max's.",
            "¥1,399 a month, or ¥1,119 a month paid yearly. The same models as Pro. The most quota Kimi sells: 14 times Plus's, twice Max's."),
    ];

    /// <summary>Said under the choice.</summary>
    public const string Note =
        "The membership decides which models Vision offers, and how long a chat may get before Vision summarizes it. On one of " +
        "Kimi's older plans, pick Plus for Andante or Moderato, and Pro for Allegretto or anything above it (Andante doesn't have " +
        "K3.1 Pro: Vision notices, and offers K2.8). Not sure? Plus works with every " +
        "membership, and you can change it later in Settings › AI Models › Edit…. The quota is a monthly one, " +
        "shared with the rest of your Kimi membership; Kimi Code also has a limit that resets every 5 hours. Prices are from " +
        "December 2026 — the next page's Subscribe button has today's.";

    private static PlanTier Tier(string id, string label, IReadOnlyList<PlanModel> models, string international, string china) =>
        new(id, label, models, new Dictionary<string, string>
        {
            [SubscriptionPlans.International] = international, [SubscriptionPlans.China] = china,
        });
}

public static partial class SubscriptionPlans
{
    /// <summary>The membership a saved route is on, when its address is a plan's that has them and one is set.</summary>
    public static PlanTier? TierOf(ProviderProfile route) =>
        route.PlanTier is { Length: > 0 } tier && ForBaseUrl(route.BaseUrl) is { } found ? found.Plan.Tier(tier) : null;

    /// <summary>The membership the user's routes say they have with <paramref name="plan"/> in <paramref name="region"/> (an
    /// account belongs to one region), for the guide to start on: the primary's first, else the first route's that has one.</summary>
    public static PlanTier? SavedTier(SubscriptionPlan plan, string? region, IEnumerable<ProviderProfile> routes, string? primaryRouteId = null) =>
        !plan.HasTiers
            ? null
            : routes.Where(r => ForBaseUrl(r.BaseUrl) is { } found && found.Plan.Id == plan.Id && found.Region.Id == plan.Region(region).Id)
                .OrderByDescending(r => r.RouteId == primaryRouteId)
                .Select(r => plan.Tier(r.PlanTier))
                .FirstOrDefault(t => t is not null);

    /// <summary>Check a key with a one-token reply: <paramref name="ping"/> asks a model for one, and throws what the server said.
    /// A key refused only because its membership lacks the recommended model (Kimi's older Andante has Kimi Code, but not K3.1
    /// Pro) is a good key: <see cref="SubscriptionPlan.BasicModel"/> is asked instead. Returns that model when it is the one the
    /// membership has, null when the recommended one answered. (It goes on on the caller's thread: the guide reads the key from
    /// its password box.)</summary>
    public static async Task<string?> CheckWithReplyAsync(SubscriptionPlan plan, Func<string, Task> ping)
    {
        try
        {
            await ping(plan.Recommended.Id);
            return null;
        }
        catch (LlmException error) when (plan.BasicModel is not null && error.Kind == LlmErrorKind.Http
                                         && KimiErrors.IsMissingFromMembership(error.StatusCode, error.Body))
        {
            // Asked below, outside the catch.
        }
        await ping(plan.BasicModel!);
        return plan.BasicModel;
    }
}
