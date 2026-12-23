namespace Vision.Core;

// MARK: - The models a plan offers, and the ones it retired
//
// Once a key works, the plan guide offers what the plan's /models listed (chat models only), with the plan's own models
// first in its order — or the plan's own when nothing is listed. And a saved route on a model its service has stopped
// serving (or is about to) moves to the replacement when Vision starts, instead of failing every request (see AppConfig).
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
    /// plan's (by address) are touched. A moved route takes the replacement's known context window, as the plan guide would
    /// save it. A route's identity is its name and model, so whatever is stored under the old one (its key, the primary, the
    /// chats on it) must follow it: <c>Moves</c> says from what to what. A move that would clash with another route — one
    /// already on the replacement under the same name, or another moved there — isn't made (the user can remove it).</summary>
    public static (IReadOnlyList<ProviderProfile> Routes, IReadOnlyList<(ProviderProfile From, ProviderProfile To)> Moves)
        MovingOffRetiredModels(IReadOnlyList<ProviderProfile> routes)
    {
        var moves = new List<(ProviderProfile From, ProviderProfile To)>();
        var taken = routes.Select(r => r.RouteId).ToHashSet(StringComparer.Ordinal);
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
            updated.ContextWindow = found.Plan.Models.FirstOrDefault(m => m.Id == next)?.Context;
            if (!taken.Add(updated.RouteId))
            {
                moved.Add(route);
                continue;
            }
            moves.Add((original, updated));
            moved.Add(updated);
        }
        return (moved, moves);
    }
}
