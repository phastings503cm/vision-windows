using System.Globalization;
using System.Text.RegularExpressions;

namespace Vision.Core;

// MARK: - Subscription and API plans
//
// The hosted plans the "Connect a subscription plan" guide knows how to set up: GLM (Z.ai), Kimi (Kimi Code and
// Moonshot), DeepSeek's API (DeepSeek sells no plan), OpenAI, Qwen (Alibaba Cloud's Coding Plan, Token Plan and Model
// Studio), two hosts of open models billed per token — Fireworks AI and DigitalOcean's Gradient AI serverless inference —
// and Anthropic's API with a key. Each says where its API is (per region), where to get a key and how, what the key looks
// like, which models to offer, and what its terms say. Researched October 2026 (DeepSeek and Anthropic on 2026-10-19:
// api-docs.deepseek.com; Anthropic's models overview); Z.ai, Kimi, Moonshot, Qwen, Fireworks and DigitalOcean brought up to
// date in December 2026 with Vision for macOS's PlanCatalog.

/// <summary>Where a plan is served: its API address and the page that hands out keys. For Z.ai the "regions" are its four
/// endpoints: <paramref name="RouteName"/> names the saved route, <paramref name="Detail"/> is the line under the picker, and
/// <paramref name="IsSubscription"/> says whether a subscription is needed there. <paramref name="SubscribePage"/>: where this
/// region subscribes, when it isn't the plan's <see cref="SubscriptionPlan.SubscribeUrl"/> (Alibaba sells the Coding Plan on
/// another site in China).</summary>
public sealed record PlanRegion(string Id, string Label, string BaseUrl, string KeyPage, string? KeyPageLabel = null,
                                string? RouteName = null, string? Detail = null, bool? IsSubscription = null,
                                string? SubscribePage = null);

/// <summary>A model a plan offers, with its context window when known.</summary>
public sealed record PlanModel(string Id, string? Note = null, int? Context = null);

/// <summary>One plan. <see cref="Models"/> starts with the recommended model.</summary>
public sealed record SubscriptionPlan
{
    public required string Id { get; init; }
    /// <summary>"Z.ai", "Kimi", "OpenAI", "Alibaba Cloud".</summary>
    public required string Provider { get; init; }
    /// <summary>What the guide calls it: "Z.ai — GLM Coding Plan".</summary>
    public required string Name { get; init; }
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
    /// <summary>Keys start with this (the Qwen Coding Plan's and Token Plan's sk-sp-).</summary>
    public string? KeyPrefix { get; init; }
    /// <summary>The plan's terms allow only interactive use (the Qwen Coding Plan and Token Plan): the route is made
    /// interactive-only.</summary>
    public bool InteractiveOnly { get; init; }
    /// <summary>A monthly subscription (Kimi Code, the Qwen Coding Plan, Z.ai's plan) rather than pay-as-you-go: a subagent
    /// server on it costs nothing more per task (a region may say otherwise: <see cref="PlanRegion.IsSubscription"/>). The
    /// same values as Vision for macOS.</summary>
    public bool IsSubscription { get; init; }
    /// <summary>The memberships the plan is sold in, the smallest first (Kimi Code's Plus, Pro, Max and Ultra:
    /// SubscriptionPlans.Tiers.cs). Empty: everyone on the plan has the same models.</summary>
    public IReadOnlyList<PlanTier> Tiers { get; init; } = [];
    /// <summary>Said under the choice of membership: what else to know before picking one.</summary>
    public string? TierNote { get; init; }
    /// <summary>The model every membership has, older ones included, when the recommended one isn't in them all: what a key refused
    /// only for the recommended model is checked with (<see cref="SubscriptionPlans.CheckWithReplyAsync"/>).</summary>
    public string? BasicModel { get; init; }
    /// <summary>What the guide calls the choice between regions: "Region", or "Endpoint" (Z.ai).</summary>
    public string RegionLabel { get; init; } = "Region";
    /// <summary>Checking the key takes a one-token reply even when /models answers (Z.ai lists models for any valid key, on any
    /// endpoint, while only the right endpoint can chat).</summary>
    public bool ChecksWithChat { get; init; }
    public ProviderKind Kind { get; init; } = ProviderKind.OpenAICompat;

    public PlanRegion DefaultRegion => Regions[0];
    public PlanModel Recommended => Models[0];
    public bool HasRegions => Regions.Count > 1;
    public bool HasTiers => Tiers.Count > 0;

    public PlanRegion Region(string? id) => Regions.FirstOrDefault(r => r.Id == id) ?? DefaultRegion;

    /// <summary>The membership <paramref name="id"/>, or null when none is set or the plan doesn't know it.</summary>
    public PlanTier? Tier(string? id) => Tiers.FirstOrDefault(t => t.Id.Equals(id?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The models <paramref name="tier"/> includes; all of the plan's when no membership is known.</summary>
    public IReadOnlyList<PlanModel> ModelsFor(string? tier) => Tier(tier)?.Models ?? Models;

    /// <summary>The context window <paramref name="model"/> has on this plan with <paramref name="tier"/>, when known.</summary>
    public int? Window(string model, string? tier) =>
        ModelsFor(tier).FirstOrDefault(m => m.Id == model)?.Context ?? Models.FirstOrDefault(m => m.Id == model)?.Context;

    /// <summary>The context window for a saved route on <paramref name="model"/> whose membership is set to
    /// <paramref name="tier"/>: the membership's, when the route has none or one this plan gives the model (Vision set that
    /// one); a figure of the user's own stays, and so does everything when no membership is chosen.</summary>
    public int? WindowOnTier(string model, int? current, string? tier)
    {
        if (Tier(tier) is null || Window(model, tier) is not { } window) return current;
        var known = Tiers.Select(t => Window(model, t.Id)).Append(Window(model, null));
        return current is null || known.Contains(current) ? window : current;
    }

    /// <summary>What doesn't fit on a route with <paramref name="tier"/>: a model that membership doesn't include, or a context
    /// window (<paramref name="window"/>) longer than the one it gets. Null when all is well, or no membership is set.</summary>
    public string? TierCaution(string model, int? window, string? tier)
    {
        if (Tier(tier) is not { } on) return null;
        if (on.Models.FirstOrDefault(m => m.Id == model) is not { } included)
            return Tiers.FirstOrDefault(t => t.Models.Any(m => m.Id == model)) is { } from
                ? $"{on.Label} doesn't include {model}: it starts at {from.Label}."
                : null;
        return included.Context is { } most && window > most
            ? $"{on.Label} gives {model} a {Fmt.Short(most)} context window ({most}). With a longer one set here, long chats are summarized too late."
            : null;
    }

    /// <summary>The route the guide saves for this plan in <paramref name="region"/> with <paramref name="model"/>.
    /// Hosted, so not private (the user may change that); a known context window is set so long chats are budgeted
    /// against the real window — the one <paramref name="tier"/> gets, for a plan with memberships, which the route keeps.</summary>
    public ProviderProfile Route(string? region, string model, string? tier = null)
    {
        var where = Region(region);
        var name = where.RouteName ?? (HasRegions && where.Id != DefaultRegion.Id ? $"{Name} ({where.Label})" : Name);
        return new ProviderProfile(Kind, name, where.BaseUrl, model)
        {
            ContextWindow = Window(model, tier),
            InteractiveOnly = InteractiveOnly ? true : null,
            PlanTier = Tier(tier)?.Id,
        };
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
            // The Coding Plan and the Token Plan: Vision for macOS's words (PlanCatalog.keyProblem).
            if (Id is SubscriptionPlans.QwenCoding or SubscriptionPlans.QwenToken && trimmed.StartsWith("sk-", StringComparison.Ordinal))
                return $"That looks like a pay-as-you-go Model Studio key (sk-…). A {(Id == SubscriptionPlans.QwenToken ? "Token" : "Coding")} Plan key starts with sk-sp- — it's on the plan's own page. Or choose “Qwen — Model Studio pay-as-you-go” for this key.";
            return $"Keys for this plan start with {prefix}. Check you copied the right one.";
        }
        // Coding Plan and Token Plan keys look alike: a pay-as-you-go route names both.
        if (Id == SubscriptionPlans.QwenApi && trimmed.StartsWith("sk-sp-", StringComparison.Ordinal))
            return "That's a Coding Plan or Token Plan key (sk-sp-…), which works only on its own plan's address. Choose “Qwen — Alibaba Cloud Coding Plan” or “Qwen — Alibaba Cloud Token Plan” for it.";
        if (Id == SubscriptionPlans.Fireworks && trimmed.StartsWith("fpk_", StringComparison.Ordinal))
            return "That's a Fire Pass key (fpk_…), which works only on Fire Pass's own route. Make a standard API key (fw_…) on the API Keys page.";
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
    /// <summary>Alibaba Cloud's Token Plan (monthly credits, interactive use only).</summary>
    public const string QwenToken = "qwen-token";
    public const string QwenApi = "qwen-api";
    public const string DeepSeek = "deepseek";
    /// <summary>Vision for macOS's id for the DeepSeek plan, understood by <see cref="Find"/>.</summary>
    public const string DeepSeekApi = "deepseek-api";
    public const string Fireworks = "fireworks";
    public const string DigitalOcean = "digitalocean";
    public const string Anthropic = "anthropic";

    public const string International = "intl";
    public const string China = "china";

    private const string ZaiKeys = "https://z.ai/manage-apikey/apikey-list";
    private const string BigModelKeys = "https://open.bigmodel.cn/usercenter/apikeys";
    /// <summary>A GLM Coding Plan key in China comes from the Coding Plan's own page, not BigModel's pay-as-you-go key page.</summary>
    private const string BigModelCodingKeys = "https://bigmodel.cn/apikey/coding-plan-per";

    /// <summary>Where each Z.ai endpoint's key comes from, and what to open there.</summary>
    private static PlanRegion ZaiRegion(ZaiEndpoint e)
    {
        var (page, label) = e switch
        {
            ZaiEndpoint.Coding => (ZaiKeys, "API Keys (a team plan's are under Coding Plan ▸ Team)"),
            ZaiEndpoint.ChinaCoding => (BigModelCodingKeys, "Coding Plan ▸ Personal (or Team)"),
            ZaiEndpoint.ChinaGeneral => (BigModelKeys, "API Keys"),
            _ => (ZaiKeys, "API Keys"),
        };
        return new PlanRegion(e.RawValue(), e.Name(), e.BaseUrl(), page, label, e.RouteName(), e.Detail(), e.IsCoding());
    }

    public static IReadOnlyList<SubscriptionPlan> All { get; } =
    [
        // Z.ai (GLM): one provider, four endpoints. A GLM Coding Plan key works only on the Coding Plan endpoint (on the
        // General API it gets 1113 "Insufficient balance"); a key made at open.bigmodel.cn works only on the China endpoints.
        // Models from docs.z.ai (2026-10-19, December 2026): glm-5.4 (the flagship: 1M, 128K output, reads images, always
        // thinks), glm-5.3 (1M, always thinks: low/high/max), glm-5.2, glm-5.1, glm-5, glm-4.7, glm-4.6 (text), glm-5.3-flash
        // (vision).
        new()
        {
            Id = Zai, IsSubscription = true, Provider = "Z.ai", Name = "Z.ai (GLM)",
            Summary = "GLM-5.4, GLM-5.3 and the other GLM models — with a GLM Coding Plan, or pay-as-you-go.",
            Regions = ZaiEndpoints.All.Select(ZaiRegion).ToList(),
            SubscribeUrl = "https://z.ai/subscribe",
            KeySteps =
            [
                "Sign in at z.ai (open.bigmodel.cn in China).",
                "For the Coding Plan endpoint: subscribe to the GLM Coding Plan if you haven't yet (z.ai/subscribe). For the General API: add credit to the account.",
                "Open the API keys page — the button below does it.",
                "Create a new API key.",
                "Copy it. It's shown only once, so paste it into Vision straight away.",
            ],
            KeyHint = "A long string of letters and digits, usually with a dot in the middle (not sk-…). A Coding Plan key works only on the Coding Plan endpoint, and personal, team and pay-as-you-go keys aren't interchangeable.",
            Models =
            [
                new("glm-5.4", "the flagship · 1M context · 128K output · reads images · always thinks", 1_000_000),
                new("glm-5.3", "1M context · always thinks", 1_000_000), new("glm-5.2"), new("glm-5.1"), new("glm-5"), new("glm-4.7"),
                new("glm-4.6"), new("glm-5.3-flash", "reads images", 1_000_000),
            ],
            ListsModels = true,
            ChecksWithChat = true,
            RegionLabel = "Endpoint",
            TermsNote = "Z.ai limits the GLM Coding Plan to the coding tools it names (Claude Code, Cline, OpenCode, Codex and others). Vision isn't on that list, so Z.ai may restrict the plan's benefits when it's used here, and repeated violations can close the account. The General API works with any app. Off-peak use (outside 14:00–18:00 China time on weekdays) counts half.",
            Note = "Coding Plan keys work only on the Coding Plan endpoint, and keys made at open.bigmodel.cn only on the China ones. If the check fails, Vision tries the key on the other endpoints and says which one it belongs to.",
        },
        new()
        {
            Id = KimiCode, IsSubscription = true, Provider = "Kimi", Name = "Kimi Code (subscription)",
            Summary = "Kimi's coding subscription, with a Plus, Pro, Max or Ultra membership: K3.1 Pro and K2.8, with up to 1M context.",
            Regions =
            [
                new(International, "International", "https://api.kimi.ai/coding/v1", "https://www.kimi.ai/code/console", "API Keys (up to 5)"),
                new(China, "China", "https://api.kimi.com/coding/v1", "https://www.kimi.com/code/console", "API Keys (up to 5)"),
            ],
            SubscribeUrl = "https://www.kimi.com/membership/pricing",
            KeySteps =
            [
                "Sign in at kimi.ai (kimi.com in China) and subscribe to Kimi Code if you haven't yet.",
                "Open the Kimi Code console — the button below does it.",
                "Create an API key (you can have up to 5).",
                "Copy it. Each key is shown only once, so paste it into Vision straight away.",
            ],
            KeyHint = "Starts with sk-.",
            // K3 and K3 256K retire on 2026-12-18 (see RetiredModels); K3.1 Pro leads. Which of them, and with how much context,
            // depends on the membership.
            Models = KimiMemberships.Models,
            Tiers = KimiMemberships.Tiers,
            TierNote = KimiMemberships.Note,
            BasicModel = "kimi-for-coding",
            TermsNote = "Kimi Code checks which app is calling. Vision identifies itself honestly as Vision and never pretends to be another tool — Kimi's terms call that a violation.",
            Note = "If Kimi says the plan is only for certain coding agents, use the Moonshot pay-as-you-go API instead.",
        },
        new()
        {
            Id = MoonshotApi, Provider = "Kimi", Name = "Moonshot (Kimi) — pay-as-you-go API",
            Summary = "Kimi K3.1 Pro and K3 on Moonshot's own platform, paid from prepaid credit.",
            Regions =
            [
                // Moonshot's console moved to platform.kimi.ai; its API address didn't.
                new(International, "International", "https://api.moonshot.ai/v1", "https://platform.kimi.ai/console/api-keys"),
                new(China, "China", "https://api.moonshot.cn/v1", "https://platform.moonshot.cn/console/api-keys"),
            ],
            KeySteps =
            [
                "Sign in at platform.kimi.ai (platform.moonshot.cn in China) and add credit — K3.1 Pro unlocks once the account has topped up at least $1.",
                "Open the API keys page — the button below does it.",
                "Create a new API key.",
                "Copy it. It's shown only once, so paste it into Vision straight away.",
            ],
            KeyHint = "Starts with sk-. A key works only in the region it was made in.",
            // The K2 models are closed to new accounts and retire by the end of December 2026 (see RetiredModels).
            Models =
            [
                new("kimi-k3.1-pro", "K3.1 Pro, the flagship; always thinks", 1_048_576),
                new("kimi-k3.1-pro-highspeed", "K3.1 Pro, faster", 1_048_576),
                new("kimi-k3", "K3", 1_048_576),
            ],
            ListsModels = true,
            Note = "Prepaid credit; keys are region-specific. Moonshot is retiring the K2 models by the end of December 2026.",
        },
        // DeepSeek (api-docs.deepseek.com, 2026-10-19): deepseek-v4-pro and deepseek-flash (DeepSeek-V4.1-Flash), both 1M
        // context and up to 384K output, thinking on by default; Flash reads images. OpenAI-compatible at the bare host.
        // DeepSeek sells no subscription or coding plan: this pay-as-you-go API is the official way in. The prices in the note
        // are from api-docs.deepseek.com/quick_start/pricing (2026-12-23); input it still has cached costs a fraction of them.
        new()
        {
            Id = DeepSeek, Provider = "DeepSeek", Name = "DeepSeek API",
            Summary = "DeepSeek-V4 Pro and V4.1 Flash on DeepSeek's own API, paid per token from a prepaid balance. (DeepSeek sells no subscription or coding plan.)",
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
                new("deepseek-v4-pro", "V4 Pro · 1M context · text", 1_048_576),
                new("deepseek-flash", "V4.1 Flash · 1M context · reads images", 1_048_576),
            ],
            ListsModels = true,
            TermsNote = "Paid from a prepaid balance, and half price off-peak — everything outside 01:00–04:00 and 06:00–10:00 UTC on weekdays, and all weekend. DeepSeek has no subscription or coding plan: this API is the official way in, and V4.1 Flash off-peak is the cheapest. DeepSeek's servers are in China: the route isn't private, so Vision masks sensitive details before sending.",
            Note = "In December 2026, a million tokens cost, at peak hours: V4.1 Flash $0.30 in and $1.20 out, V4 Pro $1.32 in and $3.96 out. Off-peak is half that, and input DeepSeek has just seen costs far less. Prices change — api-docs.deepseek.com/quick_start/pricing has today's.",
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
            Summary = "A monthly plan for Qwen3.7 Plus, Kimi K2.5, GLM-5 and MiniMax M2.5, for working in coding tools yourself.",
            // Alibaba sells the Coding Plan on one site internationally and another in China: each region says its own.
            Regions =
            [
                new(International, "International", "https://coding-intl.dashscope.aliyuncs.com/v1",
                    "https://modelstudio.console.alibabacloud.com/ap-southeast-1/subscription/coding-plan", "Coding Plan",
                    SubscribePage: "https://common-buy-intl.alibabacloud.com/coding-plan/"),
                new(China, "China", "https://coding.dashscope.aliyuncs.com/v1",
                    "https://bailian.console.aliyun.com/cn-beijing/subscription/coding-plan", "Coding Plan",
                    SubscribePage: "https://bailian.console.aliyun.com/cn-beijing/subscription/coding-plan"),
            ],
            KeySteps =
            [
                "Sign in to Alibaba Cloud Model Studio (Bailian in China).",
                "Subscribe to the Coding Plan if you haven't yet (common-buy-intl.alibabacloud.com/coding-plan; in China, on the Coding Plan page).",
                "Create the Coding Plan's API key — it starts with sk-sp-.",
                "Copy it and paste it into Vision.",
            ],
            KeyHint = "Starts with sk-sp-. (A plain sk- key is a pay-as-you-go key.)",
            KeyPrefix = "sk-sp-",
            // Only the models the Coding Plan supports today (anything else is an error); the qwen3-coder models left it.
            Models =
            [
                new("qwen3.7-plus", "Reads images", 1_000_000), new("qwen3.6-plus", "Reads images", 1_000_000),
                new("qwen3.5-plus", "Reads images", 1_000_000), new("kimi-k2.5", "Reads images", 262_144),
                new("glm-5", Context: 202_752), new("MiniMax-M2.5", "Always thinks", 196_608),
            ],
            InteractiveOnly = true,
            TermsNote = "Alibaba allows the Coding Plan only for interactive use in coding tools — not for automated scripts, app backends or unattended batch work. Vision won't run task lists on it. Pro is $50 a month (CNY 200 in China); Lite is no longer sold.",
        },
        // Alibaba Cloud's Token Plan: a newer monthly plan paid in credits, for interactive use in coding tools only (like the
        // Coding Plan). One region; its key also starts with sk-sp-, but works only on the Token Plan's address.
        new()
        {
            Id = QwenToken, IsSubscription = true, Provider = "Alibaba Cloud", Name = "Qwen — Alibaba Cloud Token Plan",
            Summary = "Alibaba's newer monthly plan, paid in credits: Qwen4 Max, Qwen3.8 and more, for working in coding tools yourself.",
            Regions =
            [
                new(International, "International", "https://token-plan.ap-southeast-1.maas.aliyuncs.com/compatible-mode/v1",
                    "https://modelstudio.console.alibabacloud.com/ap-southeast-1/subscription/token-plan/personal", "Token Plan ▸ Personal",
                    RouteName: "Qwen Token Plan"),
            ],
            SubscribeUrl = "https://modelstudio.console.alibabacloud.com/ap-southeast-1/subscription/token-plan/personal",
            KeySteps =
            [
                "Sign in to Alibaba Cloud Model Studio (or create an account).",
                "Open Token Plan ▸ Personal and subscribe if you haven't yet — the button below does it.",
                "Create the Token Plan's API key — it starts with sk-sp-.",
                "Copy it. It's shown only once, so paste it into Vision straight away.",
            ],
            KeyHint = "Starts with sk-sp-, like a Coding Plan key — but each works only on its own plan's address.",
            KeyPrefix = "sk-sp-",
            Models =
            [
                new("qwen4-max", "Qwen4 Max", 262_144), new("qwen3.8-max", "Qwen3.8 Max", 1_000_000),
                new("qwen3.8-flash", "Qwen3.8 Flash, uses fewer credits"), new("qwen3.7-plus", "Reads images", 1_000_000),
                new("glm-5.4", "GLM-5.4", 1_000_000), new("deepseek-v4-pro", "DeepSeek V4 Pro", 1_048_576),
            ],
            InteractiveOnly = true,
            TermsNote = "Like the Coding Plan, the Token Plan is only for interactive use in coding tools — not for automated scripts, app backends or batch work. Vision won't run task lists on it. Lite $6, Essential $10, Standard $18, Pro $43 a month; the key stops working when the plan ends.",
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
        // Fireworks AI: open models on serverless inference, billed per token. Model ids are full paths; Fireworks retires
        // serverless models from time to time (gpt-oss-120b left in December 2026), so the guide offers what /models lists.
        new()
        {
            Id = Fireworks, Provider = "Fireworks AI", Name = "Fireworks AI — pay-as-you-go API",
            Summary = "Open models — GLM, Kimi, DeepSeek, MiniMax, Qwen — on Fireworks' fast serverless inference, billed per token.",
            Regions =
            [
                new(International, "International", "https://api.fireworks.ai/inference/v1", "https://app.fireworks.ai/settings/users/api-keys",
                    "API Keys", RouteName: "Fireworks AI"),
            ],
            KeySteps =
            [
                "Sign in at app.fireworks.ai (or create an account) and add a payment method or credit.",
                "Open the API Keys page — the button below does it.",
                "Create a new API key (it starts with fw_).",
                "Copy it. It's shown only once, so paste it into Vision straight away.",
            ],
            KeyHint = "Starts with fw_. (A Fire Pass key, fpk_…, works only on Fire Pass's own route.)",
            Models =
            [
                new("accounts/fireworks/models/glm-5p3", "GLM-5.3, 1M context", 1_048_576),
                new("accounts/fireworks/models/kimi-k3p1-pro", "Kimi K3.1 Pro, 1M context", 1_048_576),
                new("accounts/fireworks/models/kimi-k3", "Kimi K3, 1M context", 1_048_576),
                new("accounts/fireworks/models/deepseek-v4p1-flash-1214", "DeepSeek V4.1 Flash, 1M context", 1_048_576),
                new("accounts/fireworks/models/glm-5p3-flash", "GLM-5.3 Flash, 1M context", 1_048_576),
                new("accounts/fireworks/models/minimax-m3p1-flash", "MiniMax M3.1 Flash, 1M context", 1_048_576),
                new("accounts/fireworks/models/minimax-m3", "MiniMax M3", 512_000),
                new("accounts/fireworks/models/qwen4-max", "Qwen4 Max", 262_144),
            ],
            ListsModels = true,
            TermsNote = "Billed per token. Fireworks retires serverless models from time to time, so Vision offers what /models lists today.",
        },
        // DigitalOcean's Gradient AI serverless inference: open models and hosted OpenAI and Anthropic models behind one
        // endpoint, with a model access key (which can be limited to some models).
        new()
        {
            Id = DigitalOcean, Provider = "DigitalOcean", Name = "DigitalOcean — Gradient AI serverless inference",
            Summary = "Open models and hosted OpenAI and Anthropic models through one DigitalOcean endpoint, billed per token.",
            Regions =
            [
                new(International, "International", "https://inference.do-ai.run/v1", "https://cloud.digitalocean.com/model-studio/manage-keys",
                    "Model Access Keys", RouteName: "DigitalOcean"),
            ],
            KeySteps =
            [
                "Sign in at cloud.digitalocean.com (or create an account) and add a payment method.",
                "Open Serverless Inference ▸ Model Access Keys — the button below does it.",
                "Create a model access key. You can limit it to some models; Vision offers the ones it may use.",
                "Copy it. It's shown only once, so paste it into Vision straight away.",
            ],
            KeyHint = "A model access key (usually starts with sk-do-), made under Serverless Inference ▸ Model Access Keys.",
            Models =
            [
                new("glm-5.3", "1M context", 1_000_000), new("kimi-k3", "1M context", 1_048_576),
                new("deepseek-v4.1-flash", "1M context", 1_048_576), new("qwen3.8-max", "1M context", 1_000_000),
                new("openai-gpt-oss-120b", "128K context", 128_000),
            ],
            ListsModels = true,
            TermsNote = "Billed per token to your DigitalOcean account. A model access key can be limited to some models — /models lists the ones it may use.",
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
    ];

    public static SubscriptionPlan? Find(string? id)
    {
        if (id is ZaiCoding or ZaiApi) id = Zai;
        if (id is DeepSeekApi) id = DeepSeek;
        return All.FirstOrDefault(p => p.Id == id);
    }

    /// <summary>The chat models in a provider's model list: OpenAI's chat models, Z.ai's glm-* text and vision models (its list
    /// also holds image, speech and embedding models), Fireworks' and DigitalOcean's without the embedding, reranking, speech
    /// and image models, anyone else's as listed. A list with nothing that chats (a key limited to embeddings, say) gives the
    /// plan's own models.</summary>
    public static IReadOnlyList<string> ChatModels(SubscriptionPlan plan, IReadOnlyList<string> listed)
    {
        if (plan.Id is Fireworks or DigitalOcean)
        {
            var hosted = listed.Where(IsChatModel).ToList();
            return hosted.Count == 0 ? plan.Models.Select(m => m.Id).ToList() : hosted;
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
                // A plan with one region doesn't talk about regions.
                return plan.HasRegions
                    ? $"The key wasn't accepted — check it's a {plan.Name} key for the {region.Label} region."
                    : $"The key wasn't accepted — check it's a {plan.Name} key.";
            case 402:
                return $"{plan.Name} says the account's balance has run out (402). Top it up, then try again.";
            case 403 when plan.Id == KimiCode:
                return lower.Contains("coding agent") || lower.Contains("only") || lower.Contains("not allowed") || lower.Contains("client")
                    ? "Kimi says this plan only works with certain coding agents, and Vision identifies itself honestly rather than pretending to be one of them. Use the Moonshot (Kimi) pay-as-you-go API instead: it works with any app."
                    : "Kimi refused the request (403). Your plan may not include API use from this app — the Moonshot (Kimi) pay-as-you-go API works with any app.";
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
