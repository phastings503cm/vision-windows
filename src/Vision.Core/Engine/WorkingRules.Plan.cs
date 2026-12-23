namespace Vision.Core;

// MARK: - Keeping a plan, and showing the work (Vision for macOS 0.26)
//
// The chat's prompt carries Persistence and Plan always, Screen when the screen tools are on, and Showing when the user wants to see
// the work as it goes. A subagent's prompt has Persistence and Screen the same, and a shorter word on plans. The same words as Vision
// for macOS (WorkingRules.swift, FollowThrough.handsTurnBack).

public static partial class WorkingRules
{
    /// <summary>Keeping a plan: the user follows the work by it, so it has to move with the work. (PlanKeeper and ClosingAsk remind a run
    /// that forgets.)</summary>
    public const string Plan =
        "--- Keeping a plan ---\n" +
        "- A small job needs no plan. When a long one has a plan (`todo_write`), the user follows the work by it.\n" +
        "- Before you start a step, mark it: {\"current\":2}. As soon as it is done and checked, tick it and start the next " +
        "one in the same call: {\"done\":[2],\"current\":3}. Don't save the ticks for the end.\n" +
        "- With each tick, tell the user in one short line what works now and what comes next.\n" +
        "- When the work turns out differently, change the plan: add the step you found, drop the one that isn't needed " +
        "({\"drop\":[4]}).\n" +
        "- Before your closing reply, settle every step: ticked if it is done and checked, dropped if it isn't needed. A " +
        "step you couldn't do stays open, and your reply says why.";

    /// <summary>The same for a subagent, whose plan nobody watches.</summary>
    public const string SubagentPlan =
        "If you keep a plan with `todo_write`, tick each step as soon as it is done and checked ({\"done\":[2],\"current\":3}), " +
        "and settle every step before your report: ticked, dropped, or named there as not done. A small job needs no plan.";

    /// <summary>Capturing the work before the closing reply, with what this chat may use without a question. The chat puts what was
    /// captured after the last change on a card under the reply; a run that captured nothing is asked for it at its end (ClosingAsk),
    /// which costs another step or two. <paramref name="acts"/>: it may use the keyboard and the mouse without a question.
    /// <paramref name="sees"/>: its model is given the pictures.</summary>
    public static string Showing(GoalScreenshot.Means means, bool acts = false, bool sees = true)
    {
        var ways = new List<string>();
        if (means.Browser) ways.Add("`browser_screenshot` for a page (opened from this PC: localhost, or the file)");
        if (means.Device) ways.Add("`device_screenshot` for a phone app");
        if (means.Screen) ways.Add("`screenshot` with `window` for an app or a game");
        if (means.Files) ways.Add("`view_image` for a picture file you made");
        var rules = "--- Showing the work ---\n" +
                    "- The user sees your newest captures of the work under your closing reply. So when you changed something people can " +
                    $"see, capture it as the last thing before that reply: {string.Join(", ", ways)}.\n" +
                    "- Capture the whole page or window with the change in view. One is usually enough. After another change, capture it again.";
        if (!sees)
            rules += "\n- You aren't given the pictures, only the user is. So make sure that it is up before you capture it, by what " +
                     $"you can read ({GoalScreenshot.TextLooks(means)}), and don't say how it looks.";
        if (means.Records)
        {
            rules += "\n- For what moves (a game, an animation, a drag), use `record_video` instead of a picture.";
            if (!acts) rules += " Leave out its `actions`: they need the user's permission.";
        }
        return rules + "\n- When there is nothing to see, there is nothing to capture.";
    }
}

public static partial class FollowThrough
{
    /// <summary>Whether the next move is the user's: the reply ends on a question to them, or on something it waits for. (The usual
    /// courtesy after finished work, "let me know if you'd like any changes", is neither.) <see cref="Announcement"/> leaves more
    /// replies alone than this: there a promise is in doubt, here the work is over unless the reply says it isn't.</summary>
    public static bool HandsTurnBack(string reply)
    {
        var text = WithoutCode(WithoutThinking(reply));
        var lines = text.Split('\n').Select(l => l.Trim(' ', '\t', '\r', '*', '_', '#', '>', '-', '•')).Where(l => l.Length > 0).ToList();
        // The question may stand above the choices it offers.
        foreach (var line in lines.Skip(Math.Max(0, lines.Count - 5)))
        {
            foreach (var sentence in Sentences(line))
            {
                var said = sentence.ToLowerInvariant().Replace('\u2019', '\'').Replace('\u2018', '\'');
                if (Courtesies.Any(said.Contains)) continue;
                if (said.EndsWith('?') || WaitsForUser.Any(said.Contains)) return true;
            }
        }
        return false;
    }

    /// <summary>Phrases that say the work waits for the user (<see cref="HandsTurnBack"/>).</summary>
    private static readonly string[] WaitsForUser =
    [
        "let me know which", "let me know what", "let me know how", "let me know when", "let me know whether", "let me know once",
        "tell me which", "tell me what", "tell me how", "tell me when", "tell me whether", "should i", "shall i",
        "i'll wait", "i will wait", "wait for you", "waiting for you", "waiting on you", "i need you to", "i'll need you",
        "i need your", "i'll need your", "need to know", "your confirmation", "you confirm", "your approval", "you approve",
        "your go-ahead", "say the word", "before i continue", "before i go on", "before i proceed", "once you ",
        "when you're ready", "when you are ready",
    ];

    /// <summary>What a finished reply often closes with.</summary>
    private static readonly string[] Courtesies = ["anything else", "let me know if", "feel free", "happy to help", "glad to help"];
}
