namespace Vision.Core;

// MARK: - The models a plan offers, and the ones it retired
//
// Once a key works, the plan guide offers what the plan's /models listed (chat models only), with the plan's own models
// first in its order — or the plan's own when nothing is listed. And a saved route on a model its service has stopped
// serving (or is about to) moves to the replacement when Vision starts, instead of failing every request, and the app says
// which routes moved (see AppConfig).
// The same rules as Vision for macOS (PlanCatalog.models(for:listed:), retiredModels, movingOffRetiredModels).

public static partial class SubscriptionPlans
{
    /// <summary>Whether a model a host of many models lists (Fireworks, DigitalOcean) chats, as far as its id tells — not an
    /// embedding, reranking, speech or image model.</summary>
    internal static bool IsChatModel(string id)
    {
        string[] excluded = ["embed", "rerank", "whisper", "transcri", "tts", "flux", "stable-diffusion", "sdxl", "playground-v", "image-gen", "moderation"];
        return !excluded.Any(word => id.Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The models to offer once the key works: what <c>/models</c> listed (for a plan that lists them; chat models
    /// only), the plan's own models first in its order, then the rest by name — else the plan's own, those
    /// <paramref name="tier"/> includes when the plan has memberships. OpenAI's are its gpt-* chat models, newest first.</summary>
    public static IReadOnlyList<string> Offered(SubscriptionPlan plan, IReadOnlyList<string>? listed, string? tier = null)
    {
        var presets = plan.ModelsFor(tier).Select(m => m.Id).ToList();
        if (listed is not { Count: > 0 } || !plan.ListsModels) return presets;
        if (plan.Id == OpenAi)
        {
            string[] notChat = ["embedding", "tts", "whisper", "dall-e", "moderation", "image", "audio", "realtime", "transcribe", "search", "davinci", "babbage", "sora"];
            return listed.Where(id => !notChat.Any(word => id.Contains(word, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(id => id.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(id => id, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        // Its own presets first (the recommended one on top), then the rest of what the key can use.
        var chat = ChatModels(plan, listed);
        return presets.Where(id => chat.Contains(id, StringComparer.OrdinalIgnoreCase))
            .Concat(chat.Where(id => !presets.Contains(id, StringComparer.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase))
            .ToList();
    }

    // MARK: Retired models

    /// <summary>Models a plan has stopped serving (or is about to), and what a saved route on one moves to: Kimi Code's k3
    /// models retire on 2026-12-18, Moonshot's K2 models by the end of December 2026, the Qwen Coding Plan no longer lists the
    /// qwen3-coder models, and Fireworks took gpt-oss-120b off serverless (its replacement is a model of the same price, not
    /// the same family).</summary>
    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> RetiredModels { get; } =
        new Dictionary<string, IReadOnlyDictionary<string, string>>
        {
            [KimiCode] = new Dictionary<string, string> { ["k3"] = "k3.1-pro", ["k3-256k"] = "k3.1-pro" },
            [MoonshotApi] = new Dictionary<string, string> { ["kimi-k2.7-code"] = "kimi-k3.1-pro" },
            [QwenCoding] = new Dictionary<string, string> { ["qwen3-coder-plus"] = "qwen3.7-plus", ["qwen3-coder-next"] = "qwen3.7-plus" },
            [Fireworks] = new Dictionary<string, string> { ["accounts/fireworks/models/gpt-oss-120b"] = "accounts/fireworks/models/glm-5p3-flash" },
        };

    /// <summary>The routes with any retired model moved to its replacement, and each move made. Only routes recognised as a
    /// plan's (by address) are touched. A route's identity is its name and model, so whatever is stored under the old one (its
    /// key, the primary, the chats on it) must follow it: <c>Moves</c> says from what to what. Two routes never end up as one:
    /// when another is already on the replacement under the same name, or was just moved there (an earlier guide saved k3 and
    /// k3-256k under one name), the moved one gets a free name, "Kimi Code 2" — left where it was, it would fail every
    /// request. Its context window: <see cref="WindowAfterMove"/>.</summary>
    public static (IReadOnlyList<ProviderProfile> Routes, IReadOnlyList<(ProviderProfile From, ProviderProfile To)> Moves)
        MovingOffRetiredModels(IReadOnlyList<ProviderProfile> routes)
    {
        var moves = new List<(ProviderProfile From, ProviderProfile To)>();
        // (Whatever the case: Credential Manager ignores it, so two such routes would share one key.)
        var taken = routes.Select(r => r.RouteId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var moved = new List<ProviderProfile>(routes.Count);
        foreach (var original in routes)
        {
            var route = original;
            // The model a route's subagents use moves the same way; that is no part of the route's identity, so it isn't among
            // the moves.
            if (route.SubagentModel is { Length: > 0 } forSubagents && ForBaseUrl(route.BaseUrl) is { } plan
                && RetiredModels.TryGetValue(plan.Plan.Id, out var retiredForSubagents)
                && retiredForSubagents.TryGetValue(forSubagents.Trim(), out var replacement))
            {
                route = route.DeepCopy();
                route.SubagentModel = replacement;
            }
            // (A route a hand-edited settings file left without a model is passed over, not a crash at launch.)
            if (string.IsNullOrEmpty(route.Model) || ForBaseUrl(route.BaseUrl) is not { } found
                || !RetiredModels.TryGetValue(found.Plan.Id, out var retired)
                || !retired.TryGetValue(route.Model, out var next))
            {
                moved.Add(route);
                continue;
            }
            var updated = route.DeepCopy();
            updated.Model = next;
            updated.ContextWindow = WindowAfterMove(route, found.Plan, next);
            for (var n = 2; !taken.Add(updated.RouteId); n++) updated.Name = $"{route.Name} {n}";
            moves.Add((original, updated));
            moved.Add(updated);
        }
        return (moved, moves);
    }

    /// <summary>The context window a route has once it moved to <paramref name="next"/>. One that was set stays: it is the user's
    /// figure, or the 256K an earlier guide saved for k3-256k, and nothing says the account now gets more. Without one, the
    /// replacement's known window, as the plan guide would save it — but where that depends on the membership (Kimi Code: 256K on
    /// Plus, 1M from Pro up) and the route doesn't say which, k3-256k keeps the 256K it was named for, and any other stays
    /// without one, so what the server reports counts.</summary>
    private static int? WindowAfterMove(ProviderProfile route, SubscriptionPlan plan, string next)
    {
        if (route.ContextWindow is > 0 and var own) return own;
        if (plan.HasTiers && plan.Tier(route.PlanTier) is null) return route.Model == "k3-256k" ? KimiMemberships.PlusWindow : null;
        return plan.Window(next, route.PlanTier);
    }

    /// <summary>What the app says once it has moved routes: which, from what to what, and what stayed or changed with them. Null
    /// when none moved. Short: the banner shows three lines (all of it in its tooltip).</summary>
    public static string? RetiredModelNotice(IReadOnlyList<(ProviderProfile From, ProviderProfile To)> moves)
    {
        if (moves.Count == 0) return null;
        static string Short(string model) => model.Split('/')[^1]; // Fireworks' "accounts/fireworks/models/…"
        var routes = moves.Select(m =>
            $"“{m.From.Name}” moved from {Short(m.From.Model)} to {Short(m.To.Model)}"
            + (m.To.Name != m.From.Name ? $" as “{m.To.Name}”" : "")
            + (m.To.ContextWindow is { } window && window == (m.From.ContextWindow ?? FallbackContextWindow.Limit(m.From.Model))
                ? $", keeping its {Fmt.Short(window)} context window" : ""));
        return (moves.Count == 1 ? "A model you use is being retired by its service: " : "Models you use are being retired by their services: ")
               + string.Join("; ", routes)
               + (moves.Count == 1 ? ". Its key and chats came along." : ". Their keys and chats came along.")
               + (moves.Any(m => ModelRequestRules.IsKimiK31Pro(m.To.Model)) ? " Kimi K3.1 Pro always thinks: the thinking setting picks how much." : "");
    }
}
