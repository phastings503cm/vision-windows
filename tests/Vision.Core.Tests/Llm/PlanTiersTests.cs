using System.Text.Json;

namespace Vision.Core.Tests;

/// <summary>Kimi Code's memberships — Plus, Pro, Max and Ultra: which models and how much context each gets, what the guide
/// says about them, and how a route keeps the one it was set up with.</summary>
public sealed class PlanTiersTests
{
    private const string Intl = "https://api.kimi.ai/coding/v1";
    private const string China = "https://api.kimi.com/coding/v1";

    private static SubscriptionPlan Kimi => SubscriptionPlans.Find("kimi-code")!;

    private static ProviderProfile Route(string name, string model, string? tier = null, string baseUrl = Intl, int? window = null) =>
        new(ProviderKind.OpenAICompat, name, baseUrl, model) { PlanTier = tier, ContextWindow = window };

    [Fact]
    public void KimiCodeIsSoldInFourMemberships()
    {
        Assert.True(Kimi.HasTiers);
        Assert.Equal(["Plus", "Pro", "Max", "Ultra"], Kimi.Tiers.Select(t => t.Label));
        Assert.Equal(["kimi-code"], SubscriptionPlans.All.Where(p => p.HasTiers).Select(p => p.Id));
        // Named on the plan's card, so somebody looking for their Ultra plan finds it.
        Assert.Contains("Plus, Pro, Max or Ultra", Kimi.Summary);
        Assert.Contains("older plans", Kimi.TierNote);
        Assert.Contains("Andante or Moderato", Kimi.TierNote);
        // Somebody who can't tell isn't stuck: what Plus includes, every membership of today does, with at least its window (and
        // the key check finds out about Andante's: ProviderRulesTests).
        Assert.Contains("Not sure? Plus works with every membership", Kimi.TierNote);
        Assert.All(Kimi.Tiers, t => Assert.All(Kimi.Tier("plus")!.Models, m => Assert.True(Kimi.Window(m.Id, t.Id) >= m.Context)));
        Assert.Equal("Ultra", Kimi.Tier(" ULTRA ")!.Label);
        Assert.Null(Kimi.Tier(null));
        Assert.Null(Kimi.Tier(""));
        Assert.Null(Kimi.Tier("go"));
        Assert.Null(SubscriptionPlans.Find("zai")!.Tier("pro"));
    }

    /// <summary>Prices and quotas as Kimi's help pages have them (2026-12-23). What a membership is worth differs by region.</summary>
    [Theory]
    [InlineData("plus", "$19 a month, or $15", "¥99 a month, or ¥79", "256K", "256K")]
    [InlineData("pro", "$39 a month, or $31", "¥199 a month, or ¥159", "Twice Plus's quota", "Twice Plus's quota")]
    [InlineData("max", "$99 a month, or $79", "¥699 a month, or ¥559", "5 times Plus's quota", "7 times Plus's quota")]
    [InlineData("ultra", "$199 a month, or $159", "¥1,399 a month, or ¥1,119", "10 times Plus's", "14 times Plus's")]
    public void EachMembershipSaysWhatItCostsAndGives(string id, string international, string china, string worth, string worthInChina)
    {
        var tier = Kimi.Tier(id)!;
        Assert.StartsWith(international, tier.TermsIn("intl"));
        Assert.Contains(worth, tier.TermsIn("intl"));
        Assert.StartsWith(china, tier.TermsIn("china"));
        Assert.Contains(worthInChina, tier.TermsIn("china"));
        Assert.Equal("", tier.TermsIn("moon"));
        Assert.Equal("", tier.TermsIn(null));
    }

    [Fact]
    public void AMembershipOffersItsOwnModelsWithTheirWindows()
    {
        Assert.Equal(["k3.1-pro", "kimi-for-coding"], SubscriptionPlans.Offered(Kimi, null, "plus"));
        foreach (var tier in new[] { "pro", "max", "ultra" })
        {
            Assert.Equal(["k3.1-pro", "k3.1-pro-highspeed", "kimi-for-coding", "kimi-for-coding-highspeed"], SubscriptionPlans.Offered(Kimi, null, tier));
            Assert.Equal(1_048_576, Kimi.Window("k3.1-pro", tier));
        }
        Assert.Equal(262_144, Kimi.Window("k3.1-pro", "plus"));
        Assert.Equal(1_000_000, Kimi.Window("kimi-for-coding", "plus"));
        Assert.Null(Kimi.Window("k9", "plus"));
        // The model recommended to every membership is one it has.
        Assert.All(Kimi.Tiers, t => Assert.Equal(Kimi.Recommended.Id, t.Models[0].Id));
        // Other plans have none: everything as it was.
        Assert.Equal(SubscriptionPlans.Offered(SubscriptionPlans.Find("zai")!, null), SubscriptionPlans.Offered(SubscriptionPlans.Find("zai")!, null, "plus"));
    }

    [Fact]
    public void TheRouteKeepsItsMembership()
    {
        var plus = Kimi.Route("intl", "k3.1-pro", "plus");
        Assert.Equal("plus", plus.PlanTier);
        Assert.Equal(262_144, plus.ContextWindow);
        var ultra = Kimi.Route("china", "k3.1-pro-highspeed", "Ultra");
        Assert.Equal("ultra", ultra.PlanTier);
        Assert.Equal(1_048_576, ultra.ContextWindow);
        Assert.Equal("Ultra", SubscriptionPlans.TierOf(ultra)!.Label);
        // The name says nothing of it, so a route set up again on another membership is still the same one.
        Assert.Equal(Kimi.Route("intl", "k3.1-pro", "ultra").RouteId, plus.RouteId);
        // Without one: exactly the route the guide saved before it asked.
        var before = Kimi.Route("intl", "k3.1-pro");
        Assert.Null(before.PlanTier);
        Assert.Equal(1_048_576, before.ContextWindow);
        Assert.Null(SubscriptionPlans.TierOf(before));
        Assert.Null(Kimi.Route("intl", "k3.1-pro", "nonsense").PlanTier);
        // A membership left on a route that now points somewhere else means nothing there.
        Assert.Null(SubscriptionPlans.TierOf(ultra with { BaseUrl = "http://10.0.0.5:8000/v1" }));
        // A copy of the route is on the same account.
        Assert.Equal("ultra", ultra.Duplicate([ultra]).PlanTier);
    }

    [Fact]
    public void TheMembershipIsSavedAndAnOlderRouteStillLoads()
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
        var written = JsonSerializer.Serialize(Kimi.Route("intl", "k3.1-pro", "ultra"), options);
        Assert.Contains("\"planTier\":\"ultra\"", written);
        Assert.Equal("ultra", JsonSerializer.Deserialize<ProviderProfile>(written, options)!.PlanTier);
        // A route nobody chose one for is written as today's release writes it.
        Assert.DoesNotContain("planTier", JsonSerializer.Serialize(Kimi.Route("intl", "k3.1-pro"), options));
        var old = JsonSerializer.Deserialize<ProviderProfile>("""{"kind":"openAICompat","name":"Kimi Code (subscription)","baseUrl":"https://api.kimi.ai/coding/v1","model":"k3.1-pro","contextWindow":1048576}""", options)!;
        Assert.Null(old.PlanTier);
        Assert.Equal(1_048_576, old.ContextWindow);
    }

    /// <summary>Setting the membership of a route that is already there (the route editor): the window Vision had set follows it,
    /// a figure of the user's own stays.</summary>
    [Theory]
    [InlineData("k3.1-pro", 1_048_576, "plus", 262_144)]
    [InlineData("k3.1-pro", null, "plus", 262_144)]
    [InlineData("k3.1-pro", 262_144, "ultra", 1_048_576)]
    [InlineData("k3.1-pro", 200_000, "plus", 200_000)]
    [InlineData("k3.1-pro", 1_048_576, null, 1_048_576)]
    [InlineData("k3.1-pro", null, null, null)]
    [InlineData("kimi-for-coding", 1_000_000, "plus", 1_000_000)]
    [InlineData("kimi-for-coding-highspeed", null, "pro", 262_144)]
    [InlineData("k9", 500_000, "ultra", 500_000)]
    [InlineData("k9", null, "ultra", null)]
    public void TheWindowFollowsTheMembershipUnlessItIsTheUsersOwn(string model, int? now, string? tier, int? then) =>
        Assert.Equal(then, Kimi.WindowOnTier(model, now, tier));

    /// <summary>What the route editor points out under the choice.</summary>
    [Theory]
    [InlineData("k3.1-pro-highspeed", null, "plus", "Plus doesn't include k3.1-pro-highspeed: it starts at Pro.")]
    [InlineData("kimi-for-coding-highspeed", 262_144, "plus", "Plus doesn't include kimi-for-coding-highspeed: it starts at Pro.")]
    [InlineData("k3.1-pro", 1_048_576, "plus", "Plus gives k3.1-pro a 256K context window (262144). With a longer one set here, long chats are summarized too late.")]
    [InlineData("k3.1-pro", 262_144, "plus", null)]
    [InlineData("k3.1-pro", null, "plus", null)]
    [InlineData("k3.1-pro", 1_048_576, "ultra", null)]
    [InlineData("k3.1-pro", 2_000_000, null, null)]
    [InlineData("k9", 2_000_000, "plus", null)]
    public void WhatDoesntFitTheMembershipIsSaid(string model, int? window, string? tier, string? caution) =>
        Assert.Equal(caution, Kimi.TierCaution(model, window, tier));

    /// <summary>The guide starts on the membership the user already told Vision about, for the same account's region.</summary>
    [Fact]
    public void TheGuideStartsOnTheMembershipTheRoutesHave()
    {
        var none = Route("A", "k3.1-pro");
        var plus = Route("B", "k3.1-pro", "plus");
        var ultra = Route("C", "kimi-for-coding", "ultra");
        var inChina = Route("D", "k3.1-pro", "max", China + "/");
        var elsewhere = new ProviderProfile(ProviderKind.OpenAICompat, "Box", "http://10.0.0.5:8000/v1", "k3.1-pro") { PlanTier = "pro" };
        Assert.Null(SubscriptionPlans.SavedTier(Kimi, "intl", [none, elsewhere, inChina]));
        Assert.Equal("plus", SubscriptionPlans.SavedTier(Kimi, "intl", [none, plus, ultra])!.Id);
        Assert.Equal("ultra", SubscriptionPlans.SavedTier(Kimi, "intl", [none, plus, ultra], ultra.RouteId)!.Id); // the primary's
        Assert.Equal("plus", SubscriptionPlans.SavedTier(Kimi, "intl", [none, plus, ultra], none.RouteId)!.Id);   // which has none
        Assert.Equal("max", SubscriptionPlans.SavedTier(Kimi, "china", [plus, inChina])!.Id);
        Assert.Null(SubscriptionPlans.SavedTier(SubscriptionPlans.Find("zai")!, "coding", [plus, ultra]));
    }
}
