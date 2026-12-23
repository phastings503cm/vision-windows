namespace Vision.Core;

// MARK: - /goal-resume
//
// A goal cancelled by accident (Stop, `/goal stop`) or cut off (a failure, the app closing) can be brought back with
// /goal-resume. Everything it needs is read from the chat's stored timeline, so it works after a restart too: the goal's
// text, how many rounds it ran, the task list it last wrote, and its last words. The model is told all of that and carries
// on from the first unfinished step instead of starting over.

/// <summary>How a goal stopped before it was complete.</summary>
public enum GoalEnd
{
    /// <summary>No sign of how it ended: the app closed (or crashed) mid-run, or it failed.</summary>
    Interrupted,
    /// <summary>The person pressed Stop.</summary>
    Stopped,
    /// <summary>The person sent `/goal stop` (or cancel, drop…).</summary>
    Dropped,
    /// <summary>The agent paused to ask the person something.</summary>
    Paused,
    /// <summary>It gave up after too many errors in a row (see <see cref="GoalProtocol.MaxConsecutiveErrors"/>).</summary>
    Failed,
}

/// <summary>What an unfinished goal had got done, read back from its chat.</summary>
/// <param name="Goal">The goal's text.</param>
/// <param name="Rounds">Rounds it ran (its kickoffs and continuations), at least 1.</param>
/// <param name="Steps">The task list it last wrote with todo_write; empty when it wrote none.</param>
/// <param name="LastReply">The end of the agent's last reply while it worked, if any.</param>
/// <param name="End">How it stopped.</param>
/// <param name="Reason">Why, when that is known: the agent's question for a pause, the error a failure ended on.</param>
public sealed record GoalProgress(string Goal, int Rounds, IReadOnlyList<TodoItem> Steps, string? LastReply, GoalEnd End, string? Reason = null)
{
    public int StepsDone => Steps.Count(s => s.Status == TodoStatus.Completed);
}

public static class GoalRecall
{
    /// <summary>How a goal's kickoff shows in the chat; longest first ("🎯 /goal (resuming) " also starts with "🎯 /goal ").</summary>
    public const string ResumingPrefix = "🎯 /goal (resuming) ";
    public const string KickoffPrefix = "🎯 /goal ";
    /// <summary>The notice a finished goal leaves: nothing before it is resumable.</summary>
    public const string CompletePrefix = "✅ Goal complete";
    public const string DroppedPrefix = "Dropped the goal";
    public const string PausedPrefix = "⏸ Goal paused";
    public const string StoppedPrefix = "Stopped.";
    /// <summary>Force Stop's notice: a stop like any other for the goal it cut off.</summary>
    public const string ForceStoppedPrefix = "Force-stopped.";
    /// <summary>The notice the Resume Goal bar's ✕ leaves ("Goal forgotten: …"): like a completion, nothing before it is resumable.</summary>
    public const string ForgottenPrefix = "Goal forgotten";
    /// <summary>What comes before the agent's question in a paused goal's notice.</summary>
    private const string NeedsYouMarker = "the agent needs you: ";
    /// <summary>How much of the error a failed goal ended on goes back to the model.</summary>
    public const int ReasonChars = 300;

    /// <summary>How a prompt the model never received reads in the transcript (the app turns its user row into this notice).
    /// A goal stopped before its first reply leaves its kickoff like that, and it is still the goal's start.</summary>
    public const string UndeliveredPrefix = "Not delivered to the model: ";

    /// <summary>How much of the agent's last reply goes back to it on resume.</summary>
    public const int LastReplyChars = 1200;

    public const string NothingToResume =
        "There's no unfinished goal in this chat to resume. Start one with `/goal <what you want done>`.";

    public static string AlreadyRunning(string goal) =>
        $"The goal “{TextUtil.Prefix(goal, 80)}” is already running — there is nothing to resume.";

    /// <summary>The goal text of a kickoff row ("🎯 /goal …" or "🎯 /goal (resuming) …"), else null.</summary>
    public static string? KickoffGoal(string text)
    {
        foreach (var prefix in new[] { ResumingPrefix, KickoffPrefix })
        {
            if (!text.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var goal = text[prefix.Length..].Trim();
            return goal.Length == 0 ? null : goal;
        }
        return null;
    }

    /// <summary>The chat's most recent goal that did not finish, with its progress — or null when the latest goal completed or
    /// there never was one. A dropped goal counts (that is what /goal-resume is for); a resumed goal's earlier runs count
    /// toward its rounds, back to the /goal that started it.</summary>
    public static GoalProgress? Find(IReadOnlyList<LogItemRow> stored)
    {
        // A message the model never received is still what the person sent: read it as their row again.
        var rows = stored.Select(row => row.Kind == "notice" && (row.Text ?? "").StartsWith(UndeliveredPrefix, StringComparison.Ordinal)
            ? row with { Kind = "user", Text = row.Text![UndeliveredPrefix.Length..] }
            : row).ToList();
        // The newest kickoff, unless a completion came after it.
        var last = -1;
        string? goal = null;
        for (var i = rows.Count - 1; i >= 0; i--)
        {
            if (IsNotice(rows[i]) && Ends(rows[i])) return null;
            if (rows[i].Kind == "user" && KickoffGoal(rows[i].Text ?? "") is { } found)
            {
                (last, goal) = (i, found);
                break;
            }
        }
        if (goal is null) return null;

        // Back to where this goal began: earlier "(resuming)" runs of the same goal, up to its first /goal.
        var start = last;
        while (Starts(rows[start], ResumingPrefix))
        {
            var earlier = -1;
            for (var k = start - 1; k >= 0; k--)
            {
                if (IsNotice(rows[k]) && Ends(rows[k])) break;
                if (rows[k].Kind != "user" || KickoffGoal(rows[k].Text ?? "") is not { } other) continue;
                if (other == goal) earlier = k;
                break;
            }
            if (earlier < 0) break;
            start = earlier;
        }

        // Walk the goal's runs. A run starts at a kickoff, a "↻" round, or the answer to a pause, and ends at the notice that
        // closed it (Stopped, Dropped, Paused) or at an ordinary message the person sent instead. Only the runs' own rows
        // count: what the chat said about something else after the goal stopped is not its progress.
        var rounds = 0;
        IReadOnlyList<TodoItem> steps = [];
        string? lastReply = null;
        var end = GoalEnd.Interrupted;
        string? reason = null;
        var inRun = false;
        var closed = false; // an ordinary message came after the last run: later notices are not about the goal
        // The run's verdict was in (goal_complete, or the marker) and nothing but showing its work came after it: a quit or a crash then
        // leaves nothing unfinished to come back to — unless the user wrote to it meanwhile (Vision for macOS 0.26, 9113db1).
        var verdict = false;
        for (var i = start; i < rows.Count; i++)
        {
            var row = rows[i];
            var text = row.Text ?? "";
            // A tool the run called after an error: the run went on, so that error did not end it.
            if (end == GoalEnd.Failed && inRun && row.Kind == "tool") (end, reason) = (GoalEnd.Interrupted, null);
            switch (row.Kind)
            {
                // A message the agent read mid-run, or a "how's it going?" question answered while it worked, belongs to
                // that run: it neither starts a round nor ends the run.
                case "user" when row.Steered:
                    verdict = false;
                    break;
                case "user" when KickoffGoal(text) == goal:
                case "user" when !closed && (text.StartsWith("↻ round ", StringComparison.Ordinal)
                                             || text.StartsWith("↻ validation", StringComparison.Ordinal)):
                // The answer to a pause carries the goal on: it is a round of its own.
                case "user" when !inRun && !closed && end == GoalEnd.Paused:
                    rounds++;
                    (inRun, closed, end, reason, verdict) = (true, false, GoalEnd.Interrupted, null, false);
                    break;
                case "user":
                    inRun = false;
                    closed = true;
                    break;
                case "notice" or "error" when !closed:
                    var ending = Starts(row, DroppedPrefix) ? GoalEnd.Dropped
                        : Starts(row, StoppedPrefix) || Starts(row, ForceStoppedPrefix) ? GoalEnd.Stopped
                        : Starts(row, PausedPrefix) ? GoalEnd.Paused
                        : (GoalEnd?)null;
                    if (ending is { } how)
                    {
                        end = how;
                        reason = how == GoalEnd.Paused ? PauseReason(text) : null;
                        inRun = false;
                    }
                    // An error the run ended on (the last of too many in a row). A round that failed and was retried says
                    // "Round N failed", and the next round starts a run of its own.
                    else if (row.Kind == "error" && inRun && !text.StartsWith("Round ", StringComparison.Ordinal)
                             && !text.StartsWith("⚠️ Validation failed", StringComparison.Ordinal) && text.Trim().Length > 0)
                    {
                        end = GoalEnd.Failed;
                        reason = TextUtil.Prefix(text.Trim(), ReasonChars);
                    }
                    break;
                case "tool" when inRun && row.ToolName == TodoWriteTool.ToolName && ParseTaskList(row.Output) is { } list:
                    steps = list;
                    break;
                case "tool" when inRun && row.ToolName == GoalCompleteTool.ToolName && !row.IsError
                                 && (row.Output ?? "").StartsWith("Goal marked complete", StringComparison.Ordinal):
                    verdict = true;
                    break;
                case "assistant" when inRun && GoalProtocol.StripThinking(text).Trim() is { Length: > 0 } reply:
                    lastReply = reply;
                    if (GoalProtocol.Status(reply) is GoalStatus.Complete) verdict = true;
                    // The run went on after an error: that error did not end it.
                    if (end == GoalEnd.Failed) (end, reason) = (GoalEnd.Interrupted, null);
                    break;
            }
        }

        if (verdict && end == GoalEnd.Interrupted) return null;
        return new GoalProgress(goal, Math.Max(rounds, 1), steps,
            lastReply is null ? null : TextUtil.Suffix(lastReply, LastReplyChars), end, reason);
    }

    /// <summary>The agent's question in a paused goal's notice ("⏸ Goal paused — the agent needs you: which region?\nReply here…"),
    /// or what made the goal pause when it was not a question.</summary>
    private static string? PauseReason(string notice)
    {
        var at = notice.IndexOf(NeedsYouMarker, StringComparison.Ordinal);
        if (at < 0)
            return notice.Contains("going in circles", StringComparison.Ordinal) ? "the agent was going in circles" : null;
        var why = notice[(at + NeedsYouMarker.Length)..];
        // The notice's own last line says what to do next; it is not part of the question.
        var hint = why.LastIndexOf("\nReply", StringComparison.Ordinal);
        if (hint >= 0) why = why[..hint];
        why = why.Trim();
        return why.Length == 0 ? null : why;
    }

    /// <summary>One line for the Resume Goal bar and the plan panel: "Stopped after 4 rounds · 3 of 5 steps done".</summary>
    public static string ProgressLine(GoalProgress progress)
    {
        var how = progress.End switch
        {
            GoalEnd.Stopped => "Stopped",
            GoalEnd.Dropped => "Dropped",
            GoalEnd.Paused => "Paused",
            GoalEnd.Failed => "Failed",
            _ => "Interrupted",
        };
        var line = $"{how} after {progress.Rounds} round{(progress.Rounds == 1 ? "" : "s")}";
        return progress.Steps.Count > 0 ? line + $" · {progress.StepsDone} of {progress.Steps.Count} steps done" : line;
    }

    /// <summary>The task list a todo_write result reports ("Task list updated: 1 of 3 done.\n1. ✓ …\n2. ◐ …\n3. ☐ …", or before 0.26
    /// "Task list updated:\n✓ …\n◐ …\n☐ …"); empty for "Task list
    /// cleared."; null for anything else (an error, or an older Claude Code row that kept the CLI's own wording).</summary>
    public static IReadOnlyList<TodoItem>? ParseTaskList(string? output)
    {
        if (output is null) return null;
        var text = output.TrimStart();
        if (text.StartsWith("Task list cleared.", StringComparison.Ordinal)) return [];
        if (!text.StartsWith("Task list updated:", StringComparison.Ordinal)) return null;
        var steps = new List<TodoItem>();
        foreach (var raw in TextUtil.Lines(TextUtil.NormalizeNewlines(text)).Skip(1))
        {
            var line = raw.TrimEnd();
            // Since 0.26 the list is numbered ("2. ✓ Add the option", WorkPlan.Shown); before, it wasn't.
            var dot = line.IndexOf(". ", StringComparison.Ordinal);
            if (dot is > 0 and < 5 && line[..dot].All(char.IsAsciiDigit)) line = line[(dot + 2)..];
            TodoStatus? status = line.StartsWith("✓ ", StringComparison.Ordinal) ? TodoStatus.Completed
                : line.StartsWith("◐ ", StringComparison.Ordinal) ? TodoStatus.InProgress
                : line.StartsWith("☐ ", StringComparison.Ordinal) ? TodoStatus.Pending
                : null;
            // The list ends where the tool result's other notes begin.
            if (status is null) break;
            var content = line[2..].Trim();
            if (content.Length > 0) steps.Add(new TodoItem((steps.Count + 1).ToString(), content, status.Value));
        }
        return steps;
    }

    /// <summary>What the chat says as the goal comes back.</summary>
    public static string Notice(GoalProgress progress) =>
        $"↩ Resuming the goal “{TextUtil.Prefix(progress.Goal, 80)}” where it {EndWord(progress.End)} — round {progress.Rounds + 1}" +
        (progress.Steps.Count > 0 ? $", {progress.StepsDone} of {progress.Steps.Count} steps done." : ".");

    /// <summary>The kickoff the model gets: the goal as before, with what it had already done and where it stopped.</summary>
    public static string ResumeMessage(GoalProgress progress)
    {
        var lines = new List<string>
        {
            $"[Resuming] The user brought this goal back with /goal-resume after it {EndWord(progress.End)}{ReasonText(progress)} " +
            $"You worked on it for {progress.Rounds} round{(progress.Rounds == 1 ? "" : "s")} earlier in this conversation.",
        };
        if (progress.Steps.Count > 0)
        {
            lines.Add("");
            lines.Add($"Your task list when it stopped ({progress.StepsDone} of {progress.Steps.Count} done):");
            lines.AddRange(progress.Steps.Select(s => s.Status switch
            {
                TodoStatus.Completed => "✓ ",
                TodoStatus.InProgress => "◐ ",
                _ => "☐ ",
            } + s.Content));
            lines.Add("Put the plan back with `todo_write` if it isn't there, and carry on from the first step that is not done — " +
                      "do not redo the finished ones.");
        }
        if (progress.LastReply is { } reply)
        {
            lines.Add("");
            lines.Add("The last thing you wrote before it stopped:");
            lines.Add("<last_reply>");
            lines.Add(reply);
            lines.Add("</last_reply>");
        }
        lines.Add("");
        lines.Add("Do not start over: check the current state — files, builds, tests, and anything the user said since — and " +
                  "continue from where you left off.");
        return string.Join("\n", lines) + "\n\n\n" + GoalProtocol.Kickoff(progress.Goal);
    }

    private static string EndWord(GoalEnd end) => end switch
    {
        GoalEnd.Stopped => "was stopped",
        GoalEnd.Dropped => "was dropped",
        GoalEnd.Paused => "paused",
        GoalEnd.Failed => "failed on an error",
        _ => "was interrupted",
    };

    /// <summary>": why." after the end word, for a pause or a failure whose reason is known; otherwise ".".</summary>
    private static string ReasonText(GoalProgress progress)
    {
        if (progress.End is not (GoalEnd.Paused or GoalEnd.Failed) || progress.Reason is not { Length: > 0 } why) return ".";
        why = why.ReplaceLineEndings(" ").Trim();
        return ": " + why + (why.EndsWith('.') || why.EndsWith('?') || why.EndsWith('!') ? "" : ".");
    }

    private static bool IsNotice(LogItemRow row) => row.Kind is "notice" or "error";

    /// <summary>A notice after which nothing earlier is resumable: the goal completed, or the person forgot it.</summary>
    private static bool Ends(LogItemRow row) => Starts(row, CompletePrefix) || Starts(row, ForgottenPrefix);

    private static bool Starts(LogItemRow row, string prefix) => (row.Text ?? "").StartsWith(prefix, StringComparison.Ordinal);
}
