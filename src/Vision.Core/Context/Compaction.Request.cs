using System.Text.RegularExpressions;

namespace Vision.Core;

// MARK: - What a compaction carries word for word: the user's request
//
// A long turn (one request, then hundreds of tool steps) compacts in the middle of itself, and the message that asked for the
// work is folded away with the rest. Before, the run then went on from the summary's account of what was asked. Now the request
// follows the summary word for word (a very long one with its middle left out), also past "continue" and "go ahead", with
// those after it — they can change what the request means ("just tell me how you'd do it", then "go ahead"). The same rules as
// Vision for macOS (Compaction.swift, 0.25).

public static partial class Compaction
{
    /// <summary>Between a summary and the user's own request, which follows it word for word (see
    /// <see cref="CompactionPlan.Request"/>).</summary>
    public const string RequestHeader = "[The user's request, word for word]";

    /// <summary>How a message the harness wrote for the model starts: never the user's own words. (The second is the app's
    /// automatic turn, such as background agents reporting in.)</summary>
    private static readonly string[] AutomaticOpeners = ["[Automatic", "(Automatic"];

    /// <summary>How the request for a picture of a finished goal starts (<see cref="GoalScreenshot.Request"/>): an errand on the
    /// side. The goal is in it, between two marks.</summary>
    public const string PictureOpener = "The goal below is finished, and the user clicked";
    private const string PictureGoalAfter = "\n\nFINISHED GOAL: ";
    private const string PictureGoalBefore = "\n\nBring the finished work up";

    /// <summary>Between a request and what the user wrote after it that only told the agent to go on.</summary>
    public const string GoAheadMark = "\n\n[Then, after the agent's reply to that, the user wrote:]\n";

    /// <summary>How the note about an earlier turn the user rewound starts: Vision puts it in front of the next message.</summary>
    private const string RewindOpener = "[Automatic message: the user rewound";

    /// <summary>Where <see cref="Clip"/> left something out.</summary>
    public const string GapMark = " …[middle left out]… ";

    /// <summary>A message the user sent has this many times the share of any other in the summarizing request: it is what the
    /// work is for, and there are few of them among a long run's hundreds of tool results.</summary>
    public const int UserShare = 4;

    /// <summary>The most characters a request carried word for word may take: 8% of the window, and never more than 24,000.</summary>
    public static int RequestLimit(int window) => Math.Min(24_000, (int)(window * 4 * 0.08));

    /// <summary>The request the messages from <paramref name="cut"/> on are working on, when the message that made it is before
    /// the cut: the newest one the user wrote themselves, with any that only said to go on after it. A transcript that no longer
    /// has one was compacted before, and that summary carries it. Null when the kept tail has it.</summary>
    public static string? Request(int cut, IReadOnlyList<LlmMessage> transcript)
    {
        var own = new List<int>();
        for (var i = 0; i < transcript.Count; i++)
        {
            var m = transcript[i];
            if (m.Role != MessageRole.User || m.ImageSource is not null) continue;
            var said = Words(m);
            // (A picture alone isn't in the words, but it was sent for the request before it.)
            if (said.Length == 0 ? m.Attachments is { Count: > 0 } : !IsAutomatic(said)) own.Add(i);
        }
        bool OnlyGoesOn(int i) => IsGoAhead(transcript[i]) || Typed(transcript[i]).Length == 0;
        // (A "yes" after the picture of a finished goal is about the goal, not about taking the picture.)
        int? made = null;
        for (var k = own.Count - 1; k >= 0; k--)
        {
            var i = own[k];
            if (OnlyGoesOn(i)) continue;
            if (k != own.Count - 1 && Words(transcript[i]).StartsWith(PictureOpener, StringComparison.Ordinal)) continue;
            made = i;
            break;
        }
        // What only said to go on since then. (In the kept tail it speaks for itself.)
        var after = own.Where(i => i > (made ?? -1) && i < cut && OnlyGoesOn(i)).Select(i =>
        {
            var said = Typed(transcript[i]);
            if (said.Length == 0) return "(an attachment, without words)";
            var alone = transcript[i].Attachments is not { Count: > 0 } && said == Words(transcript[i]);
            return alone ? said : said + " (with an attachment)";
        }).ToList();
        if (made is { } request) return request < cut ? WithGoAheads(Words(transcript[request]), after) : null;
        // Only go-aheads since the last compaction, or no message at all: its summary has what they were about.
        for (var i = Math.Min(cut, transcript.Count) - 1; i >= 0; i--)
        {
            if (!IsSummary(transcript[i])) continue;
            if (Parts((transcript[i].Content ?? "")[SummaryHeader.Length..]).Request is { } earlier)
                return WithGoAheads(after.Count == 0 ? earlier : GoalPictured(earlier) ?? earlier, after);
            break;
        }
        return after.Count > 0 ? after[^1] : null;
    }

    private static bool IsAutomatic(string said) =>
        AutomaticOpeners.Any(o => said.StartsWith(o, StringComparison.Ordinal)) || said.StartsWith(SteeringInbox.Header, StringComparison.Ordinal);

    /// <summary>The goal a request for its picture is about, null for any other request.</summary>
    private static string? GoalPictured(string request)
    {
        if (!request.StartsWith(PictureOpener, StringComparison.Ordinal)) return null;
        var start = request.IndexOf(PictureGoalAfter, StringComparison.Ordinal);
        var end = request.LastIndexOf(PictureGoalBefore, StringComparison.Ordinal);
        if (start < 0 || end < 0 || start + PictureGoalAfter.Length >= end) return null;
        return request[(start + PictureGoalAfter.Length)..end];
    }

    /// <summary><paramref name="request"/> with the go-aheads after it, each once. One carried on from an earlier compaction may
    /// have some already.</summary>
    private static string WithGoAheads(string request, IReadOnlyList<string> goAheads)
    {
        if (goAheads.Count == 0) return request;
        var asked = WithoutGoAheads(request);
        var said = asked.Length < request.Length
            ? request[(asked.Length + GoAheadMark.Length)..].Split('\n').ToList()
            : [];
        foreach (var words in goAheads)
        {
            if (!said.Contains(words)) said.Add(words);
        }
        return asked + GoAheadMark + string.Join("\n", said);
    }

    private static string WithoutGoAheads(string request)
    {
        var at = request.LastIndexOf(GoAheadMark, StringComparison.Ordinal);
        return at >= 0 ? request[..at] : request;
    }

    /// <summary>What the user wrote in a message, without what the harness put before it (a note about a rewound turn, the
    /// notes that bear on it) and after it (a background agent's report, a hint to the agent).</summary>
    internal static string Words(LlmMessage message)
    {
        var words = message.Content ?? "";
        while (true)
        {
            var trimmed = words.TrimStart();
            if (trimmed.StartsWith(RewindOpener, StringComparison.Ordinal) && trimmed.IndexOf("]\n\n", StringComparison.Ordinal) is var close and >= 0)
            {
                words = trimmed[(close + 3)..];
                continue;
            }
            if (trimmed.StartsWith(MemoryRecall.OpenTag, StringComparison.Ordinal)
                && trimmed.IndexOf(MemoryRecall.CloseTag, StringComparison.Ordinal) is var end and >= 0)
            {
                words = trimmed[(end + MemoryRecall.CloseTag.Length)..];
                continue;
            }
            break;
        }
        foreach (var opener in new[] { "\n\n[Automatic message", "\n\n[Harness note" })
        {
            var note = words.IndexOf(opener, StringComparison.Ordinal);
            if (note >= 0) words = words[..note];
        }
        return words.Trim();
    }

    /// <summary>The line that stands in for a picture that went to make room, or a file a replayed message carried.</summary>
    private static readonly Regex PictureNote = new(@"(^|\n\n?)(\([0-9]+ earlier pictures? rolled off |\[Attached: )",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

    /// <summary>The words without the lines that stand in for a picture or a file.</summary>
    private static string Typed(LlmMessage message)
    {
        var said = Words(message);
        try
        {
            var match = PictureNote.Match(said);
            return match.Success ? said[..match.Index].Trim() : said;
        }
        catch (RegexMatchTimeoutException)
        {
            return said;
        }
    }

    /// <summary>Whether a message only tells the agent to go on ("continue", as the app itself suggests after a pause): the
    /// request is what the user had asked before it.</summary>
    public static bool IsGoAhead(LlmMessage message)
    {
        var said = Typed(message);
        if (said.Length > 40) return false;
        var words = new List<string>();
        var word = new System.Text.StringBuilder();
        foreach (var c in said.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                word.Append(c);
                continue;
            }
            if (word.Length > 0) words.Add(word.ToString());
            word.Clear();
        }
        if (word.Length > 0) words.Add(word.ToString());
        var plain = string.Join(' ', words);
        return GoAheads.Contains(plain);
    }

    private static readonly HashSet<string> GoAheads = new(StringComparer.Ordinal)
    {
        "continue", "please continue", "continue please", "go on", "please go on", "keep going", "please keep going",
        "carry on", "please carry on", "resume", "proceed", "please proceed", "go", "go ahead", "please go ahead", "next",
        "try again", "retry", "yes", "yes please", "yep", "yeah", "y", "sure", "ok", "okay", "ok go", "ok continue",
        "okay continue", "yes continue", "yes go ahead", "do it",
    };

    /// <summary>A compaction summary (without its header) taken apart: the model's note, and the request carried under it.</summary>
    public static (string Note, string? Request) Parts(string summary)
    {
        var mark = summary.IndexOf("\n\n" + RequestHeader + "\n", StringComparison.Ordinal);
        if (mark < 0) return (summary, null);
        var request = summary[(mark + RequestHeader.Length + 3)..];
        return (summary[..mark], request.Length == 0 ? null : request);
    }

    /// <summary><paramref name="s"/> in at most <paramref name="maxChars"/> characters: its start and its end, with the gap marked.
    /// A long message opens with what is asked, and a command's output ends with what went wrong. (What is already that short
    /// comes back as it is, so a request carried through many compactions is cut once.)</summary>
    public static string Clip(string s, int maxChars)
    {
        if (s.Length <= maxChars) return s;
        var room = Math.Max(0, maxChars - GapMark.Length);
        var head = room * 3 / 5;
        return TextUtil.Prefix(s, head) + GapMark + TextUtil.Suffix(s, room - head);
    }

    /// <summary>A message's share of the summarizing request (see <see cref="UserShare"/>).</summary>
    private static int Share(LlmMessage m) => m.Role == MessageRole.User && m.ImageSource is null ? UserShare : 1;
}
