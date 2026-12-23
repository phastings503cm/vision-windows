using System.Text.Json.Nodes;

namespace Vision.Core.Tests;

public sealed class SubscriptionPlansTests
{
    [Fact]
    public void TheCatalogHoldsThePlansInOrder()
    {
        Assert.Equal(["zai", "kimi-code", "moonshot-api", "deepseek", "openai", "qwen-coding", "qwen-token", "qwen-api", "fireworks",
                      "digitalocean", "anthropic"],
            SubscriptionPlans.All.Select(p => p.Id));
        Assert.Equal(["Z.ai (GLM)", "Kimi Code (subscription)", "Moonshot (Kimi) — pay-as-you-go API", "DeepSeek API",
                      "OpenAI API", "Qwen — Alibaba Cloud Coding Plan", "Qwen — Alibaba Cloud Token Plan", "Qwen — Model Studio pay-as-you-go",
                      "Fireworks AI — pay-as-you-go API", "DigitalOcean — Gradient AI serverless inference", "Anthropic API (Claude, with an API key)"],
            SubscriptionPlans.All.Select(p => p.Name));
        Assert.Equal(SubscriptionPlans.All.Count, SubscriptionPlans.All.Select(p => p.Id).Distinct().Count());
        Assert.All(SubscriptionPlans.All, p =>
        {
            Assert.NotEmpty(p.Models);
            Assert.NotEmpty(p.KeySteps);
            Assert.NotEmpty(p.Regions);
            Assert.All(p.Regions, r => Assert.StartsWith("https://", r.BaseUrl));
            Assert.All(p.Regions, r => Assert.StartsWith("https://", r.KeyPage));
        });
    }

    [Theory]
    [InlineData("zai", "coding", "https://api.z.ai/api/coding/paas/v4", "https://z.ai/manage-apikey/apikey-list", "glm-5.4")]
    [InlineData("zai", "chinaCoding", "https://open.bigmodel.cn/api/coding/paas/v4", "https://bigmodel.cn/apikey/coding-plan-per", "glm-5.4")]
    [InlineData("zai", "general", "https://api.z.ai/api/paas/v4", "https://z.ai/manage-apikey/apikey-list", "glm-5.4")]
    [InlineData("zai", "chinaGeneral", "https://open.bigmodel.cn/api/paas/v4", "https://open.bigmodel.cn/usercenter/apikeys", "glm-5.4")]
    [InlineData("kimi-code", "intl", "https://api.kimi.ai/coding/v1", "https://www.kimi.ai/code/console", "k3.1-pro")]
    [InlineData("kimi-code", "china", "https://api.kimi.com/coding/v1", "https://www.kimi.com/code/console", "k3.1-pro")]
    [InlineData("moonshot-api", "intl", "https://api.moonshot.ai/v1", "https://platform.kimi.ai/console/api-keys", "kimi-k3.1-pro")]
    [InlineData("moonshot-api", "china", "https://api.moonshot.cn/v1", "https://platform.moonshot.cn/console/api-keys", "kimi-k3.1-pro")]
    [InlineData("deepseek", "intl", "https://api.deepseek.com", "https://platform.deepseek.com/api_keys", "deepseek-v4-pro")]
    [InlineData("openai", "intl", "https://api.openai.com/v1", "https://platform.openai.com/api-keys", "gpt-5")]
    [InlineData("qwen-coding", "intl", "https://coding-intl.dashscope.aliyuncs.com/v1", "https://modelstudio.console.alibabacloud.com/ap-southeast-1/subscription/coding-plan", "qwen3.7-plus")]
    [InlineData("qwen-coding", "china", "https://coding.dashscope.aliyuncs.com/v1", "https://bailian.console.aliyun.com/cn-beijing/subscription/coding-plan", "qwen3.7-plus")]
    [InlineData("qwen-token", "intl", "https://token-plan.ap-southeast-1.maas.aliyuncs.com/compatible-mode/v1", "https://modelstudio.console.alibabacloud.com/ap-southeast-1/subscription/token-plan/personal", "qwen4-max")]
    [InlineData("qwen-api", "intl", "https://dashscope-intl.aliyuncs.com/compatible-mode/v1", "https://modelstudio.console.alibabacloud.com/", "qwen3.7-plus")]
    [InlineData("qwen-api", "china", "https://dashscope.aliyuncs.com/compatible-mode/v1", "https://bailian.console.aliyun.com/", "qwen3.7-plus")]
    [InlineData("fireworks", "intl", "https://api.fireworks.ai/inference/v1", "https://app.fireworks.ai/settings/users/api-keys", "accounts/fireworks/models/glm-5p3")]
    [InlineData("digitalocean", "intl", "https://inference.do-ai.run/v1", "https://cloud.digitalocean.com/model-studio/manage-keys", "glm-5.3")]
    public void EachPlanHasItsAddressesKeyPageAndRecommendedModel(string id, string region, string baseUrl, string keyPage, string recommended)
    {
        var plan = SubscriptionPlans.Find(id)!;
        var where = plan.Region(region);
        Assert.Equal(region, where.Id);
        Assert.Equal(baseUrl, where.BaseUrl);
        Assert.Equal(keyPage, where.KeyPage);
        Assert.Equal(recommended, plan.Recommended.Id);
        Assert.Equal((id, region), (SubscriptionPlans.ForBaseUrl(baseUrl + "/")!.Value.Plan.Id, SubscriptionPlans.ForBaseUrl(baseUrl)!.Value.Region.Id));
    }

    [Fact]
    public void ThePresetModelListsMatchTheResearch()
    {
        // K3 and K3 256K retire on 18 December 2026; K3.1 Pro leads.
        Assert.Equal(["k3.1-pro", "k3.1-pro-highspeed", "kimi-for-coding", "kimi-for-coding-highspeed"], SubscriptionPlans.Find("kimi-code")!.Models.Select(m => m.Id));
        Assert.Equal("https://www.kimi.com/membership/pricing", SubscriptionPlans.Find("kimi-code")!.SubscribeUrl);
        Assert.Contains("K3.1 Pro", SubscriptionPlans.Find("kimi-code")!.Summary);
        // The K2 models are closed to new accounts and retire by the end of December 2026.
        Assert.Equal(["kimi-k3.1-pro", "kimi-k3.1-pro-highspeed", "kimi-k3"], SubscriptionPlans.Find("moonshot-api")!.Models.Select(m => m.Id));
        Assert.Contains("$1", SubscriptionPlans.Find("moonshot-api")!.KeySteps[0]);
        // Only the models the Coding Plan supports today: anything else is an error.
        Assert.Equal(["qwen3.7-plus", "qwen3.6-plus", "qwen3.5-plus", "kimi-k2.5", "glm-5", "MiniMax-M2.5"],
            SubscriptionPlans.Find("qwen-coding")!.Models.Select(m => m.Id));
        Assert.Equal([1_000_000, 1_000_000, 1_000_000, 262_144, 202_752, 196_608], SubscriptionPlans.Find("qwen-coding")!.Models.Select(m => m.Context));
        Assert.Equal(["qwen4-max", "qwen3.8-max", "qwen3.8-flash", "qwen3.7-plus", "glm-5.4", "deepseek-v4-pro"],
            SubscriptionPlans.Find("qwen-token")!.Models.Select(m => m.Id));
        Assert.Equal(1_000_000, SubscriptionPlans.Find("zai")!.Recommended.Context);
        Assert.Equal(["glm-5.4", "glm-5.3", "glm-5.2", "glm-5.1", "glm-5", "glm-4.7", "glm-4.6", "glm-5.3-flash"], SubscriptionPlans.Find("zai")!.Models.Select(m => m.Id));
        Assert.Contains("GLM-5.4", SubscriptionPlans.Find("zai")!.Summary);
        Assert.Contains("reads images", SubscriptionPlans.Find("zai")!.Recommended.Note);
        Assert.True(SubscriptionPlans.Find("zai")!.ListsModels);
        Assert.True(SubscriptionPlans.Find("zai")!.ChecksWithChat);
        Assert.Equal("Endpoint", SubscriptionPlans.Find("zai")!.RegionLabel);
        Assert.False(SubscriptionPlans.Find("kimi-code")!.ListsModels);
        Assert.True(SubscriptionPlans.Find("openai")!.ListsModels);
        Assert.True(SubscriptionPlans.Find("moonshot-api")!.ListsModels);
        Assert.True(SubscriptionPlans.Find("qwen-api")!.ListsModels);
        // Z.ai names the tools the Coding Plan may be used in, and Vision isn't one: the guide says so.
        Assert.Contains("Vision isn't on that list", SubscriptionPlans.Find("zai")!.TermsNote);
        Assert.Contains("Off-peak", SubscriptionPlans.Find("zai")!.TermsNote);
        Assert.Equal("A ChatGPT Plus or Pro subscription doesn't include API access — the API is billed separately at platform.openai.com.",
            SubscriptionPlans.Find("openai")!.Note);
        Assert.Equal("https://z.ai/subscribe", SubscriptionPlans.Find("zai")!.SubscribeUrl);
    }

    [Fact]
    public void EveryPlanIsAHostedServiceAndNotPrivate()
    {
        foreach (var plan in SubscriptionPlans.All)
            foreach (var region in plan.Regions)
            {
                var route = plan.Route(region.Id, plan.Recommended.Id);
                Assert.False(route.IsSelfHosted, region.BaseUrl);
                Assert.False(route.IsPrivateRoute, region.BaseUrl);
                Assert.Equal(region.BaseUrl, route.BaseUrl);
                Assert.True(route.NeedsApiKey);
            }
        Assert.Equal(ProviderKind.OpenAI, SubscriptionPlans.Find("openai")!.Route(null, "gpt-5").Kind);
    }

    [Fact]
    public void OnlyAlibabasPlansAreInteractiveOnly()
    {
        Assert.Equal(["qwen-coding", "qwen-token"], SubscriptionPlans.All.Where(p => p.InteractiveOnly).Select(p => p.Id));
        Assert.Contains("interactive", SubscriptionPlans.Find("qwen-coding")!.TermsNote);
        Assert.Contains("interactive", SubscriptionPlans.Find("qwen-token")!.TermsNote);
        var plan = SubscriptionPlans.Find("qwen-coding")!;
        var route = plan.Route("intl", "qwen3.7-plus");
        Assert.True(route.IsInteractiveOnly);
        Assert.Equal("Qwen — Alibaba Cloud Coding Plan", route.Name);
        Assert.Equal("Qwen — Alibaba Cloud Coding Plan (China)", plan.Route("china", "qwen3.7-plus").Name);
        Assert.Null(SubscriptionPlans.Find("qwen-api")!.Route(null, "qwen3.7-plus").InteractiveOnly);
        var token = SubscriptionPlans.Find("qwen-token")!;
        Assert.True(token.IsSubscription);
        Assert.False(token.ListsModels);
        Assert.Equal("sk-sp-", token.KeyPrefix);
        Assert.True(token.Route("intl", "qwen4-max").InteractiveOnly);
        Assert.Equal("Qwen Token Plan", token.Route("intl", "qwen4-max").Name);
    }

    /// <summary>Alibaba sells the Coding Plan on one site internationally and another in China: each region says its own, and
    /// the Token Plan subscribes on its own key page (so the guide shows no second button).</summary>
    [Fact]
    public void EachRegionSaysWhereItSubscribes()
    {
        var qwen = SubscriptionPlans.Find("qwen-coding")!;
        Assert.Null(qwen.SubscribeUrl);
        Assert.Equal("https://common-buy-intl.alibabacloud.com/coding-plan/", qwen.Region("intl").SubscribePage);
        Assert.Equal("https://bailian.console.aliyun.com/cn-beijing/subscription/coding-plan", qwen.Region("china").SubscribePage);
        Assert.Equal("Coding Plan", qwen.Region("intl").KeyPageLabel);
        Assert.Contains("common-buy-intl.alibabacloud.com/coding-plan", qwen.KeySteps[1]);
        var token = SubscriptionPlans.Find("qwen-token")!;
        Assert.Equal(token.DefaultRegion.KeyPage, token.SubscribeUrl);
        Assert.Equal("Token Plan ▸ Personal", token.DefaultRegion.KeyPageLabel);
        var zai = SubscriptionPlans.Find("zai")!;
        Assert.Equal("Coding Plan ▸ Personal (or Team)", zai.Region("chinaCoding").KeyPageLabel);
        Assert.Equal("API Keys (a team plan's are under Coding Plan ▸ Team)", zai.Region("coding").KeyPageLabel);
        Assert.Equal("API Keys", zai.Region("general").KeyPageLabel);
        Assert.Equal("API Keys (up to 5)", SubscriptionPlans.Find("kimi-code")!.Region("china").KeyPageLabel);
        Assert.Equal("Model Access Keys", SubscriptionPlans.Find("digitalocean")!.DefaultRegion.KeyPageLabel);
    }

    [Fact]
    public void ARouteKeepsAKnownContextWindow()
    {
        Assert.Equal(1_000_000, SubscriptionPlans.Find("zai")!.Route("coding", "glm-5.3").ContextWindow);
        Assert.Equal(1_000_000, SubscriptionPlans.Find("zai")!.Route("coding", "glm-5.4").ContextWindow);
        Assert.Equal(1_048_576, SubscriptionPlans.Find("kimi-code")!.Route("intl", "k3.1-pro").ContextWindow);
        // K2.7 Code HighSpeed: 262,144 (kimi.com/code/docs, 2026-12-23), so its chats aren't budgeted at the 32K default.
        Assert.Equal(262_144, SubscriptionPlans.Find("kimi-code")!.Route("intl", "kimi-for-coding-highspeed").ContextWindow);
        // Every Kimi Code model's window is known from its id alone too, for a route typed by hand.
        Assert.All(SubscriptionPlans.Find("kimi-code")!.Models, m => Assert.Equal(m.Context, FallbackContextWindow.Limit(m.Id)));
    }

    /// <summary>Fireworks AI and DigitalOcean: hosts of open models billed per token, their lists read live, every preset's
    /// window known — and the gauge finds the same window from the id alone.</summary>
    [Fact]
    public void FireworksAndDigitalOceanListTheirModelsWithKnownWindows()
    {
        foreach (var id in new[] { "fireworks", "digitalocean", "deepseek" })
        {
            var plan = SubscriptionPlans.Find(id)!;
            Assert.True(plan.ListsModels, id);
            Assert.False(plan.IsSubscription, id);
            Assert.False(plan.InteractiveOnly, id);
            foreach (var model in plan.Models)
            {
                Assert.NotNull(model.Context);
                Assert.Equal(model.Context, FallbackContextWindow.Limit(model.Id));
            }
            Assert.False(plan.Route(null, plan.Recommended.Id).IsPrivateRoute, id);
        }
        var fireworks = SubscriptionPlans.Find("fireworks")!.Models.Select(m => m.Id).ToList();
        Assert.All(fireworks, id => Assert.StartsWith("accounts/fireworks/models/", id));
        // gpt-oss-120b left Fireworks' serverless list; Kimi K3.1 Pro and DeepSeek V4.1 Flash joined it.
        Assert.DoesNotContain("accounts/fireworks/models/gpt-oss-120b", fireworks);
        Assert.True(fireworks.IndexOf("accounts/fireworks/models/kimi-k3p1-pro") < fireworks.IndexOf("accounts/fireworks/models/kimi-k3"));
        Assert.Contains("accounts/fireworks/models/deepseek-v4p1-flash-1214", fireworks);
        Assert.Equal("Fireworks AI", SubscriptionPlans.Find("fireworks")!.Route(null, fireworks[0]).Name);
        Assert.Equal("DigitalOcean", SubscriptionPlans.Find("digitalocean")!.Route(null, "glm-5.3").Name);
        Assert.Equal(1_048_576, FallbackContextWindow.Limit("accounts/deepseek-ai/models/deepseek-v4p1-flash"));
        Assert.Equal(65_536, FallbackContextWindow.Limit("deepseek-r1:14b")); // older DeepSeek windows are unchanged
    }

    /// <summary>The saved route carries only the model's id once a window goes back to Auto: the gauge must find the same
    /// window from it.</summary>
    [Fact]
    public void EveryModelWithAKnownWindowHasItInTheFallbackTableToo()
    {
        foreach (var plan in SubscriptionPlans.All)
        {
            Assert.Equal(plan.Models.Count, plan.Models.Select(m => m.Id).Distinct().Count());
            foreach (var model in plan.Models.Where(m => m.Context is not null))
                Assert.True(model.Context == FallbackContextWindow.Limit(model.Id), $"{plan.Id} {model.Id}: {model.Context} vs {FallbackContextWindow.Limit(model.Id)}");
        }
    }

    /// <summary>Fireworks and DigitalOcean list embedding, speech and image models too: those are left out, the plan's own come
    /// first, and a key that can use nothing that chats gets the plan's own list. Every other listed plan puts its own first
    /// too.</summary>
    [Fact]
    public void ListsPutKnownModelsFirstAndDropWhatDoesntChat()
    {
        const string fw = "accounts/fireworks/models/";
        var fireworks = SubscriptionPlans.Find("fireworks")!;
        Assert.Equal([fw + "glm-5p3", fw + "kimi-k3", fw + "llama-v3p1-8b-instruct"],
            SubscriptionPlans.Offered(fireworks, [fw + "llama-v3p1-8b-instruct", fw + "nomic-embed-text-v1.5", fw + "kimi-k3", fw + "flux-1-dev-fp8", fw + "glm-5p3", fw + "whisper-v3"]));
        var digitalOcean = SubscriptionPlans.Find("digitalocean")!;
        var offered = SubscriptionPlans.Offered(digitalOcean, ["anthropic-claude-opus-5.5", "openai-gpt-oss-120b", "glm-5.3"]);
        Assert.Equal(["glm-5.3", "openai-gpt-oss-120b", "anthropic-claude-opus-5.5"], offered);
        Assert.Equal(1_000_000, digitalOcean.Models.First(m => m.Id == offered[0]).Context);
        Assert.Equal("glm-5.3", SubscriptionPlans.Offered(digitalOcean, null)[0]); // without a list, the plan's own models
        Assert.Equal(fireworks.Models.Select(m => m.Id), SubscriptionPlans.Offered(fireworks, [fw + "nomic-embed-text-v1.5"]));
        Assert.Equal(["kimi-k3.1-pro", "kimi-k3", "moonshot-v1"], SubscriptionPlans.Offered(SubscriptionPlans.Find("moonshot-api")!, ["moonshot-v1", "kimi-k3", "kimi-k3.1-pro"]));
        Assert.Equal("k3.1-pro", SubscriptionPlans.Offered(SubscriptionPlans.Find("kimi-code")!, ["whatever"])[0]); // its /models isn't relied on
        Assert.Equal(["deepseek-v4-pro", "deepseek-flash"], SubscriptionPlans.Offered(SubscriptionPlans.Find("deepseek")!, ["deepseek-flash", "deepseek-v4-pro"]));
        Assert.Equal(["qwen3.7-plus"], SubscriptionPlans.Offered(SubscriptionPlans.Find("qwen-api")!, null));
        var openai = SubscriptionPlans.Offered(SubscriptionPlans.Find("openai")!, ["gpt-4.1", "gpt-5.2", "whisper-1", "text-embedding-3-large"]);
        Assert.Equal(["gpt-5.2", "gpt-4.1"], openai);
        Assert.True(SubscriptionPlans.IsChatModel(fw + "glm-5p3"));
        Assert.False(SubscriptionPlans.IsChatModel("Qwen3-Reranker-8B"));
    }

    [Fact]
    public void DeepSeekHasAnApiAndSaysItHasNoPlan()
    {
        var deepSeek = SubscriptionPlans.Find("deepseek")!;
        Assert.False(deepSeek.IsSubscription);
        Assert.True(deepSeek.ListsModels);
        Assert.False(deepSeek.InteractiveOnly);
        Assert.Contains("no subscription", deepSeek.Summary);
        Assert.Contains("off-peak", deepSeek.TermsNote);
        Assert.Contains("01:00–04:00 and 06:00–10:00 UTC", deepSeek.TermsNote);
        // What it costs, dated, with where to find today's (api-docs.deepseek.com/quick_start/pricing, 2026-12-23).
        Assert.Contains("V4.1 Flash $0.30 in and $1.20 out", deepSeek.Note);
        Assert.Contains("V4 Pro $1.32 in and $3.96 out", deepSeek.Note);
        Assert.Contains("December 2026", deepSeek.Note);
        Assert.Contains("api-docs.deepseek.com/quick_start/pricing", deepSeek.Note);
        // DeepSeek sells no coding plan, so there is no plan entry for one.
        Assert.Equal(["deepseek"], SubscriptionPlans.All.Where(p => p.Provider == "DeepSeek").Select(p => p.Id));
        Assert.Same(deepSeek, SubscriptionPlans.Find("deepseek-api")); // Vision for macOS's id
        Assert.Equal(1_048_576, deepSeek.Recommended.Context);
    }

    [Theory]
    [InlineData("qwen-coding", "sk-sp-abc123", null)]
    [InlineData("qwen-coding", "sk-abc123", "pay-as-you-go")]
    [InlineData("qwen-coding", "sk-abc123", "A Coding Plan key starts with sk-sp-")]
    [InlineData("qwen-coding", "nope", "start with sk-sp-")]
    [InlineData("qwen-token", "sk-abc123", "Token Plan key starts with sk-sp-")]
    [InlineData("qwen-token", "sk-sp-abc123", null)]
    [InlineData("qwen-api", "sk-sp-abc123", "Coding Plan or Token Plan key")]
    [InlineData("qwen-api", "sk-sp-abc123", "“Qwen — Alibaba Cloud Token Plan”")]
    [InlineData("qwen-api", "sk-abc123", null)]
    [InlineData("fireworks", "fpk_abc123", "Fire Pass")]
    [InlineData("fireworks", "fw_abc123", null)]
    [InlineData("digitalocean", "sk-do-abc123", null)]
    [InlineData("openai", "sk-proj abc", "space")]
    [InlineData("openai", "", null)]
    public void RecognisableKeyMistakesGetAHint(string id, string key, string? hint)
    {
        var mistake = SubscriptionPlans.Find(id)!.KeyMistake(key);
        if (hint is null) Assert.Null(mistake);
        else Assert.Contains(hint, mistake);
    }

    [Fact]
    public void TheNewestGptChatModelIsRecommended()
    {
        Assert.Equal("gpt-5.2", SubscriptionPlans.RecommendOpenAiModel(
            ["gpt-4o", "gpt-4o-mini", "gpt-5", "gpt-5.1", "gpt-5.2-mini", "gpt-5.2", "gpt-5.2-2025-12-11", "gpt-5.2-pro", "gpt-image-1",
             "gpt-4o-realtime-preview", "o3", "text-embedding-3-large", "gpt-5.3-codex", "gpt-oss-120b", "whisper-1"]));
        Assert.Equal("gpt-4.1", SubscriptionPlans.RecommendOpenAiModel(["gpt-4o", "gpt-4.1-mini", "gpt-4.1", "gpt-3.5-turbo"]));
        Assert.Equal("gpt-5.2-2025-12-11", SubscriptionPlans.RecommendOpenAiModel(["gpt-5.2-2025-12-11", "gpt-5.2-mini"]));
        Assert.Null(SubscriptionPlans.RecommendOpenAiModel(["o3", "whisper-1", "dall-e-3"]));
    }

    [Fact]
    public void PlanHostsAreHostedForThinkingAndFleetGrouping()
    {
        foreach (var url in new[] { "https://api.z.ai/x", "https://open.bigmodel.cn/x", "https://api.kimi.ai/x", "https://www.kimi.com/x",
                     "https://api.moonshot.ai/x", "https://api.moonshot.cn/x", "https://dashscope.aliyuncs.com/x", "https://x.alibabacloud.com/y",
                     "https://inference.do-ai.run/v1", "https://api.fireworks.ai/inference/v1", "https://api.deepseek.com",
                     "https://token-plan.ap-southeast-1.maas.aliyuncs.com/compatible-mode/v1" })
            Assert.False(new ProviderProfile(ProviderKind.OpenAICompat, "p", url, "m").IsSelfHosted, url);
        // Two DigitalOcean routes are two servers to the subagent pool, not one machine serving one model at a time.
        var first = SubagentRouteFacts.From(new ProviderProfile(ProviderKind.OpenAICompat, "DigitalOcean", "https://inference.do-ai.run/v1", "glm-5.3"), enlisted: true);
        var second = SubagentRouteFacts.From(new ProviderProfile(ProviderKind.OpenAICompat, "DigitalOcean copy", "https://inference.do-ai.run/v1", "kimi-k3"), enlisted: true);
        Assert.Equal("route:DigitalOcean|glm-5.3", SubagentPool.Machine(first));
        Assert.NotEqual(SubagentPool.Machine(first), SubagentPool.Machine(second));
        // The ones that were there before still are.
        Assert.False(new ProviderProfile(ProviderKind.OpenAI, "p", "https://api.openai.com/v1", "m").IsSelfHosted);
        Assert.True(new ProviderProfile(ProviderKind.OpenAICompat, "p", "https://192.168.1.42:11443/v1", "m").IsSelfHosted);
    }

    // MARK: - Z.ai, one plan with four endpoints

    [Fact]
    public void ZaiIsOnePlanWithFourEndpoints()
    {
        var zai = SubscriptionPlans.Find("zai")!;
        Assert.Same(zai, SubscriptionPlans.Find("zai-coding")); // the ids of earlier builds still find it
        Assert.Same(zai, SubscriptionPlans.Find("zai-api"));
        Assert.Equal(["Coding Plan", "General API", "China — Coding Plan", "China — General API"], zai.Regions.Select(r => r.Label));
        Assert.Equal(["GLM Coding Plan", "Z.ai API", "GLM Coding Plan (China)", "Z.ai API (China)"],
            zai.Regions.Select(r => zai.Route(r.Id, "glm-5.3").Name));
        Assert.Equal([true, false, true, false], zai.Regions.Select(r => r.IsSubscription == true));
        Assert.Equal("For a GLM Coding Plan subscription — Coding Plan keys work only here.", zai.DefaultRegion.Detail);
        Assert.Equal("coding", zai.DefaultRegion.Id);
        Assert.Contains("don't start with sk-", zai.KeyMistake("sk-abc123"));
        Assert.Null(zai.KeyMistake("0123abcd.EfGh"));
    }

    [Fact]
    public void ZaisModelListKeepsTheChatModels()
    {
        var zai = SubscriptionPlans.Find("zai")!;
        Assert.Equal(["glm-5.3", "glm-4.6", "glm-5.3-flash"],
            SubscriptionPlans.ChatModels(zai, ["glm-5.3", "embedding-3", "glm-4.6", "cogview-4", "glm-asr-2", "glm-5.3-flash", "glm-tts"]));
        Assert.Equal(zai.Models.Select(m => m.Id), SubscriptionPlans.ChatModels(zai, ["cogview-4"]));
        var openai = SubscriptionPlans.Find("openai")!;
        Assert.Equal(["a", "b"], SubscriptionPlans.ChatModels(openai, ["a", "b"]));
    }

    // MARK: - Retired models

    [Fact]
    public void RoutesOnRetiredModelsMoveToTheirReplacements()
    {
        var k3 = new ProviderProfile(ProviderKind.OpenAICompat, "Kimi Code", "https://api.kimi.ai/coding/v1/", "k3-256k") { ContextWindow = 262_144, ReasoningEffort = "high" };
        var k2 = new ProviderProfile(ProviderKind.OpenAICompat, "Moonshot", "https://api.moonshot.ai/v1", "kimi-k2.7-code");
        var coder = new ProviderProfile(ProviderKind.OpenAICompat, "Qwen", "https://coding-intl.dashscope.aliyuncs.com/v1", "qwen3-coder-plus");
        var fine = new ProviderProfile(ProviderKind.OpenAICompat, "Kimi Code (China)", "https://api.kimi.com/coding/v1", "k3.1-pro");
        // The same model id at an address that isn't a plan's is somebody's own server: left alone.
        var own = new ProviderProfile(ProviderKind.OpenAICompat, "Box", "http://10.0.0.5:8000/v1", "k3");

        var (routes, moves) = SubscriptionPlans.MovingOffRetiredModels([k3, k2, coder, fine, own]);
        Assert.Equal(["k3-256k", "kimi-k2.7-code", "qwen3-coder-plus"], moves.Select(m => m.From.Model));
        Assert.Equal(["k3.1-pro", "kimi-k3.1-pro", "qwen3.7-plus", "k3.1-pro", "k3"], routes.Select(r => r.Model));
        Assert.Equal(262_144, routes[0].ContextWindow);   // the window it had is kept: nothing says the account gets more now
        Assert.Equal(1_048_576, routes[1].ContextWindow); // one without takes the new model's, as the guide would save it
        Assert.Equal(1_000_000, routes[2].ContextWindow);
        Assert.Equal("high", routes[0].ReasoningEffort);   // everything else is kept
        Assert.Equal("Kimi Code|k3.1-pro", moves[0].To.RouteId); // the identity follows the model
        Assert.Equal("k3-256k", k3.Model); // the routes given are left as they were
        Assert.Empty(SubscriptionPlans.MovingOffRetiredModels([fine, own]).Moves);
        // A route already on the replacement under the same name keeps it; the retired one moves under a free name.
        var both = SubscriptionPlans.MovingOffRetiredModels([new ProviderProfile(ProviderKind.OpenAICompat, "Kimi Code (China)", "https://api.kimi.com/coding/v1", "k3"), fine]);
        Assert.Equal(["Kimi Code (China) 2|k3.1-pro", "Kimi Code (China)|k3.1-pro"], both.Routes.Select(r => r.RouteId));
        Assert.Equal(["Kimi Code (China)|k3"], both.Moves.Select(m => m.From.RouteId));
        Assert.Same(fine, both.Routes[1]); // the one that was there isn't touched
        // So do two retired models under one name (an earlier guide saved them so), past any number that is taken.
        ProviderProfile Twin(string name, string model) => new(ProviderKind.OpenAICompat, name, "https://api.kimi.ai/coding/v1", model);
        var twins = SubscriptionPlans.MovingOffRetiredModels([Twin("Kimi", "k3"), Twin("Kimi", "k3-256k"), Twin("Kimi 2", "k3.1-pro")]);
        Assert.Equal(["k3", "k3-256k"], twins.Moves.Select(m => m.From.Model));
        Assert.Equal(["Kimi|k3.1-pro", "Kimi 3|k3.1-pro", "Kimi 2|k3.1-pro"], twins.Routes.Select(r => r.RouteId));
        // Names that differ only in case share one key in Credential Manager, so they count as the same.
        Assert.Equal(["Kimi|k3.1-pro", "kimi 2|k3.1-pro"],
            SubscriptionPlans.MovingOffRetiredModels([Twin("Kimi", "k3"), Twin("kimi", "k3-256k")]).Routes.Select(r => r.RouteId));
        var gone = new ProviderProfile(ProviderKind.OpenAICompat, "Fireworks AI", "https://api.fireworks.ai/inference/v1", "accounts/fireworks/models/gpt-oss-120b");
        Assert.Equal("accounts/fireworks/models/glm-5p3-flash", SubscriptionPlans.MovingOffRetiredModels([gone]).Routes[0].Model);
        // A hand-edited settings file with no model on a plan's route: passed over, never a crash at launch.
        var blank = new ProviderProfile(ProviderKind.OpenAICompat, "Kimi Code", "https://api.kimi.ai/coding/v1", "k3") { Model = null! };
        Assert.Empty(SubscriptionPlans.MovingOffRetiredModels([blank]).Moves);
    }

    /// <summary>The window a moved route ends up with: its own when it had one, else what is known — and on Kimi Code, where
    /// 256K or 1M depends on the membership, never 1M without a word from the user or the server.</summary>
    [Theory]
    [InlineData("k3", 100_000, null, 100_000)]   // the user's own figure
    [InlineData("k3-256k", 262_144, null, 262_144)]
    [InlineData("k3-256k", null, null, 262_144)] // what its name said
    [InlineData("k3", null, null, null)]         // left to what the server reports
    [InlineData("k3", null, "plus", 262_144)]
    [InlineData("k3", null, "ultra", 1_048_576)]
    [InlineData("k3-256k", null, "ultra", 1_048_576)]
    public void AMovedKimiRouteIsntGivenAWindowItMayNotHave(string model, int? window, string? tier, int? expected)
    {
        var route = new ProviderProfile(ProviderKind.OpenAICompat, "Kimi Code", "https://api.kimi.ai/coding/v1", model) { ContextWindow = window, PlanTier = tier };
        var moved = Assert.Single(SubscriptionPlans.MovingOffRetiredModels([route]).Routes);
        Assert.Equal("k3.1-pro", moved.Model);
        Assert.Equal(expected, moved.ContextWindow);
        Assert.Equal(tier, moved.PlanTier);
    }

    /// <summary>What the app says about it: every route that moved, from what to what, a window it kept, the name it had to
    /// take — and nothing when none moved.</summary>
    [Fact]
    public void MovedRoutesAreSaidInPlainWords()
    {
        static string? Notice(params ProviderProfile[] routes) => SubscriptionPlans.RetiredModelNotice(SubscriptionPlans.MovingOffRetiredModels(routes).Moves);
        static ProviderProfile Kimi(string model, int? window = null) => new(ProviderKind.OpenAICompat, "Kimi Code", "https://api.kimi.ai/coding/v1", model) { ContextWindow = window };
        Assert.Null(Notice());
        Assert.Null(Notice(Kimi("k3.1-pro")));
        Assert.Equal("A model you use is being retired by its service: “Kimi Code” moved from k3-256k to k3.1-pro, keeping its 256K context window. "
                     + "Its key and chats came along. Kimi K3.1 Pro always thinks: the thinking setting picks how much.", Notice(Kimi("k3-256k", 262_144)));
        Assert.Contains("keeping its 97K context window", Notice(Kimi("k3", 100_000)));
        Assert.DoesNotContain("context window", Notice(Kimi("k3")));
        var fireworks = new ProviderProfile(ProviderKind.OpenAICompat, "Fireworks AI", "https://api.fireworks.ai/inference/v1", "accounts/fireworks/models/gpt-oss-120b");
        Assert.Equal("A model you use is being retired by its service: “Fireworks AI” moved from gpt-oss-120b to glm-5p3-flash. Its key and chats came along.", Notice(fireworks));
        var several = Notice(Kimi("k3"), Kimi("k3-256k"), fireworks);
        Assert.StartsWith("Models you use are being retired by their services: “Kimi Code” moved from k3 to k3.1-pro; “Kimi Code” moved from k3-256k to k3.1-pro as “Kimi Code 2”, keeping", several);
        Assert.Contains("Their keys and chats came along.", several);
    }

    [Fact]
    public void EveryReplacementIsAModelItsPlanServes()
    {
        foreach (var (planId, moves) in SubscriptionPlans.RetiredModels)
        {
            var plan = SubscriptionPlans.Find(planId);
            Assert.NotNull(plan);
            var served = plan.Models.Select(m => m.Id).ToHashSet();
            foreach (var (old, next) in moves)
            {
                Assert.True(served.Contains(next), $"{planId}: {next} (for {old}) isn't in the plan's list");
                Assert.False(served.Contains(old), $"{planId}: {old} is still offered");
            }
        }
    }

    [Fact]
    public void VisionSaysWhoItIsHonestly()
    {
        Assert.Matches(@"^Vision/[0-9A-Za-z.\-]+ \(Windows\)$", OpenAiClient.UserAgent);
        Assert.DoesNotContain("claude", OpenAiClient.UserAgent, StringComparison.OrdinalIgnoreCase);
    }

    // MARK: - Friendly errors

    [Fact]
    public void RefusalsAreExplainedInPlainWords()
    {
        var kimi = SubscriptionPlans.Find("kimi-code")!;
        var zai = SubscriptionPlans.Find("zai")!;
        Assert.Equal("Z.ai didn't accept the key (HTTP 401).", SubscriptionPlans.ExplainError(zai, zai.Region("chinaCoding"), 401, "{}"));
        Assert.Equal("The key wasn't accepted — check it's a Kimi Code (subscription) key for the International region.",
            SubscriptionPlans.ExplainError(kimi, kimi.DefaultRegion, 401, "invalid key"));
        // A plan with one region doesn't talk about regions.
        var fireworks = SubscriptionPlans.Find("fireworks")!;
        Assert.Equal("The key wasn't accepted — check it's a Fireworks AI — pay-as-you-go API key.",
            SubscriptionPlans.ExplainError(fireworks, fireworks.DefaultRegion, 401, ""));
        var digitalOcean = SubscriptionPlans.Find("digitalocean")!;
        Assert.Equal("DigitalOcean — Gradient AI serverless inference says the account's balance has run out (402). Top it up, then try again.",
            SubscriptionPlans.ExplainError(digitalOcean, digitalOcean.DefaultRegion, 402, "Insufficient Balance"));
        // DeepSeek's own explanation still comes first.
        var deepSeek = SubscriptionPlans.Find("deepseek")!;
        Assert.StartsWith("The DeepSeek account has no balance left",
            SubscriptionPlans.ExplainError(deepSeek, deepSeek.DefaultRegion, 402, """{"error":{"message":"Insufficient Balance","type":"unknown_error","param":null,"code":"invalid_request_error"}}"""));
        // A Coding Plan key on the General API: the 429 that used to read "usage limit used up".
        Assert.StartsWith("Z.ai says this account has no balance on the General API (1113). If this is a GLM Coding Plan key, switch the endpoint to Coding Plan",
            SubscriptionPlans.ExplainError(zai, zai.Region("general"), 429, """{"error":{"code":"1113","message":"Insufficient balance or no resource package. Please recharge."}}"""));
        Assert.Equal("The plan's usage limit is used up for now. Try again later, or check your plan's usage page.",
            SubscriptionPlans.ExplainError(zai, zai.DefaultRegion, 429, ""));
        var agents = SubscriptionPlans.ExplainError(kimi, kimi.DefaultRegion, 403, """{"error":{"message":"Kimi For Coding is only available for Coding Agents"}}""");
        Assert.Contains("only works with certain coding agents", agents);
        Assert.Contains("Moonshot (Kimi) pay-as-you-go API", agents);
    }
}
