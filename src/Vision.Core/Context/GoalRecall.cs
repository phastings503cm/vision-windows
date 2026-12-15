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
}

/// <summary>What an unfinished goal had got done, read back from its chat.</summary>
/// <param name="Goal">The goal's text.</param>
/// <param name="Rounds">Rounds it ran (its kickoffs and continuations), at least 1.</param>
/// <param name="Steps">The task list it last wrote with todo_write; empty when it wrote none.</param>
/// <param name="LastReply">The end of the agent's last reply while it worked, if any.</param>
/// <param name="End">How it stopped.</param>
public sealed record GoalProgress(string Goal, int Rounds, IReadOnlyList<TodoItem> Steps, string? LastReply, GoalEnd End)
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

    /// <summary>How a prompt the model never received reads in the transcript (the app turns its user row into this notice).
    /// A goal stopped before its first reply leaves its kickoff like that, and it is still the goal's start.</summary>
    public const string UndeliveredPrefix = "Not delivered to the model: ";

    /// <summary>How much of the agent's last reply goes back to it on resume.</summary>
    public const int LastReplyChars = 800;

    public const string NothingToResume =
        "There is no stopped goal to resume in this chat. Start one with `/goal <what you want done>`.";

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
            if (IsNotice(rows[i]) && Starts(rows[i], CompletePrefix)) return null;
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
                if (IsNotice(rows[k]) && Starts(rows[k], CompletePrefix)) break;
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
        var inRun = false;
        var closed = false; // an ordinary message came after the last run: later notices are not about the goal
        for (var i = start; i < rows.Count; i++)
        {
            var row = rows[i];
            var text = row.Text ?? "";
            switch (row.Kind)
            {
                case "user" when KickoffGoal(text) == goal:
                case "user" when !closed && (text.StartsWith("↻ round ", StringComparison.Ordinal)
                                             || text.StartsWith("↻ validation", StringComparison.Ordinal)):
                // The answer to a pause carries the goal on: it is a round of its own.
                case "user" when !inRun && !closed && end == GoalEnd.Paused:
                    rounds++;
                    (inRun, closed, end) = (true, false, GoalEnd.Interrupted);
                    break;
                case "user":
                    inRun = false;
                    closed = true;
                    break;
                case "notice" or "error" when !closed:
                    var ending = Starts(row, DroppedPrefix) ? GoalEnd.Dropped
                        : Starts(row, StoppedPrefix) ? GoalEnd.Stopped
                        : Starts(row, PausedPrefix) ? GoalEnd.Paused
                        : (GoalEnd?)null;
                    if (ending is { } how)
                    {
                        end = how;
                        inRun = false;
                    }
                    break;
                case "tool" when inRun && row.ToolName == TodoWriteTool.ToolName && ParseTaskList(row.Output) is { } list:
                    steps = list;
                    break;
                case "assistant" when inRun && GoalProtocol.StripThinking(text).Trim() is { Length: > 0 } reply:
                    lastReply = reply;
                    break;
            }
        }

        return new GoalProgress(goal, Math.Max(rounds, 1), steps,
            lastReply is null ? null : TextUtil.Suffix(lastReply, LastReplyChars), end);
    }

    /// <summary>The task list a todo_write result reports ("Task list updated:\n✓ …\n◐ …\n☐ …"); empty for "Task list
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
            $"[Resuming] The user brought this goal back with /goal-resume after it {EndWord(progress.End)}. You worked on it for " +
            $"{progress.Rounds} round{(progress.Rounds == 1 ? "" : "s")} earlier in this conversation.",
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
            lines.Add("Keep this list (update it with `todo_write`) and carry on from the first step that is not done — " +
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
        _ => "was interrupted",
    };

    private static bool IsNotice(LogItemRow row) => row.Kind is "notice" or "error";

    private static bool Starts(LogItemRow row, string prefix) => (row.Text ?? "").StartsWith(prefix, StringComparison.Ordinal);
}
