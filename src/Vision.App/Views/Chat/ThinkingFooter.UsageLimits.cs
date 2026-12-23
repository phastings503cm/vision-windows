using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Chat;

// MARK: - The working line while a model call waits to try again (Vision for macOS 0.24, 9536fa6)

public sealed partial class ThinkingFooter
{
    /// <summary>The line for a chat whose model call waits to try again: "Paused: the 5-hour usage limit is used up … — checking
    /// again in 4m 12s" for a used-up usage window, else "Model unavailable (why) — retrying in 12s · attempt 3". The countdown
    /// reads like the working line's other times ("42s", "3m 05s", "1h 02m").</summary>
    public static string RetryHeadline(RetryState retry, DateTimeOffset now)
    {
        var wait = (int)Math.Ceiling((retry.NextAttempt - now).TotalSeconds);
        if (RequestRetry.IsUsageReason(retry.Reason))
        {
            var check = wait > 0 ? $"checking again in {ToolRunSummary.Elapsed(wait)}" : "checking now";
            return $"Paused: {retry.Reason} — {check}. Stop to give up.";
        }
        var when = wait > 0 ? $"retrying in {ToolRunSummary.Elapsed(wait)}" : "retrying now";
        return $"Model unavailable ({retry.Reason}) — {when} · attempt {retry.Attempt + 1}. Stop to give up.";
    }
}
