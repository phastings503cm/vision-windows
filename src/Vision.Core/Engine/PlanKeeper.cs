namespace Vision.Core;

// MARK: - A run and its plan
//
// The prompt asks for a step to be ticked as soon as it is done. A model deep in a debugging session forgets, and the plan on screen
// stands still while the work goes on. This is the backstop, in the spirit of FollowThrough: it knows the plan as it is now and how
// much work was done since the plan last heard of any. After FirstReminder steps of work it has the engine put a line under a tool's
// result; if nothing comes of it, the next one waits twice as long. (What a run leaves open at its end is asked about once, see
// ClosingAsk.)
//
// Only the run's own plan counts: one it wrote, or one it was started to carry on with. A list left over from some earlier request is
// nobody's to tick here. In between is a plan nobody has begun when the user writes something else than "go on": "looks good, build
// it" is about the plan, "what does this error mean?" isn't. Such a plan is taken for the run's own only as far as it can do no harm
// (IsAGuess), until a call to todo_write says that it is. The same as Vision for macOS (PlanKeeper.swift, 0.26).

public sealed class PlanKeeper
{
    /// <summary>Steps with work in them, and none on the plan, before the first reminder.</summary>
    public const int FirstReminder = 6;
    /// <summary>Tools that are no work on a step: they keep the plan itself, or only wait. And a goal's verdict (Vision for Windows'
    /// goal_complete and goal_blocked) only says how the goal stands, as the Mac's GOAL_COMPLETE line does in words: a run that did
    /// nothing else hasn't begun a plan it carries on with, and isn't asked to settle it.</summary>
    public static readonly IReadOnlySet<string> IdleTools = new HashSet<string>(StringComparer.Ordinal)
    {
        TodoWriteTool.ToolName, AgentStatusTool.ToolName, GoalCompleteTool.ToolName, GoalBlockedTool.ToolName,
    };

    /// <summary>The plan as it is now.</summary>
    public IReadOnlyList<TodoItem> Plan { get; private set; }
    /// <summary>This run is working on it.</summary>
    public bool IsOurs { get; private set; }
    /// <summary>That is only likely: nobody has said so yet.</summary>
    public bool IsAGuess { get; private set; }
    private int _updates;
    /// <summary>What the run has done for the plan: only looked at things and run commands, or changed files.</summary>
    private bool _looked;
    private bool _changed;
    private bool _workedThisStep;
    /// <summary>Steps with work since the plan last changed, or since the last reminder, and how many bring the next one.</summary>
    private int _unnoted;
    private int _patience = FirstReminder;

    /// <param name="carriedOn">The run goes on with the work <paramref name="plan"/> was made for.</param>
    /// <param name="maybeCarriedOn">It may well.</param>
    public PlanKeeper(IReadOnlyList<TodoItem>? plan = null, bool carriedOn = false, bool maybeCarriedOn = false)
    {
        Plan = plan ?? [];
        IsOurs = (carriedOn || maybeCarriedOn) && Plan.Count > 0;
        IsAGuess = IsOurs && !carriedOn;
        _updates = IsOurs ? 1 : 0;
    }

    /// <summary>A tool ran; <paramref name="todos"/> is what it made of the plan, if anything, and <paramref name="changedFiles"/>
    /// whether it changed any.</summary>
    public void Note(string tool, IReadOnlyList<TodoItem>? todos, bool changedFiles = false)
    {
        if (todos is not null)
        {
            Plan = todos;
            IsOurs = todos.Count > 0;
            IsAGuess = false;
            _updates++;
            _workedThisStep = false;
            _unnoted = 0;
            _patience = FirstReminder;
            return;
        }
        if (!IsOurs || IdleTools.Contains(tool)) return;
        // (By what came of it: `dir` goes through the same tool as the build.)
        if (changedFiles) _changed = true;
        else _looked = true;
        _workedThisStep = true;
    }

    /// <summary>One reply's tools have all run: the line to put under the last result when the plan has been forgotten.</summary>
    public string? StepEnded()
    {
        if (!_workedThisStep) return null;
        _workedThisStep = false;
        _unnoted++;
        if (!HasOpenSteps || _unnoted < _patience || (IsAGuess && !_changed)) return null;
        _unnoted = 0;
        _patience *= 2;
        return Reminder(Plan, IsAGuess);
    }

    public bool HasOpenSteps => IsOurs && WorkPlan.Open(Plan).Count > 0;

    /// <summary>The work the plan is for has begun. A plan that was only asked for ("how would you go about it?") may rightly be left with
    /// every step open, also when the model looked around for it (with dir or git log, say) or marked where it would start. And one that
    /// may not be this run's at all takes a changed file.</summary>
    public bool HasBegun
    {
        get
        {
            if (!IsOurs) return false;
            if (_changed) return true;
            return !IsAGuess && (_looked || _updates > 1) && Plan.Any(s => s.Status != TodoStatus.Pending);
        }
    }

    public static string Reminder(IReadOnlyList<TodoItem> plan, bool isAGuess = false)
    {
        if (WorkPlan.Current(plan) is not { } current) return "";
        var (number, step) = current;
        if (isAGuess)
            return $"[Automatic note on the plan the user sees, still open: {Steps(plan)}. If you are working on it, tick what is " +
                   $"done and mark the step you are on, like this: todo_write {WorkPlan.Tick(number, plan)}. If this is about " +
                   "something else, leave it as it is.]";
        const string opener = "[Automatic note on your plan: ";
        if (step.Status != TodoStatus.InProgress)
            return opener + $"no step is marked as started. Still open: {Steps(plan)}. Tick what is done and mark the " +
                   $"one you are on, like this: todo_write {WorkPlan.Tick(number, plan)}.]";
        return opener + $"step {number} of {plan.Count} is still marked as in progress: {Clipped(step.Content)}. If it is " +
               $"done and checked, tick it now: todo_write {WorkPlan.Tick(number, plan)}. If it isn't, carry on.]";
    }

    /// <summary>The open steps in one line: "2. Wire the flag; 3. Test it".</summary>
    public static string Steps(IReadOnlyList<TodoItem> plan, int limit = 8)
    {
        var left = WorkPlan.Open(plan);
        var line = string.Join("; ", left.Take(limit).Select(s => $"{s.Number}. {Clipped(s.Step.Content)}"));
        if (left.Count > limit) line += $"; and {left.Count - limit} more";
        return line;
    }

    private static string Clipped(string text) => text.Length > 100 ? text[..97] + "…" : text;
}
