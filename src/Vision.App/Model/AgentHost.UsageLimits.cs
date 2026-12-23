using Vision.Core;

namespace Vision.App.Model;

// MARK: - Waiting out a plan's usage window (Vision for macOS 0.24, 9536fa6)
//
// When a provider says the plan's usage window is spent (Kimi Code's five-hour or weekly limit, a coding plan's "usage limit
// reached"), the engine waits until it resets — the time the reply names, else it checks again every 5 minutes (weekly: 30) —
// and the turn carries on by itself: in a chat, a /goal and a task list alike (RequestRetry.UsageLimits.cs). The chat says it
// is paused, with a countdown. Settings › General › Usage limits turns it off: then such a refusal ends the turn at once.
// UI thread only.

public sealed partial class AgentHost
{
    /// <summary><see cref="RetryPolicy"/> with the "Wait out usage limits" setting applied: what every chat's engine (and the
    /// subagents it starts) retries model calls with.</summary>
    private RetryPolicy UsageAwareRetry => RetryPolicy with { WaitsOutUsageLimits = Config.WaitOutUsageLimits };

    /// <summary>Turn "Wait out usage limits and carry on" on or off. Every chat's engine is rebuilt with it at its next turn (the
    /// way a change to the shield or the browser tools reaches them); what each engine was built from stays, so a turn waiting
    /// right now doesn't take its route for a new one.</summary>
    public void SetWaitOutUsageLimits(bool on)
    {
        if (Config.WaitOutUsageLimits == on) return;
        Config.WaitOutUsageLimits = on;
        _engines.Clear();
    }

    /// <summary>The note a model call's first retry puts in the chat: paused for a used-up usage window, or the model not
    /// answering.</summary>
    public static string RetryNotice(string reason) => RequestRetry.IsUsageReason(reason)
        ? $"⏸ Paused: {reason}. Waiting it out — the chat picks up where it stopped as soon as the limit resets (press Stop to give up)."
        : $"⚠️ The model didn't answer ({reason}). Retrying automatically until it's available — press Stop to give up.";
}
