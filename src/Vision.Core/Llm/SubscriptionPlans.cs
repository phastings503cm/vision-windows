using System.Globalization;
using System.Text.RegularExpressions;

namespace Vision.Core;

// MARK: - Subscription and API plans
//
// The hosted plans the "Connect a subscription plan" guide knows how to set up: GLM (Z.ai), Kimi (Kimi Code and the Kimi
// Platform, formerly Moonshot), OpenAI, Qwen (Alibaba Cloud), DeepSeek, Anthropic's API with a key, and two hosts of open
// models billed per token — Fireworks AI and DigitalOcean's Gradient AI serverless inference. Each says where its API is (per
// region), where to get a key and how, what the key looks like, which models to offer, and what its terms say. Researched
// October 2026 (DeepSeek and Anthropic on 2026-10-19: api-docs.deepseek.com; Anthropic's models overview); Fireworks AI and
// DigitalOcean December 2026, as Vision for macOS 0.22 (PlanCatalog.swift); Kimi and DeepSeek brought up to date on
// 2026-12-15 (kimi.com/code/docs, platform.kimi.ai, api-docs.deepseek.com).

/// <summary>Where a plan is served: its API address and the page that hands out keys. For Z.ai the "regions" are its four
/// endpoints: <paramref name="RouteName"/> names the saved route, <paramref name="Detail"/> is the line under the picker, and
/// <paramref name="IsSubscription"/> says whether a subscription is needed there. <paramref name="FormerRouteNames"/>: what
/// earlier versions named the route (Kimi Code's "Kimi Code (subscription)"), so running the guide again still replaces it.</summary>
public sealed record PlanRegion(string Id, string Label, string BaseUrl, string KeyPage, string? KeyPageLabel = null,
                                string? RouteName = null, string? Detail = null, bool? IsSubscription = null,
                                IReadOnlyList<string>? FormerRouteNames = null);

/// <summary>A model a plan offers, with its context window when known.</summary>
public sealed record PlanModel(string Id, string? Note = null, int? Context = null);

/// <summary>A membership tier of a plan (Kimi Code's Plus, Pro, Max and Ultra): the same address and key, a different quota and
/// set of models. <paramref name="Price"/> and <paramref name="Quota"/> are shown under the choice; <paramref name="Models"/>
/// (the recommended first) are the ones the tier can use, with the context window it gets for each.</summary>
public sealed record PlanTier(string Id, string Label, string Price, string Quota, IReadOnlyList<PlanModel> Models)
{
    /// <summary>"$39 a month, or $31 a month billed yearly (¥199 in China) · 2× Plus's agent credits".</summary>
    public string Detail => $"{Price} · {Quota}";
}

/// <summary>One plan. <see cref="Models"/> starts with the recommended model.</summary>
public sealed record SubscriptionPlan
{
    public required string Id { get; init; }
    /// <summary>"Z.ai", "Kimi", "OpenAI", "Alibaba Cloud".</summary>
    public required string Provider { get; init; }
    /// <summary>What the guide calls it: "Z.ai — GLM Coding Plan".</summary>
    public required string Name { get; init; }
    /// <summary>What a sentence calls it ("Your Kimi Code key"): <see cref="Name"/>, unless that is a card title that would
    /// read badly in one.</summary>
    public string ShortName { get => _shortName ?? Name; init => _shortName = value; }
    private readonly string? _shortName;
    /// <summary>One line under the name on the plan's card.</summary>
    public required string Summary { get; init; }
    public required IReadOnlyList<PlanRegion> Regions { get; init; }
    /// <summary>Numbered steps to get a key ("it's shown only once" included where it applies).</summary>
    public required IReadOnlyList<string> KeySteps { get; init; }
    /// <summary>What a key looks like.</summary>
    public required string KeyHint { get; init; }
    /// <summary>Preset models (the first is recommended); used when <c>/models</c> isn't available.</summary>
    public required IReadOnlyList<PlanModel> Models { get; init; }
    /// <summary>The plan's <c>/models</c> is expected to work (otherwise the guide checks the key with a one-token reply).</summary>
    public bool ListsModels { get; init; }
    /// <summary>Where to subscribe, for plans that need a subscription.</summary>
    public string? SubscribeUrl { get; init; }
    /// <summary>What the plan's terms say, in a sentence (shown with the key steps).</summary>
    public string? TermsNote { get; init; }
    /// <summary>Anything else worth knowing before using it.</summary>
    public string? Note { get; init; }
    /// <summary>Keys start with this (the Qwen Coding Plan's sk-sp-).</summary>
    public string? KeyPrefix { get; init; }
    /// <summary>The plan's terms allow only interactive use: the route is made interactive-only.</summary>
    public bool InteractiveOnly { get; init; }
    /// <summary>A monthly subscription (Kimi Code, the Qwen Coding Plan, Z.ai's plan) rather than pay-as-you-go: a subagent
    /// server on it costs nothing more per task (a region may say otherwise: <see cref="PlanRegion.IsSubscription"/>). The
    /// same values as Vision for macOS.</summary>
    public bool IsSubscription { get; init; }
    /// <summary>What the guide calls the choice between regions: "Region", or "Endpoint" (Z.ai).</summary>
    public string RegionLabel { get; init; } = "Region";
    /// <summary>Checking the key takes a one-token reply even when /models answers (Z.ai lists models for any valid key, on any
    /// endpoint, while only the right endpoint can chat).</summary>
    public bool ChecksWithChat { get; init; }
    /// <summary>Membership tiers (Kimi Code), cheapest first: which one decides the models offered and their context windows.
    /// Empty for a plan without tiers.</summary>
    public IReadOnlyList<PlanTier> Tiers { get; init; } = [];
    /// <summary>What the guide calls the choice between tiers.</summary>
    public string TierLabel { get; init; } = "Membership";
    public ProviderKind Kind { get; init; } = ProviderKind.OpenAICompat;

    public PlanRegion DefaultRegion => Regions[0];
    public PlanModel Recommended => Models[0];
    public bool HasRegions => Regions.Count > 1;
    public bool HasTiers => Tiers.Count > 0;
    /// <summary>The tier the guide starts on: the cheapest, whose models every tier can use.</summary>
    public PlanTier? DefaultTier => HasTiers ? Tiers[0] : null;

    public PlanRegion Region(string? id) => Regions.FirstOrDefault(r => r.Id == id) ?? DefaultRegion;

    /// <summary>The tier <paramref name="id"/> ("pro"), or null when the plan has no such tier.</summary>
    public PlanTier? Tier(string? id) => Tiers.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The models <paramref name="tier"/> can use (the recommended first); every preset when the tier isn't known.</summary>
    public IReadOnlyList<PlanModel> ModelsFor(string? tier) => Tier(tier)?.Models ?? Models;

    /// <summary>The name of the route the guide saves for this plan in <paramref name="region"/>.</summary>
    public string RouteName(string? region)
    {
        var where = Region(region);
        return where.RouteName ?? (HasRegions && where.Id != DefaultRegion.Id ? $"{Name} ({where.Label})" : Name);
    }

    /// <summary>The route the guide saves for this plan in <paramref name="region"/> with <paramref name="model"/> (and, on a
    /// tiered plan, <paramref name="tier"/>, remembered on the route). Hosted, so not private (the user may change that); a
    /// known context window — the tier's, when it has one — is set so long chats are budgeted against the real window.</summary>
    public ProviderProfile Route(string? region, string model, string? tier = null)
    {
        var where = Region(region);
        var chosenTier = Tier(tier);
        return new ProviderProfile(Kind, RouteName(region), where.BaseUrl, model)
        {
            ContextWindow = (ModelsFor(chosenTier?.Id).FirstOrDefault(m => m.Id == model) ?? Models.FirstOrDefault(m => m.Id == model))?.Context,
            InteractiveOnly = InteractiveOnly ? true : null,
            PlanTier = chosenTier?.Id,
        };
    }

    /// <summary>The saved route that a new one for <paramref name="model"/> in <paramref name="region"/> takes the place of (a
    /// new key for the same plan and model, say): the one with the same id, else one saved under a name the region's route
    /// had before (<see cref="PlanRegion.FormerRouteNames"/>). Null when there is none.</summary>
    public ProviderProfile? SavedRoute(IEnumerable<ProviderProfile> routes, string? region, string model)
    {
        var list = routes.ToList();
        var id = $"{RouteName(region)}|{model}";
        if (list.FirstOrDefault(p => p.RouteId == id) is { } same) return same;
        var former = Region(region).FormerRouteNames ?? [];
        return list.FirstOrDefault(p => p.Model == model && former.Contains(p.Name, StringComparer.Ordinal));
    }

    /// <summary>The tier the user's saved routes on this plan were set up for — the primary's when it is on this plan, else
    /// the first one that says — so running the guide again starts on the membership they have, not the cheapest. Null on a
    /// plan without tiers, or when no saved route says.</summary>
    public string? SavedTier(IEnumerable<ProviderProfile> routes, string? primaryRouteId)
    {
        if (!HasTiers) return null;
        var mine = routes.Where(p => Tier(p.PlanTier) is not null && Regions.Any(r => SwapperConnection.SameBase(r.BaseUrl, p.BaseUrl))).ToList();
        return Tier((mine.FirstOrDefault(p => p.RouteId == primaryRouteId) ?? mine.FirstOrDefault())?.PlanTier)?.Id;
    }

    /// <summary>A mistake in a pasted key that can be named: the wrong kind of key for this plan. Null when it looks fine.</summary>
    public string? KeyMistake(string key)
    {
        var trimmed = key.Trim();
        if (trimmed.Length == 0) return null;
        if (trimmed.Any(char.IsWhiteSpace)) return "The key has a space or a line break in it — copy it again, just the key.";
        // DeepSeek and Anthropic: Vision for macOS's words (PlanCatalog.keyMistake).
        if (Id == SubscriptionPlans.DeepSeek)
        {
            if (trimmed.StartsWith("sk-ant-", StringComparison.Ordinal))
                return "That's an Anthropic key. Choose “Anthropic API (Claude, with an API key)” for it, or copy a DeepSeek key from platform.deepseek.com/api_keys.";
            if (!trimmed.StartsWith("sk-", StringComparison.Ordinal)) return "DeepSeek keys start with sk-. Copy the key from platform.deepseek.com/api_keys.";
            return null;
        }
        if (Id == SubscriptionPlans.Anthropic)
        {
            if (trimmed.StartsWith("sk-ant-oat", StringComparison.Ordinal))
                return "That's a Claude subscription sign-in token (sk-ant-oat…), not an API key. A Pro or Max subscription works through Claude Code; for the API, create a key at console.anthropic.com ▸ API Keys.";
            if (trimmed.StartsWith("sk-ant-admin", StringComparison.Ordinal))
                return "That's an Admin key — it manages the organization but can't send messages. Create a regular API key at console.anthropic.com ▸ API Keys.";
            if (!trimmed.StartsWith("sk-ant-", StringComparison.Ordinal)) return "Anthropic API keys start with sk-ant-. Copy one from console.anthropic.com ▸ API Keys.";
            return null;
        }
        if (KeyPrefix is { } prefix && !trimmed.StartsWith(prefix, StringComparison.Ordinal))
        {
            if (Id == SubscriptionPlans.QwenCoding && trimmed.StartsWith("sk-", StringComparison.Ordinal))
                return "That's a pay-as-you-go Model Studio key (it starts with sk-). The Coding Plan has its own key, starting with sk-sp-, on the Coding Plan page.";
            return $"Keys for this plan start with {prefix}. Check you copied the right one.";
        }
        if (Id == SubscriptionPlans.QwenApi && trimmed.StartsWith("sk-sp-", StringComparison.Ordinal))
            return "That's a Coding Plan key (it starts with sk-sp-). Choose \"Qwen — Alibaba Cloud Coding Plan\" for it, or use a pay-as-you-go key here.";
        if (Id == SubscriptionPlans.Zai && trimmed.StartsWith("sk-", StringComparison.Ordinal))
            return "That looks like another service's key. Z.ai keys come from z.ai (or open.bigmodel.cn) and don't start with sk-.";
        return null;
    }
}

public static partial class SubscriptionPlans
{
    /// <summary>Z.ai (GLM): one plan, four endpoints (Coding Plan, General API, and both in China).</summary>
    public const string Zai = "zai";
    /// <summary>Plan ids of earlier builds (a Coding Plan and a pay-as-you-go plan), still understood by <see cref="Find"/>.</summary>
    public const string ZaiCoding = "zai-coding";
    public const string ZaiApi = "zai-api";
    public const string KimiCode = "kimi-code";
    public const string MoonshotApi = "moonshot-api";
    public const string OpenAi = "openai";
    public const string QwenCoding = "qwen-coding";
    public const string QwenApi = "qwen-api";
    public const string DeepSeek = "deepseek";
    public const string Anthropic = "anthropic";
    public const string Fireworks = "fireworks";
    public const string DigitalOcean = "digitalocean";

    public const string International = "intl";
    public const string China = "china";

    private const string ZaiKeys = "https://z.ai/manage-apikey/apikey-list";
    private const string BigModelKeys = "https://open.bigmodel.cn/usercenter/apikeys";

    public static IReadOnlyList<SubscriptionPlan> All { get; } =
    [
        // Z.ai (GLM): one provider, four endpoints. A GLM Coding Plan key works only on the Coding Plan endpoint (on the
        // General API it gets 1113 "Insufficient balance"); a key made at open.bigmodel.cn works only on the China endpoints.
        // Models from docs.z.ai (2026-10-19): glm-5.3 (1M, always thinks: low/high/max), glm-5.2, glm-5.1, glm-5, glm-4.7,
        // glm-4.6 (text), glm-5.3-flash / -flashx (vision).
        new()
        {
            Id = Zai, IsSubscription = true, Provider = "Z.ai", Name = "Z.ai (GLM)",
            Summary = "GLM-5.3 and the other GLM models — with a GLM Coding Plan, or pay-as-you-go.",
            Regions = ZaiEndpoints.All.Select(e => new PlanRegion(e.RawValue(), e.Name(), e.BaseUrl(), e.IsChina() ? BigModelKeys : ZaiKeys,
                "API Keys", e.RouteName(), e.Detail(), e.IsCoding())).ToList(),
            SubscribeUrl = "https://z.ai/subscribe",
            KeySteps =
            [
                "Sign in at z.ai (open.bigmodel.cn in China).",
                "For the Coding Plan endpoint: subscribe to the GLM Coding Plan if you haven't yet (z.ai/subscribe). For the General API: add credit to the account.",
                "Open the API keys page — the button below does it.",
                "Create a new API key.",
                "Copy it. It's shown only once, so paste it into Vision straight away.",
            ],
            KeyHint = "A long string of letters and digits with a dot in the middle (not sk-…). A Coding Plan key works only on the Coding Plan endpoint.",
            Models =
            [
                new("glm-5.3", "1M context · always thinks", 1_000_000), new("glm-5.2"), new("glm-5.1"), new("glm-5"), new("glm-4.7"),
                new("glm-4.6"), new("glm-5.3-flash", "reads images"),
            ],
            ListsModels = true,
            ChecksWithChat = true,
            RegionLabel = "Endpoint",
            TermsNote = "Z.ai offers the GLM Coding Plan for use in coding tools; the General API is billed per token.",
            Note = "Coding Plan keys work only on the Coding Plan endpoint, and keys made at open.bigmodel.cn only on the China ones. If the check fails, Vision tries the key on the other endpoints and says which one it belongs to.",
        },
        // Kimi Code (kimi.com/code/docs, 2026-12-15): every Kimi membership — Plus, Pro, Max, Ultra — includes it, at the same
        // address with the same kind of key; the tier decides the quota and which models (the HighSpeed ones from Pro, K3.1 Pro's
        // 1M window from Pro). k3 and k3-256k retire on 2026-12-18 (KimiCodeRetirement moves saved routes to k3.1-pro). A
        // mistyped model id isn't refused: Kimi Code answers with K2.8 Preview, without thinking — so only known ids are offered.
        new()
        {
            Id = KimiCode, IsSubscription = true, Provider = "Kimi", Name = "Kimi Code — Plus, Pro, Max or Ultra membership", ShortName = "Kimi Code",
            Summary = "Kimi's coding membership: K3.1 Pro (1M context from Pro up) and K2.8 Preview. Ultra has 10× Plus's quota.",
            Regions =
            [
                new(International, "International", "https://api.kimi.ai/coding/v1", "https://www.kimi.com/code/console", RouteName: "Kimi Code",
                    FormerRouteNames: ["Kimi Code (subscription)"]),
                new(China, "China", "https://api.kimi.com/coding/v1", "https://www.kimi.com/code/console", RouteName: "Kimi Code (China)",
                    FormerRouteNames: ["Kimi Code (subscription) (China)"]),
            ],
            SubscribeUrl = "https://www.kimi.com/code/console",
            KeySteps =
            [
                "Sign in at kimi.com and choose a membership if you haven't yet — Plus, Pro, Max and Ultra all include Kimi Code.",
                "Open the Kimi Code console — the button below does it.",
                "Create an API key (you can have up to 5).",
                "Copy it. Each key is shown only once, so paste it into Vision straight away.",
            ],
            KeyHint = "A long string of letters and digits from the Kimi Code console. A Kimi Platform key doesn't work here.",
            // Every model, as Pro and above get them. Plus gets fewer, and K3.1 Pro with a smaller window: see Tiers.
            Models = KimiCodeModels(plus: false),
            Tiers =
            [
                new("plus", "Plus", "$19 a month, or $15 a month billed yearly (¥99 in China)", "the base agent credits", KimiCodeModels(plus: true)),
                new("pro", "Pro", "$39 a month, or $31 a month billed yearly (¥199 in China)", "2× Plus's agent credits", KimiCodeModels(plus: false)),
                new("max", "Max", "$99 a month, or $79 a month billed yearly (¥699 in China)", "5× Plus's agent credits", KimiCodeModels(plus: false)),
                new("ultra", "Ultra", "$199 a month, or $159 a month billed yearly (¥1,399 in China)", "10× Plus's agent credits", KimiCodeModels(plus: false)),
            ],
            TermsNote = "Kimi Code is for programming, in coding tools that identify themselves honestly — changing the User-Agent to pass as another tool breaks Kimi's terms. Vision identifies itself as Vision. To call Kimi from your own product, or for business use, Kimi points to the Kimi Platform.",
            Note = "Quota renews in a rolling 5-hour window, plus a monthly pool shared by Kimi on the web and in the app, Kimi Code and Kimi Claw. If Kimi says the plan is only for certain coding agents, use the Kimi Platform pay-as-you-go API instead.",
        },
        // The Kimi Platform (formerly Moonshot's open platform; console at platform.kimi.ai, platform.moonshot.cn in China; the
        // API addresses are unchanged), 2026-12-15: pay-as-you-go. The K2 series closed to new users on 2026-10-31 and retires
        // by the end of December 2026.
        new()
        {
            Id = MoonshotApi, Provider = "Kimi", Name = "Kimi Platform — pay-as-you-go API", ShortName = "Kimi Platform",
            Summary = "Kimi K3.1 Pro and K3 billed per token from prepaid credit, with no subscription (formerly the Moonshot platform).",
            Regions =
            [
                new(International, "International", "https://api.moonshot.ai/v1", "https://platform.kimi.ai/console/api-keys", RouteName: "Kimi Platform",
                    FormerRouteNames: ["Moonshot (Kimi) — pay-as-you-go API"]),
                new(China, "China", "https://api.moonshot.cn/v1", "https://platform.moonshot.cn/console/api-keys", RouteName: "Kimi Platform (China)",
                    FormerRouteNames: ["Moonshot (Kimi) — pay-as-you-go API (China)"]),
            ],
            KeySteps =
            [
                "Sign in at platform.kimi.ai (platform.moonshot.cn in China) and add credit.",
                "Open the API keys page — the button below does it.",
                "Create a new API key.",
                "Copy it. It's shown only once, so paste it into Vision straight away.",
            ],
            KeyHint = "Starts with sk-.",
            Models =
            [
                new("kimi-k3.1-pro", "K3.1 Pro · always thinks", 1_048_576),
                new("kimi-k3", "K3", 1_048_576),
            ],
            ListsModels = true,
            TermsNote = "Billed per token from prepaid credit. This is the API Kimi points to for your own products and for business use.",
            Note = "Keys only work in the region they were made in. The K2 models closed to new users on 31 October 2026 and retire by the end of December 2026.",
        },
        new()
        {
            Id = OpenAi, Provider = "OpenAI", Name = "OpenAI API",
            Summary = "OpenAI's GPT models, billed per token.",
            Regions = [new(International, "International", "https://api.openai.com/v1", "https://platform.openai.com/api-keys")],
            KeySteps =
            [
                "Sign in at platform.openai.com and add a payment method or credit.",
                "Open the API keys page — the button below does it.",
                "Create a new secret key.",
                "Copy it. It's shown only once, so paste it into Vision straight away.",
            ],
            KeyHint = "Starts with sk-.",
            Models = [new("gpt-5")],
            ListsModels = true,
            Kind = ProviderKind.OpenAI,
            Note = "A ChatGPT Plus or Pro subscription doesn't include API access — the API is billed separately at platform.openai.com.",
        },
        new()
        {
            Id = QwenCoding, IsSubscription = true, Provider = "Alibaba Cloud", Name = "Qwen — Alibaba Cloud Coding Plan",
            Summary = "Alibaba's coding subscription: Qwen3.7 Plus and other coding models, for use in coding tools.",
            Regions =
            [
                new(International, "International", "https://coding-intl.dashscope.aliyuncs.com/v1",
                    "https://modelstudio.console.alibabacloud.com/", "Model Studio console → Coding Plan"),
                new(China, "China", "https://coding.dashscope.aliyuncs.com/v1",
                    "https://bailian.console.aliyun.com/cn-beijing/subscription/coding-plan"),
            ],
            SubscribeUrl = "https://modelstudio.console.alibabacloud.com/",
            KeySteps =
            [
                "Sign in to Alibaba Cloud Model Studio (Bailian in China).",
                "Open the Coding Plan page and subscribe if you haven't yet.",
                "Create the Coding Plan's API key — it starts with sk-sp-.",
                "Copy it and paste it into Vision.",
            ],
            KeyHint = "Starts with sk-sp-. A key that starts with just sk- is a pay-as-you-go key, which doesn't work here.",
            KeyPrefix = "sk-sp-",
            Models =
            [
                new("qwen3.7-plus"), new("qwen3.6-plus"), new("qwen3-coder-plus"), new("qwen3-coder-next"),
                new("qwen3.5-plus"), new("kimi-k2.5"), new("glm-5"), new("MiniMax-M2.5"),
            ],
            InteractiveOnly = true,
            TermsNote = "Alibaba allows the Coding Plan only for interactive use in coding tools — not for automated scripts or unattended work. Vision won't run task lists on it.",
        },
        new()
        {
            Id = QwenApi, Provider = "Alibaba Cloud", Name = "Qwen — Model Studio pay-as-you-go",
            Summary = "Qwen models billed per token.",
            Regions =
            [
                new(International, "International", "https://dashscope-intl.aliyuncs.com/compatible-mode/v1",
                    "https://modelstudio.console.alibabacloud.com/", "Model Studio console → API Keys"),
                new(China, "China", "https://dashscope.aliyuncs.com/compatible-mode/v1", "https://bailian.console.aliyun.com/",
                    "Bailian console → API-KEY"),
            ],
            KeySteps =
            [
                "Sign in to Alibaba Cloud Model Studio (Bailian in China) and activate it.",
                "Open the API keys page (API-KEY in China) — the button below goes to the console.",
                "Create a new API key.",
                "Copy it and paste it into Vision.",
            ],
            KeyHint = "Starts with sk-.",
            Models = [new("qwen3.7-plus")],
            ListsModels = true,
            Note = "Billed per token.",
        },
        // DeepSeek (api-docs.deepseek.com, 2026-12-15): deepseek-flash is DeepSeek-V4.1-Flash-1214 (1M context, up to 384K output,
        // thinking on by default, reads images); deepseek-v4-pro is V4-Pro-0813 (1M, 384K output, text only); the legacy
        // deepseek-v4-flash ids are retired and served by Flash. OpenAI-compatible at the bare host. No subscription or coding
        // plan: pay-as-you-go from a prepaid balance. Per 1M tokens at peak (01:00–04:00 and 06:00–10:00 UTC, Monday to Friday;
        // off-peak is half): Flash $0.30 in / $1.20 out, V4 Pro $1.32 in / $3.96 out.
        new()
        {
            Id = DeepSeek, Provider = "DeepSeek", Name = "DeepSeek API",
            Summary = "DeepSeek-V4 Pro and V4.1 Flash on DeepSeek's own API, paid per token from a prepaid balance. DeepSeek has no subscription plan.",
            Regions = [new(International, "International", "https://api.deepseek.com", "https://platform.deepseek.com/api_keys", "API keys", RouteName: "DeepSeek")],
            KeySteps =
            [
                "Sign in at platform.deepseek.com and top up your balance (Top up).",
                "Open the API keys page — the button below does it.",
                "Create a new API key.",
                "Copy it. It's shown only once, so paste it into Vision straight away.",
            ],
            KeyHint = "Starts with sk-.",
            KeyPrefix = "sk-",
            Models =
            [
                new("deepseek-v4-pro", "V4 Pro · 1M context · up to 384K output · text", 1_048_576),
                new("deepseek-flash", "V4.1 Flash · 1M context · up to 384K output · reads images", 1_048_576),
            ],
            ListsModels = true,
            TermsNote = "Billed per token from the account's prepaid balance (top up at platform.deepseek.com); off-peak hours cost half. DeepSeek's servers are in China: the route isn't private, so Vision masks sensitive details before sending.",
            Note = "DeepSeek has no subscription or coding plan: its API is pay-as-you-go. Per million tokens at peak times, Flash costs $0.30 in and $1.20 out, V4 Pro $1.32 in and $3.96 out; off-peak costs half (peak is 01:00–04:00 and 06:00–10:00 UTC, Monday to Friday). The old deepseek-v4-flash names are answered by Flash. Fireworks AI and DigitalOcean also serve DeepSeek models per token.",
        },
        // Anthropic's API with a key (the Messages API). A Claude Pro/Max subscription is not an API key: it is used through the
        // official Claude Code app, never by lifting its sign-in.
        new()
        {
            Id = Anthropic, Provider = "Anthropic", Name = "Anthropic API (Claude, with an API key)",
            Summary = "Claude Opus, Fable, Sonnet and Haiku on Anthropic's own API — thinking, images, PDFs and prompt caching.",
            Regions = [new(International, "International", AnthropicClient.DefaultBaseUrl, "https://console.anthropic.com/settings/keys", "API Keys", RouteName: "Anthropic")],
            KeySteps =
            [
                "Sign in at console.anthropic.com and add credit or a payment method (Billing).",
                "Open the API Keys page — the button below does it.",
                "Create a key.",
                "Copy it. It's shown only once, so paste it into Vision straight away.",
            ],
            KeyHint = "Starts with sk-ant-api…",
            KeyPrefix = "sk-ant-",
            Models =
            [
                new("claude-opus-5-5", "Opus 5.5 · 1M context", 1_000_000),
                new("claude-fable-5-1", "Fable 5.1 · the most capable · 1M", 1_000_000),
                new("claude-sonnet-5-5", "Sonnet 5.5 · fast, capable · 1M", 1_000_000),
                new("claude-haiku-5-5", "Haiku 5.5 · fastest · 1M", 1_000_000),
            ],
            ListsModels = true,
            Kind = ProviderKind.Anthropic,
            TermsNote = "Billed per token at console.anthropic.com. A Claude Pro or Max subscription doesn't include API access — for a subscription, use Claude Code instead.",
        },
        // Fireworks AI (December 2026): open models on serverless inference, OpenAI-compatible at /inference/v1. Its model ids
        // carry the account path and a "p" for the dot ("accounts/fireworks/models/glm-5p3"); ModelFamilies reads them as the
        // models they are. /models is what the key may use today: Fireworks retires serverless models from time to time.
        new()
        {
            Id = Fireworks, Provider = "Fireworks AI", Name = "Fireworks AI — pay-as-you-go API",
            Summary = "Open models — Kimi, GLM, gpt-oss — on Fireworks' fast serverless inference, billed per token.",
            Regions = [new(International, "International", "https://api.fireworks.ai/inference/v1", "https://app.fireworks.ai/settings/users/api-keys", "API Keys", RouteName: "Fireworks AI")],
            KeySteps =
            [
                "Sign in at app.fireworks.ai and add a payment method or credit (Billing).",
                "Open the API Keys page — the button below does it.",
                "Create an API key.",
                "Copy it. It's shown only once, so paste it into Vision straight away.",
            ],
            KeyHint = "Usually starts with fw_.",
            Models =
            [
                new("accounts/fireworks/models/kimi-k3p1-pro", "Kimi K3.1 Pro · 1M context · reads images · always thinks", 1_048_576),
                new("accounts/fireworks/models/glm-5p3", "GLM-5.3 · 1M context · always thinks", 1_048_576),
                new("accounts/fireworks/models/glm-5p3-flash", "GLM-5.3 Flash · cheap"),
                new("accounts/fireworks/models/kimi-k3", "Kimi K3 · 1M context", 1_048_576),
                new("accounts/fireworks/models/gpt-oss-120b", "gpt-oss-120b", 131_072),
            ],
            ListsModels = true,
            TermsNote = "Billed per token. Fireworks retires serverless models from time to time, so Vision offers what /models lists today.",
        },
        // DigitalOcean's Gradient AI serverless inference (December 2026): open models and hosted OpenAI and Anthropic models
        // behind one OpenAI-compatible endpoint, with model access keys that can be limited to some models.
        new()
        {
            Id = DigitalOcean, Provider = "DigitalOcean", Name = "DigitalOcean — Gradient AI serverless inference",
            Summary = "Open models and hosted OpenAI and Anthropic models through one DigitalOcean endpoint, billed per token.",
            Regions = [new(International, "International", "https://inference.do-ai.run/v1", "https://cloud.digitalocean.com/model-studio/manage-keys", "Model Access Keys", RouteName: "DigitalOcean")],
            KeySteps =
            [
                "Sign in at cloud.digitalocean.com.",
                "Open Serverless Inference › Model Access Keys — the button below does it.",
                "Create a model access key (it can be limited to some models).",
                "Copy it. It's shown only once, so paste it into Vision straight away.",
            ],
            KeyHint = "A model access key (usually starts with sk-do-), made under Serverless Inference › Model Access Keys.",
            Models =
            [
                new("glm-5.3", "1M context", 1_000_000),
                new("kimi-k3", "1M context", 1_048_576),
                new("deepseek-v4.1-flash", "1M context", 1_048_576),
                new("qwen3.8-max", "1M context", 1_000_000),
                new("openai-gpt-oss-120b", "128K context", 128_000),
            ],
            ListsModels = true,
            TermsNote = "Billed per token to your DigitalOcean account. A model access key can be limited to some models — /models lists the ones it may use.",
        },
    ];

    /// <summary>Kimi Code's models for a tier: Plus gets K3.1 Pro with a 262,144 window and K2.8 Preview; Pro and above get K3.1
    /// Pro with 1M, its HighSpeed (2–3× faster for about twice the quota) and K2.7 Code HighSpeed too.</summary>
    private static IReadOnlyList<PlanModel> KimiCodeModels(bool plus) => plus
        ?
        [
            new("k3.1-pro", "K3.1 Pro · always thinks", 262_144),
            new("kimi-for-coding", "K2.8 Preview", 1_048_576),
        ]
        :
        [
            new("k3.1-pro", "K3.1 Pro · always thinks", 1_048_576),
            new("k3.1-pro-highspeed", "K3.1 Pro HighSpeed · 2–3× faster, about 2× the quota", 1_048_576),
            new("kimi-for-coding", "K2.8 Preview", 1_048_576),
            new("kimi-for-coding-highspeed", "K2.7 Code HighSpeed · always thinks", 262_144),
        ];

    public static SubscriptionPlan? Find(string? id)
    {
        if (id is ZaiCoding or ZaiApi) id = Zai;
        return All.FirstOrDefault(p => p.Id == id);
    }

    /// <summary>The chat models in a provider's model list: OpenAI's chat models, Z.ai's glm-* text and vision models (its list
    /// also holds image, speech and embedding models), the chat models of a host of many models (Fireworks AI, DigitalOcean),
    /// anyone else's as listed. A list with nothing that chats gives the plan's own models.</summary>
    public static IReadOnlyList<string> ChatModels(SubscriptionPlan plan, IReadOnlyList<string> listed)
    {
        if (plan.Id is Fireworks or DigitalOcean)
        {
            // A key limited to embedding or image models: offer the plan's own rather than an empty page.
            var chats = listed.Where(IsChatModel).ToList();
            return chats.Count == 0 ? plan.Models.Select(m => m.Id).ToList() : chats;
        }
        if (plan.Id == Anthropic)
        {
            var claude = listed.Where(id => id.StartsWith("claude-", StringComparison.OrdinalIgnoreCase)).ToList();
            return claude.Count == 0 ? plan.Models.Select(m => m.Id).ToList() : claude;
        }
        if (plan.Id != Zai) return listed;
        string[] notChat = ["embedding", "image", "video", "voice", "asr", "tts", "realtime", "ocr"];
        var chat = listed.Where(id => id.StartsWith("glm-", StringComparison.OrdinalIgnoreCase)
                                      && !notChat.Any(word => id.Contains(word, StringComparison.OrdinalIgnoreCase))).ToList();
        return chat.Count == 0 ? plan.Models.Select(m => m.Id).ToList() : chat;
    }

    /// <summary>Whether a model a host of many models lists (Fireworks AI, DigitalOcean) chats, as far as its id tells — not
    /// an embedding, reranking, speech or image model.</summary>
    public static bool IsChatModel(string id)
    {
        string[] notChat = ["embed", "rerank", "whisper", "transcri", "tts", "flux", "stable-diffusion", "sdxl", "playground-v", "image-gen", "moderation"];
        return !notChat.Any(word => id.Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The models the guide offers once the key is checked: what /models listed (chat models only), the plan's own
    /// first in its order (the recommended one on top) — else the plan's presets.</summary>
    public static IReadOnlyList<string> Offered(SubscriptionPlan plan, IReadOnlyList<string>? listed)
    {
        if (listed is not { Count: > 0 }) return plan.Models.Select(m => m.Id).ToList();
        if (plan.Id is Zai or DeepSeek or Anthropic or Fireworks or DigitalOcean)
        {
            // Its own presets first (the recommended one on top), then the rest of what the key can use.
            var chat = ChatModels(plan, listed);
            return plan.Models.Select(m => m.Id).Where(id => chat.Contains(id, StringComparer.OrdinalIgnoreCase))
                .Concat(chat.Where(id => plan.Models.All(m => !string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))).Order(StringComparer.OrdinalIgnoreCase))
                .ToList();
        }
        if (plan.Id != OpenAi) return listed.Order(StringComparer.OrdinalIgnoreCase).ToList();
        string[] notChat = ["embedding", "tts", "whisper", "dall-e", "moderation", "image", "audio", "realtime", "transcribe", "search", "davinci", "babbage", "sora"];
        return listed.Where(id => !notChat.Any(word => id.Contains(word, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(id => id.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(id => id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The plan a base URL belongs to, if any (so the route editor can say "Kimi Code").</summary>
    public static (SubscriptionPlan Plan, PlanRegion Region)? ForBaseUrl(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) return null;
        foreach (var plan in All)
            foreach (var region in plan.Regions)
                if (SwapperConnection.SameBase(region.BaseUrl, baseUrl)) return (plan, region);
        return null;
    }

    /// <summary>The model to recommend from OpenAI's model list: the newest GPT chat model — the plain one before its
    /// mini/nano/pro variants, an alias before a dated snapshot. Null when the list has none.</summary>
    public static string? RecommendOpenAiModel(IEnumerable<string> ids)
    {
        string[] notChat = ["audio", "realtime", "image", "transcribe", "tts", "search", "embedding", "moderation", "instruct", "codex", "oss"];
        var best = ids
            .Select(id => (Id: id, Match: GptVersion().Match(id)))
            .Where(c => c.Match.Success && !notChat.Any(word => c.Id.Contains(word, StringComparison.OrdinalIgnoreCase)))
            .Select(c =>
            {
                var major = int.Parse(c.Match.Groups["major"].Value, CultureInfo.InvariantCulture);
                var minor = c.Match.Groups["minor"].Success ? int.Parse(c.Match.Groups["minor"].Value, CultureInfo.InvariantCulture) : 0;
                var rest = c.Id[c.Match.Length..];
                var dated = DateSuffix().IsMatch(rest);
                var variant = DateSuffix().Replace(rest, "");
                // The plain model first, then -o-style suffixes, then the smaller and the bigger siblings.
                var rank = variant.Length == 0 ? 0 : variant is "o" or "-chat-latest" ? 1 : variant.Contains("pro") ? 2 : variant.Contains("mini") ? 3 : 4;
                return (c.Id, Major: major, Minor: minor, Rank: rank, Dated: dated);
            })
            .OrderByDescending(c => c.Major).ThenByDescending(c => c.Minor).ThenBy(c => c.Rank).ThenBy(c => c.Dated)
            .ThenBy(c => c.Id.Length).ThenBy(c => c.Id, StringComparer.Ordinal)
            .FirstOrDefault();
        return best.Id;
    }

    [GeneratedRegex(@"^gpt-(?<major>\d+)(?:\.(?<minor>\d+))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GptVersion();

    [GeneratedRegex(@"-\d{4}-\d{2}-\d{2}$|-\d{4}$", RegexOptions.CultureInvariant)]
    private static partial Regex DateSuffix();

    /// <summary>A plan's refusal in plain words, for the guide's key check.</summary>
    public static string ExplainError(SubscriptionPlan plan, PlanRegion region, int status, string body, string? model = null)
    {
        model ??= plan.Recommended.Id;
        if (plan.Id == Zai && ZaiErrors.Explain(status, body, ZaiEndpoints.FromRaw(region.Id), model) is { } zai) return zai.Message;
        if (plan.Id is KimiCode or MoonshotApi
            && KimiErrors.Explain(status, body, plan.Id == KimiCode ? KnownProvider.KimiCode : KnownProvider.Moonshot, model) is { } kimi)
            return kimi.Message;
        if (plan.Id == DeepSeek && DeepSeekErrors.Explain(status, body, model) is { } deepSeek) return deepSeek.Message;
        if (plan.Id == Anthropic && AnthropicErrors.Explain(status, body, model) is { } anthropic) return anthropic.Message;
        var lower = body.ToLowerInvariant();
        switch (status)
        {
            case 401:
                // A plan served in one place doesn't talk about regions.
                return plan.HasRegions
                    ? $"The key wasn't accepted — check it's a {plan.ShortName} key for the {region.Label} region."
                    : $"The key wasn't accepted — check it's a {plan.ShortName} key.";
            case 403 when plan.Id == KimiCode:
                return lower.Contains("coding agent") || lower.Contains("only") || lower.Contains("not allowed") || lower.Contains("client")
                    ? "Kimi says this plan only works with certain coding agents, and Vision identifies itself honestly rather than pretending to be one of them. Use the Kimi Platform pay-as-you-go API instead: it works with any app."
                    : "Kimi refused the request (403). Your plan may not include API use from this app — the Kimi Platform pay-as-you-go API works with any app.";
            case 403:
                return $"{plan.Provider} refused the request (403): the key's plan doesn't allow this, or the account needs attention. {TextUtil.Prefix(body.Trim(), 160)}".Trim();
            case 429:
                return "The plan's usage limit is used up for now. Try again later, or check your plan's usage page.";
            case 404:
                return $"{region.BaseUrl} doesn't know that model. Pick another one.";
            default:
                return status >= 500
                    ? $"{plan.Provider}'s service had a problem ({status}). Try again in a minute."
                    : $"{plan.Provider} replied {status}: {TextUtil.Prefix(body.Trim(), 200)}";
        }
    }
}
