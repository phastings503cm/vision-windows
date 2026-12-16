using System.Text.Json.Nodes;

namespace Vision.Core.Tests;

/// <summary>Kimi and DeepSeek brought up to date (kimi.com/code/docs, platform.kimi.ai and api-docs.deepseek.com, 2026-12-15):
/// Kimi Code's membership tiers and the models each offers, K3's retirement moving saved routes to K3.1 Pro, a key hint that
/// assumes no prefix, K3.1 Pro always thinking, the Kimi Platform's models, and DeepSeek saying it has no subscription.</summary>
public sealed class KimiPlansTests
{
    private const string KimiCodeIntl = "https://api.kimi.ai/coding/v1";
    private const string KimiCodeChina = "https://api.kimi.com/coding/v1";
    private const string Platform = "https://api.moonshot.ai/v1";

    private static SubscriptionPlan KimiCode => SubscriptionPlans.Find(SubscriptionPlans.KimiCode)!;

    private static ProviderProfile Route(string baseUrl, string model, double? temperature = null) =>
        new(ProviderKind.OpenAICompat, "Kimi Code", baseUrl, model) { Temperature = temperature };

    private static JsonObject Body(ProviderProfile profile, ThinkingLevel? thinking) =>
        JsonNode.Parse(new OpenAiClient(profile, adaptations: new RequestAdaptationStore())
            .MakeBody(new LlmRequest("", [LlmMessage.User("hi")], [], profile.Model, Thinking: thinking)))!.AsObject();

    // MARK: Membership tiers

    [Fact]
    public void KimiCodeNamesEveryTierUltraIncluded()
    {
        Assert.Equal("Kimi Code — Plus, Pro, Max or Ultra membership", KimiCode.Name);
        Assert.Equal(["plus", "pro", "max", "ultra"], KimiCode.Tiers.Select(t => t.Id));
        Assert.Equal(["Plus", "Pro", "Max", "Ultra"], KimiCode.Tiers.Select(t => t.Label));
        Assert.Equal("plus", KimiCode.DefaultTier!.Id);
        Assert.Equal("$199 a month, or $159 a month billed yearly (¥1,399 in China) · 10× Plus's agent credits", KimiCode.Tier("ultra")!.Detail);
        Assert.Equal("$19 a month, or $15 a month billed yearly (¥99 in China)", KimiCode.Tier("Plus")!.Price); // any case
        Assert.Equal("2× Plus's agent credits", KimiCode.Tier("pro")!.Quota);
        Assert.Equal("5× Plus's agent credits", KimiCode.Tier("max")!.Quota);
        Assert.Contains("$79 a month billed yearly", KimiCode.Tier("max")!.Price);
        Assert.Null(KimiCode.Tier("gold"));
        Assert.Empty(SubscriptionPlans.Find(SubscriptionPlans.DeepSeek)!.Tiers);
    }

    /// <summary>Plus gets K3.1 Pro with a 262,144 window and K2.8 Preview; Pro and above add the HighSpeed models and K3.1 Pro's
    /// 1M window.</summary>
    [Fact]
    public void TheTierDecidesTheModelsAndTheirWindows()
    {
        Assert.Equal(["k3.1-pro", "kimi-for-coding"], KimiCode.ModelsFor("plus").Select(m => m.Id));
        foreach (var tier in new[] { "pro", "max", "ultra" })
        {
            Assert.Equal(["k3.1-pro", "k3.1-pro-highspeed", "kimi-for-coding", "kimi-for-coding-highspeed"], KimiCode.ModelsFor(tier).Select(m => m.Id));
            Assert.Equal(1_048_576, KimiCode.Route(SubscriptionPlans.International, "k3.1-pro", tier).ContextWindow);
        }
        Assert.Equal(KimiCode.Models, KimiCode.ModelsFor(null)); // not known: every preset

        var plus = KimiCode.Route(SubscriptionPlans.International, "k3.1-pro", "plus");
        Assert.Equal(262_144, plus.ContextWindow);
        Assert.Equal("plus", plus.PlanTier);
        Assert.Equal("Kimi Code|k3.1-pro", plus.RouteId);
        Assert.Equal(KimiCodeIntl, plus.BaseUrl);
        Assert.Equal("Kimi Code (China)", KimiCode.Route(SubscriptionPlans.China, "k3.1-pro", "ultra").Name);

        var ultra = KimiCode.Route(SubscriptionPlans.International, "kimi-for-coding-highspeed", "ultra");
        Assert.Equal(262_144, ultra.ContextWindow);
        Assert.Equal("ultra", ultra.PlanTier);
        Assert.Equal(1_048_576, KimiCode.Route(null, "kimi-for-coding", "plus").ContextWindow);
        // A plan without tiers remembers none.
        Assert.Null(SubscriptionPlans.Find(SubscriptionPlans.DeepSeek)!.Route(null, "deepseek-flash", "pro").PlanTier);
    }

    [Fact]
    public void ThePlanTierIsSavedWithTheRoute()
    {
        var route = KimiCode.Route(SubscriptionPlans.International, "k3.1-pro-highspeed", "max");
        var json = System.Text.Json.JsonSerializer.Serialize(route);
        Assert.Equal("max", System.Text.Json.JsonSerializer.Deserialize<ProviderProfile>(json)!.PlanTier);
        Assert.Equal("max", route.DeepCopy().PlanTier);
    }

    /// <summary>Running the guide again starts on the membership the saved routes were set up for — the primary's first — so a
    /// new key doesn't quietly drop a Pro route to Plus's models and 262,144 window.</summary>
    [Fact]
    public void TheGuideStartsOnTheSavedTier()
    {
        var pro = KimiCode.Route(SubscriptionPlans.International, "k3.1-pro", "pro");
        var ultra = KimiCode.Route(SubscriptionPlans.China, "kimi-for-coding", "ultra");
        var glm = new ProviderProfile(ProviderKind.OpenAICompat, "GLM", "https://api.z.ai/api/coding/paas/v4", "glm-5.3") { PlanTier = "max" };
        var untold = Route(KimiCodeIntl, "kimi-for-coding"); // saved before tiers: says nothing

        Assert.Equal("pro", KimiCode.SavedTier([untold, pro, ultra], pro.RouteId));
        Assert.Equal("ultra", KimiCode.SavedTier([untold, pro, ultra], ultra.RouteId));
        Assert.Equal("pro", KimiCode.SavedTier([glm, untold, pro, ultra], glm.RouteId)); // the primary isn't on Kimi Code
        Assert.Equal("max", KimiCode.SavedTier([Route(KimiCodeIntl, "k3.1-pro") with { PlanTier = "MAX" }], null));
        Assert.Null(KimiCode.SavedTier([glm, untold, Route(KimiCodeIntl, "k3.1-pro") with { PlanTier = "gold" }], null));
        Assert.Null(KimiCode.SavedTier([], null));
        Assert.Null(SubscriptionPlans.Find(SubscriptionPlans.Zai)!.SavedTier([glm], glm.RouteId)); // no tiers there
    }

    /// <summary>Routes saved before 0.22 are named "Kimi Code (subscription)" and "Moonshot (Kimi) — pay-as-you-go API": the guide
    /// still finds them to replace (a new key), the same id first.</summary>
    [Fact]
    public void ARouteSavedUnderTheFormerNameIsStillReplaced()
    {
        var old = new ProviderProfile(ProviderKind.OpenAICompat, "Kimi Code (subscription)", KimiCodeIntl, "kimi-for-coding");
        var oldChina = new ProviderProfile(ProviderKind.OpenAICompat, "Kimi Code (subscription) (China)", KimiCodeChina, "k3.1-pro");
        var current = KimiCode.Route(SubscriptionPlans.International, "kimi-for-coding", "pro");

        Assert.Same(old, KimiCode.SavedRoute([old, oldChina], SubscriptionPlans.International, "kimi-for-coding"));
        Assert.Same(current, KimiCode.SavedRoute([old, current], SubscriptionPlans.International, "kimi-for-coding"));
        Assert.Same(oldChina, KimiCode.SavedRoute([old, oldChina], SubscriptionPlans.China, "k3.1-pro"));
        Assert.Null(KimiCode.SavedRoute([old, oldChina], SubscriptionPlans.International, "k3.1-pro")); // another model
        Assert.Null(KimiCode.SavedRoute([oldChina], SubscriptionPlans.International, "k3.1-pro")); // the other region's

        var platform = SubscriptionPlans.Find(SubscriptionPlans.MoonshotApi)!;
        var moonshot = new ProviderProfile(ProviderKind.OpenAICompat, "Moonshot (Kimi) — pay-as-you-go API", Platform, "kimi-k3");
        var moonshotChina = new ProviderProfile(ProviderKind.OpenAICompat, "Moonshot (Kimi) — pay-as-you-go API (China)", "https://api.moonshot.cn/v1", "kimi-k3");
        Assert.Same(moonshot, platform.SavedRoute([moonshotChina, moonshot], SubscriptionPlans.International, "kimi-k3"));
        Assert.Same(moonshotChina, platform.SavedRoute([moonshot, moonshotChina], SubscriptionPlans.China, "kimi-k3"));
        Assert.Equal("Kimi Platform (China)", platform.RouteName(SubscriptionPlans.China));
        // A plan that never changed its route's name only matches the same id.
        var deepSeek = SubscriptionPlans.Find(SubscriptionPlans.DeepSeek)!;
        Assert.Null(deepSeek.SavedRoute([new ProviderProfile(ProviderKind.OpenAICompat, "DeepSeek API", "https://api.deepseek.com", "deepseek-flash")], null, "deepseek-flash"));
        Assert.NotNull(deepSeek.SavedRoute([deepSeek.Route(null, "deepseek-flash")], null, "deepseek-flash"));
    }

    /// <summary>Sentences use the plan's short name: "check it's a Kimi Code key", not the card's title.</summary>
    [Fact]
    public void SentencesNameThePlanShortly()
    {
        Assert.Equal("Kimi Code", KimiCode.ShortName);
        Assert.Equal("Kimi Platform", SubscriptionPlans.Find(SubscriptionPlans.MoonshotApi)!.ShortName);
        Assert.Equal("DeepSeek API", SubscriptionPlans.Find(SubscriptionPlans.DeepSeek)!.ShortName); // the name, where it reads well
        Assert.Equal("The key wasn't accepted — check it's a Kimi Code key for the China region.",
            SubscriptionPlans.ExplainError(KimiCode, KimiCode.Region(SubscriptionPlans.China), 401, "{}"));
        var qwen = SubscriptionPlans.Find(SubscriptionPlans.QwenCoding)!;
        Assert.Equal("The key wasn't accepted — check it's a Qwen — Alibaba Cloud Coding Plan key for the International region.",
            SubscriptionPlans.ExplainError(qwen, qwen.DefaultRegion, 401, "{}"));
        Assert.All(SubscriptionPlans.All.Select(p => SubscriptionPlans.ExplainError(p, p.DefaultRegion, 401, "{}")),
            message => Assert.DoesNotContain("membership key", message));
    }

    // MARK: K3 retires

    [Theory]
    [InlineData(KimiCodeIntl, "k3", true)]
    [InlineData(KimiCodeChina, "k3-256k", true)]
    [InlineData(KimiCodeIntl, " K3 ", true)]
    [InlineData(KimiCodeIntl, "k3.1-pro", false)]
    [InlineData(KimiCodeIntl, "kimi-for-coding", false)]
    [InlineData(Platform, "kimi-k3", false)] // the Kimi Platform's K3 stays
    [InlineData("http://192.168.1.20:8000/v1", "k3", false)]
    public void OnlyKimiCodesK3RoutesRetire(string baseUrl, string model, bool retired) =>
        Assert.Equal(retired, KimiCodeRetirement.IsRetired(Route(baseUrl, model)));

    [Fact]
    public void AK3RouteMovesToK31ProKeepingWhatItHad()
    {
        var k3 = Route(KimiCodeIntl, "k3") with { ReasoningEffort = "max", SubagentWorker = true, PlanTier = "pro" };
        var moved = KimiCodeRetirement.Moved(k3)!;
        Assert.Equal("k3.1-pro", moved.Model);
        Assert.Null(moved.ContextWindow); // the model tables know k3.1-pro's window
        Assert.Equal(("Kimi Code", KimiCodeIntl, "max", true, "pro"), (moved.Name, moved.BaseUrl, moved.ReasoningEffort, moved.SubagentWorker, moved.PlanTier));
        Assert.Equal("k3", k3.Model); // a copy: the original is untouched

        Assert.Equal(262_144, KimiCodeRetirement.Moved(Route(KimiCodeChina, "k3-256k"))!.ContextWindow);
        Assert.Equal(200_000, KimiCodeRetirement.Moved(Route(KimiCodeChina, "k3-256k") with { ContextWindow = 200_000 })!.ContextWindow);
        Assert.Null(KimiCodeRetirement.Moved(Route(KimiCodeIntl, "kimi-for-coding")));
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero), KimiCodeRetirement.RetiresAt);
    }

    [Fact]
    public void TheNoticeSaysWhatMovedAndWhy()
    {
        Assert.Equal("Kimi retires K3 on Kimi Code on 18 December 2026 at 20:00 Beijing time, so Vision moved the route “Kimi Code” (was k3) to its successor, K3.1 Pro (k3.1-pro). K3.1 Pro always thinks: the thinking setting picks how much.",
            KimiCodeRetirement.Notice([("Kimi Code", "k3", null)]));
        Assert.Contains("the routes “Kimi Code” (was k3); “Kimi Code 256K” (was k3-256k, and keeps its 256K context window)",
            KimiCodeRetirement.Notice([("Kimi Code", "k3", null), ("Kimi Code 256K", "k3-256k", 262_144)]));
    }

    /// <summary>The notice says the window the moved route really has: a k3-256k route the user gave its own window keeps that
    /// one, and a k3 route with a window set says so too.</summary>
    [Fact]
    public void TheNoticeSaysTheWindowTheRouteKept()
    {
        var custom = KimiCodeRetirement.Moved(Route(KimiCodeChina, "k3-256k") with { ContextWindow = 131_072 })!;
        var notice = KimiCodeRetirement.Notice([(custom.Name, "k3-256k", custom.ContextWindow)]);
        Assert.Contains("(was k3-256k, and keeps its 128K context window)", notice);
        Assert.DoesNotContain("256K", notice);
        var plain = KimiCodeRetirement.Moved(Route(KimiCodeChina, "k3-256k"))!;
        Assert.Contains("keeps its 256K context window", KimiCodeRetirement.Notice([(plain.Name, "k3-256k", plain.ContextWindow)]));
        Assert.Contains("(was k3, and keeps its 512K context window)", KimiCodeRetirement.Notice([("Kimi Code", "k3", 524_288)]));
    }

    [Fact]
    public void TheRetiredModelsAreNoLongerOffered()
    {
        foreach (var plan in SubscriptionPlans.All)
        {
            Assert.DoesNotContain(plan.Models, m => KimiCodeRetirement.RetiredModels.Contains(m.Id));
            Assert.All(plan.Tiers, t => Assert.DoesNotContain(t.Models, m => KimiCodeRetirement.RetiredModels.Contains(m.Id)));
        }
    }

    // MARK: Keys and terms

    /// <summary>Kimi Code's docs don't say what its keys start with: the hint claims no prefix and no key is refused for one.</summary>
    [Theory]
    [InlineData("sk-kimi-0123456789abcdef")]
    [InlineData("0123456789abcdefABCDEF")]
    [InlineData("kc_live.0123456789")]
    public void AKimiCodeKeyOfAnyShapeIsAccepted(string key) => Assert.Null(KimiCode.KeyMistake(key));

    [Fact]
    public void TheKimiCodeKeyHintClaimsNoPrefix()
    {
        Assert.DoesNotContain("sk-", KimiCode.KeyHint);
        Assert.Null(KimiCode.KeyPrefix);
        Assert.Contains("Kimi Code console", KimiCode.KeyHint);
        Assert.Contains("space", KimiCode.KeyMistake("abc def"));
        Assert.Contains("identify themselves honestly", KimiCode.TermsNote);
        Assert.Contains("Kimi Platform", KimiCode.TermsNote);
        Assert.Contains("Kimi Platform pay-as-you-go API", KimiCode.Note);
    }

    [Fact]
    public void TheKimiPlatformIsPayAsYouGoWithK31Pro()
    {
        var platform = SubscriptionPlans.Find(SubscriptionPlans.MoonshotApi)!;
        Assert.Equal("Kimi Platform — pay-as-you-go API", platform.Name);
        Assert.False(platform.IsSubscription);
        Assert.True(platform.ListsModels);
        Assert.Equal(["kimi-k3.1-pro", "kimi-k3"], platform.Models.Select(m => m.Id));
        Assert.All(platform.Models, m => Assert.Equal(1_048_576, m.Context));
        Assert.Equal("https://platform.kimi.ai/console/api-keys", platform.Region(SubscriptionPlans.International).KeyPage);
        Assert.Equal("https://api.moonshot.ai/v1", platform.Region(SubscriptionPlans.International).BaseUrl); // unchanged address
        Assert.Equal("Kimi Platform", platform.Route(null, "kimi-k3.1-pro").Name);
        Assert.Contains("retire by the end of December 2026", platform.Note);
        Assert.Contains("kimi-k3.1-pro", KimiErrors.Explain(404, """{"error":{"message":"Not found the model kimi-k2.7-code"}}""",
            KnownProvider.Moonshot, "kimi-k2.7-code")!.Message);
        Assert.Contains("HighSpeed models need Pro or above", KimiErrors.Explain(401, """{"error":{"message":"Your current subscription does not have access to k3.1-pro-highspeed"}}""",
            KnownProvider.KimiCode, "k3.1-pro-highspeed")!.Message);
        Assert.Equal("Kimi Platform", KnownProvider.Moonshot.Label());
    }

    // MARK: K3.1 Pro always thinks

    [Theory]
    [InlineData("k3.1-pro", true)]
    [InlineData("k3.1-pro-highspeed", true)]
    [InlineData("kimi-k3.1-pro", true)]
    [InlineData("moonshotai/Kimi-K3.1-Pro", true)]
    [InlineData("k3", false)]
    [InlineData("kimi-k3", false)]
    [InlineData("kimi-for-coding", false)]
    public void K31ProIsRecognisedByOnePredicate(string model, bool k31) => Assert.Equal(k31, ModelRequestRules.IsKimiK31Pro(model));

    /// <summary>Off and Low ask for low, Medium and High for high, Max for max — and thinking is never switched off (a 400).</summary>
    [Theory]
    [InlineData(KimiCodeIntl, "k3.1-pro")]
    [InlineData(KimiCodeChina, "k3.1-pro-highspeed")]
    [InlineData(Platform, "kimi-k3.1-pro")]
    // A hosted router: no chat-template controls (a server you run gets them too: ModelFamiliesTests).
    [InlineData("https://api.fireworks.ai/inference/v1", "accounts/fireworks/models/kimi-k3p1-pro")]
    public void K31ProTakesLowHighMaxAndNeverOff(string baseUrl, string model)
    {
        var route = Route(baseUrl, model, temperature: 0.6);
        var expected = new Dictionary<ThinkingLevel, string>
        {
            [ThinkingLevel.Off] = "low", [ThinkingLevel.Low] = "low", [ThinkingLevel.Medium] = "high",
            [ThinkingLevel.High] = "high", [ThinkingLevel.Max] = "max",
        };
        foreach (var (level, word) in expected)
        {
            var body = Body(route, level);
            Assert.Equal(word, body["reasoning_effort"]?.GetValue<string>());
            Assert.Null(body["thinking"]); // never "disabled"
            Assert.Null(body["chat_template_kwargs"]);
            Assert.Null(body["temperature"]);
        }
        var none = Body(route, null); // no level chosen: Kimi's default (high)
        Assert.Null(none["reasoning_effort"]);
        Assert.Null(none["thinking"]);
        var rules = ModelRequestRules.For(route);
        Assert.True(rules.AlwaysThinks);
        Assert.Equal([ThinkingLevel.Low, ThinkingLevel.High, ThinkingLevel.Max], rules.ThinkingLevels);
        Assert.True(rules.EchoReasoning);
        Assert.False(rules.TurnsThinkingOff(ThinkingLevel.Off));
    }

    /// <summary>K2.8 Preview can still switch thinking off ("none"); K2.7 Code HighSpeed always thinks and takes no setting.</summary>
    [Fact]
    public void KimiForCodingKeepsItsOwnRules()
    {
        Assert.Equal("none", Body(Route(KimiCodeIntl, "kimi-for-coding"), ThinkingLevel.Off)["reasoning_effort"]!.GetValue<string>());
        var highspeed = ModelRequestRules.For(Route(KimiCodeIntl, "kimi-for-coding-highspeed"));
        Assert.Empty(highspeed.ThinkingLevels);
        Assert.True(highspeed.AlwaysThinks);
    }

    // MARK: DeepSeek

    [Fact]
    public void DeepSeekSaysItHasNoSubscriptionPlan()
    {
        var deepSeek = SubscriptionPlans.Find(SubscriptionPlans.DeepSeek)!;
        Assert.False(deepSeek.IsSubscription);
        Assert.Contains("DeepSeek has no subscription plan", deepSeek.Summary);
        Assert.Contains("DeepSeek has no subscription or coding plan", deepSeek.Note);
        Assert.Contains("Fireworks AI and DigitalOcean also serve DeepSeek models per token", deepSeek.Note);
        Assert.Contains("Flash costs $0.30 in and $1.20 out, V4 Pro $1.32 in and $3.96 out", deepSeek.Note);
        Assert.Contains("01:00–04:00 and 06:00–10:00 UTC, Monday to Friday", deepSeek.Note);
        Assert.Equal(["V4 Pro · 1M context · up to 384K output · text", "V4.1 Flash · 1M context · up to 384K output · reads images"],
            deepSeek.Models.Select(m => m.Note));
        Assert.All(deepSeek.Models, m => Assert.Equal(1_048_576, m.Context));
        Assert.Equal(1_048_576, FallbackContextWindow.Limit("deepseek-v4-flash")); // the retired name, served by Flash
    }
}
