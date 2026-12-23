namespace Vision.Core;

// MARK: - What a run is asked about before it ends
//
// A run ends with the reply that calls no tools. Sometimes that reply is good and something beside it was left open: the plan still
// shows two steps that were done long ago, or the page was changed and nobody has seen how it looks now. Such a run is asked about it
// once, in one automatic message however many reasons there are, and only when nobody else has the next word: not when the reply asks
// the user something, not while background agents are still at it, not over a goal the model calls blocked (Engine.RunCoreAsync,
// ClosingReasons).
//
// The answer is about the housekeeping, so it must not take the place of the reply the user is reading, or of a goal's verdict
// (Ending). There are three ways it can go:
// - It only settles its plan. Its words and calls stay off the screen (the plan shows its own ticks), and the closing reply stays the
//   run's last word.
// - It brings its work up to show it (Showing). The chat sees what it does, and what it says when that is more than its closing reply
//   once again, which stays the last word here too. Nobody asked for the picture, so this asks the user for nothing, says nothing about
//   the goal, and is given up when it takes too long.
// - It goes back to work. Everything shows as usual, and a new answer counts, but a verdict is never lost to one that has none.
// Two things come from the user meanwhile. What they write is what the run goes on with, and the answer to it is its last word. And
// Stop only stops this: the closing reply was there before. The same as Vision for macOS (ClosingAsk.swift, 0.26).

/// <summary>A picture or a clip of its work that a run still owes the user. The app decides whether it does (it knows what changed,
/// what was captured since, and what this chat may do without a question); the engine asks for it.</summary>
/// <param name="What">What was changed: "index.html and style.css".</param>
/// <param name="Means">The ways of capturing it that need no question.</param>
/// <param name="Moves">It has to be seen moving.</param>
/// <param name="Acts">The keyboard and the mouse may be used without a question.</param>
/// <param name="Sees">The model is given the pictures it takes. One that isn't can still take them for the user, but not judge them.
/// (The engine fills it in: it knows what its model takes.)</param>
public sealed record ShowWork(string What, GoalScreenshot.Means Means, bool Moves = false, bool Acts = false, bool Sees = true);

/// <summary>Asks the app, when a run is about to end, what it still owes; null for nothing.</summary>
public delegate Task<ShowWork?> ShowWorkCheck();

/// <summary>Something a run left open that it is asked about before it ends.</summary>
public abstract record ClosingReason
{
    /// <summary>How far the settling of a plan may go.</summary>
    public enum Settling
    {
        /// <summary>Tick it, or do what is left.</summary>
        DoTheRest,
        /// <summary>The same, if the plan is what this run was about: it was there before, and the user didn't say.</summary>
        IfItIsForThis,
        /// <summary>Only tick it: the user has said no to part of the work, which must not be tried again now.</summary>
        TickOnly,
    }

    /// <summary>Its plan has open steps.</summary>
    public sealed record OpenPlan(IReadOnlyList<TodoItem> Plan, Settling How = Settling.DoTheRest) : ClosingReason;

    /// <summary>It changed something to look at, and the user hasn't been shown how that looks now.</summary>
    public sealed record ShowsWork(ShowWork Work) : ClosingReason;

    public bool IsShowWork => this is ShowsWork;

    /// <summary>What the model is told, and asked to do about it.</summary>
    public string Request => this switch
    {
        OpenPlan open => Settle(open.Plan, open.How),
        ShowsWork shows => ShowRequest(shows.Work),
        _ => "",
    };

    private static string ShowRequest(ShowWork work)
    {
        var check = "Look at the capture: if it is blank, still loading or covered, put that right and capture it again. " +
                    "One is enough, of the whole window or page.";
        var say = "what it shows";
        if (!work.Sees)
        {
            check = "You aren't given the picture, only the user is. So make sure first, by what you can read, that it is up " +
                    "and has finished loading. Then capture it once, the whole window or page.";
            say = "what you captured, not how it looks";
        }
        return $"You changed {work.What}, and the user hasn't seen how it looks now. Bring it up the way a user would see it, " +
               "starting what it needs if it isn't running, and capture it:\n" +
               GoalScreenshot.Ways(work.Means, work.Moves, work.Acts, work.Sees) + "\n" +
               $"{check} Take it yourself, not through a subagent. The user isn't asked for permission now, so anything that " +
               "needs it is refused: use what doesn't. Leave the work as it is, and stop what you started only for this. Then say " +
               $"in one sentence {say}, or why it can't be shown. If it can't, that is fine: the work is neither unfinished nor " +
               "blocked because of it.";
    }

    private static string Settle(IReadOnlyList<TodoItem> plan, Settling settling)
    {
        var left = WorkPlan.Open(plan);
        var numbers = string.Join(",", left.Select(s => s.Number));
        var last = left.Count > 0 ? left[^1].Number : 1;
        var steps = PlanKeeper.Steps(plan);
        var tick = $"Tick what is done and checked: {{\"done\":[{numbers}]}}. Take out what isn't needed: {{\"drop\":[{last}]}}.";
        const string never = "Never tick a step that isn't done: if one waits for the user, leave it open.";
        return settling switch
        {
            Settling.IfItIsForThis =>
                $"The plan the user sees still has open steps: {steps}. If what you just did was for that plan, settle them now " +
                $"with todo_write. {tick} If a step still has to be done, do it now, then tick it. {never} If it was something " +
                "else, leave the plan as it is and reply only: OK.",
            Settling.TickOnly =>
                $"Your plan still has open steps: {steps}. The user said no to part of this, so do no more of it now, and don't " +
                $"try it another way. Only bring the plan up to date with todo_write. {tick} Leave every other step open.",
            _ =>
                $"Your plan still has open steps: {steps}. Settle them now with todo_write. {tick} If a step still has to be " +
                $"done, do it now, then tick it. {never}",
        };
    }

    /// <summary>The tools that see to it. A run that uses no others hasn't gone back to work: its closing reply stands.</summary>
    public IReadOnlySet<string> Tools => this is OpenPlan ? PlanTools : ShowingTools;

    private static readonly IReadOnlySet<string> PlanTools = new HashSet<string>(StringComparer.Ordinal) { TodoWriteTool.ToolName };

    /// <summary>Tools that see work running, and get to the right place in it.</summary>
    public static readonly IReadOnlySet<string> LookingTools = BuildLooking();

    private static HashSet<string> BuildLooking()
    {
        var tools = new HashSet<string>(StringComparer.Ordinal)
        {
            "screenshot", "view_image", RecordVideo.ToolName, "screen_watch", "list_windows", "ui_tree", "focus_app", "mouse", "keyboard",
            "inspect_process",
        };
        tools.UnionWith(BrowserCatalog.Names);
        return tools;
    }

    /// <summary>Tools that start what has to be brought up.</summary>
    private static readonly string[] CommandTools = [RunShellCommandTool.ToolName, "process_start", "process_write"];

    /// <summary>Everything it can take to bring work up and capture it. No tool that changes a file is here.</summary>
    private static readonly IReadOnlySet<string> ShowingTools = new HashSet<string>(LookingTools.Concat(CommandTools).Concat(
        ["process_read", "process_stop", "process_list", "read_file", "read_many_files", "list_directory", "glob", "grep"]), StringComparer.Ordinal);
}

/// <summary>The question a run was asked at its end, and how that is going.</summary>
public sealed class ClosingAsk
{
    /// <summary>Tags the automatic message (LlmMessage.ImageSource), so it is never taken for the user's own words.</summary>
    public const string Source = "closing";
    /// <summary>How many replies the settling may take before the run ends anyway.</summary>
    public const int MaxReplies = 3;
    /// <summary>The same for bringing the work up and capturing it: start the server, open the page, look, once more, stop it.</summary>
    public const int MaxShowingReplies = 12;
    /// <summary>And how long that may take: a few replies can each wait minutes for something that never comes up.</summary>
    public static readonly TimeSpan MaxShowingTime = TimeSpan.FromSeconds(300);
    /// <summary>Tools whose calls aren't shown while a run only settles things: what they do shows by itself.</summary>
    public static readonly IReadOnlySet<string> QuietTools = new HashSet<string>(StringComparer.Ordinal) { TodoWriteTool.ToolName };

    public IReadOnlyList<ClosingReason> Reasons { get; }
    /// <summary>The reply the run was about to end with, as it stands in the transcript.</summary>
    public LlmMessage Reply { get; }
    public string FinalText { get; }
    public string LastReplyText { get; }
    public DateTimeOffset Began { get; }

    /// <summary>The run goes on where it can be seen: it uses other tools, or it was told something new meanwhile.</summary>
    public bool GoesOn { get; set; }
    /// <summary>It did more than was asked for here, so what it says next may be a new answer.</summary>
    public bool Worked { get; set; }
    /// <summary>Somebody else said something meanwhile, which the run goes on from.</summary>
    public bool HasNews { get; private set; }
    /// <summary>It was the user.</summary>
    public bool UserWrote { get; private set; }
    public int Replies { get; set; }

    private bool AsksToShow => Reasons.Any(r => r.IsShowWork);
    private bool AsksAboutPlan => Reasons.Any(r => !r.IsShowWork);

    /// <summary>It is bringing its work up to show it, and has done nothing else.</summary>
    public bool Showing => GoesOn && !Worked && AsksToShow;

    public ClosingAsk(IReadOnlyList<ClosingReason> reasons, LlmMessage reply, string finalText, string lastReplyText, DateTimeOffset? began = null)
    {
        Reasons = reasons;
        Reply = reply;
        FinalText = finalText;
        LastReplyText = lastReplyText;
        Began = began ?? DateTimeOffset.UtcNow;
    }

    /// <summary>Its work won't come up, or only after more than a picture is worth.</summary>
    public bool TakesTooLong(DateTimeOffset? now = null) =>
        Showing && (Replies >= MaxShowingReplies || (now ?? DateTimeOffset.UtcNow) - Began >= MaxShowingTime);

    /// <summary>One message for everything that was left open.</summary>
    public static string Message(IReadOnlyList<ClosingReason> reasons)
    {
        var requests = reasons.Select(r => r.Request).ToList();
        var numbered = string.Concat(requests.Select((r, i) => $"\n{i + 1}. {r}")) + "\n";
        var what = requests.Count == 1 ? requests[0] + " " : numbered;
        const string end = "The user already has your last reply, so don't repeat it. Only if you go on with the work itself, end " +
                           "with your whole final answer again, its last line included.";
        return $"[Automatic message, not from the user: before this ends: {what}{end}]";
    }

    /// <summary>Something new came in (the user wrote, a background agent reported): the run goes on from that.</summary>
    public void Interrupted(bool byUser)
    {
        GoesOn = true;
        Worked = true;
        HasNews = true;
        if (byUser) UserWrote = true;
    }

    /// <summary>The model called these tools. (A command while there is a picture to take is for bringing the work up, or for a step of
    /// the plan that takes no more than that. It doesn't lift what holds for a picture: only a tool that isn't needed for one does, such
    /// as edit.)</summary>
    public void Called(IReadOnlyList<string> tools)
    {
        if (!tools.All(QuietTools.Contains)) GoesOn = true;
        // (Keeping its plan up to date is never more than was asked for.)
        var asked = new HashSet<string>(QuietTools, StringComparer.Ordinal);
        foreach (var reason in Reasons) asked.UnionWith(reason.Tools);
        if (!tools.All(asked.Contains)) Worked = true;
    }

    /// <summary>Whether the user may be asked for what this tool needs. Not for a picture nobody asked for: what would need a yes is
    /// refused then, and the app offers the picture instead. Work the run has gone back to may ask as ever.</summary>
    public bool MayAsk(string tool)
    {
        if (HasNews || !AsksToShow) return true;
        return Worked && !ClosingReason.LookingTools.Contains(tool);
    }

    /// <summary>What the model is told when it needed a yes that nobody is asked for. <paramref name="saidNo"/>: the user has already
    /// turned down part of this work.</summary>
    public string NotAsked(bool saidNo)
    {
        const string needs = "Not done: this needs the user's permission, and ";
        if (saidNo) return needs + "they have already said no to part of this work. Leave it, and leave its step open.";
        var show = needs + "they aren't asked while you only show your work. Show it in a way that needs none, or say in one " +
                   "sentence why you can't.";
        return AsksAboutPlan ? show + " If it is for a step of your plan, leave that step open and say so." : show;
    }

    /// <summary>What the run ends with: the reply from before the question, unless it has a new one that counts for more. A verdict on
    /// a goal only gives way to another verdict, or to the answer to something the user wrote since. <paramref name="stepsOpen"/>: its
    /// plan still has steps to do.</summary>
    public (string FinalText, string LastReplyText) Ending(string finalText, string lastReplyText, bool stepsOpen = false)
    {
        var stays = (FinalText, LastReplyText);
        var fresh = (finalText, lastReplyText);
        if (lastReplyText == LastReplyText) return stays;
        if (UserWrote) return fresh;
        var before = GoalProtocol.Status(LastReplyText);
        var after = GoalProtocol.Status(lastReplyText);
        if (Worked) return before is GoalStatus.Working || after is not GoalStatus.Working ? fresh : stays;
        // It only saw to what it was asked about. How a picture went is no verdict on the goal ("GOAL_BLOCKED: I can't open a
        // browser"), but a step of the plan that turns out not to be possible is.
        if (!AsksAboutPlan || SameKind(after, before)) return stays;
        return after switch
        {
            GoalStatus.Complete => fresh,
            GoalStatus.Blocked => stepsOpen || !AsksToShow ? fresh : stays,
            _ => stays,
        };
    }

    private static bool SameKind(GoalStatus a, GoalStatus b) => a.GetType() == b.GetType();

    /// <summary>Whether what the model wrote instead of settling is worth showing. Mostly it says its closing reply once more, or "Done."
    /// about its plan, which shows that itself.</summary>
    public bool IsNews(string answer)
    {
        var said = Words(answer);
        if (said.Count == 0) return false;
        var verdict = GoalProtocol.Status(answer);
        if (verdict is not GoalStatus.Working && !SameKind(verdict, GoalProtocol.Status(LastReplyText))) return true;
        if (!AsksToShow && said.Count < 4) return false;
        var known = Words(LastReplyText).ToHashSet(StringComparer.Ordinal);
        var old = said.Count(known.Contains);
        return old < 0.8 * said.Count;
    }

    private static List<string> Words(string text)
    {
        var words = new List<string>();
        var word = new System.Text.StringBuilder();
        foreach (var c in FollowThrough.WithoutThinking(text).ToLowerInvariant())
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
        return words;
    }

    /// <summary>The transcript once it is settled: without the question, and with the closing reply last again, where the next turn
    /// looks for it. (A compaction in between may have folded both away.)</summary>
    public List<LlmMessage> Settled(IReadOnlyList<LlmMessage> messages)
    {
        var output = messages.ToList();
        var asked = output.FindLastIndex(m => m.ImageSource == Source);
        if (asked >= 0)
        {
            output.RemoveAt(asked);
            if (asked > 0 && output[asked - 1] == Reply) output.RemoveAt(asked - 1);
        }
        if (output.Count == 0 || output[^1] != Reply) output.Add(Reply);
        return output;
    }
}

/// <summary>Whether the user has said no to something in this run since they last wrote. What a run left open at its end isn't tried
/// again over their no. (Behind a lock: tools and subagents that run side by side ask too.)</summary>
public sealed class Refusals
{
    private readonly Lock _lock = new();
    private bool _saidNo;

    public bool Any
    {
        get
        {
            lock (_lock) return _saidNo;
        }
    }

    public void Forget()
    {
        lock (_lock) _saidNo = false;
    }

    /// <summary><paramref name="gate"/>, with every no noted.</summary>
    public PermissionGate Noting(PermissionGate gate) => async (id, name, detail) =>
    {
        var yes = await gate(id, name, detail).ConfigureAwait(false);
        if (!yes)
        {
            lock (_lock) _saidNo = true;
        }
        return yes;
    };
}

/// <summary>What a run has to do with the chat's plan: its steps as they stand, and whether the run goes on with the work it was made
/// for (<paramref name="CarriesOn"/>), or may well (<paramref name="MayCarryOn"/>: the user didn't say).</summary>
public sealed record RunPlan(IReadOnlyList<TodoItem> Steps, bool CarriesOn = false, bool MayCarryOn = false);

/// <summary>What RunAsync hands its run about the end, and what the run hands back for a Stop that comes while it only settles its
/// plan or shows its work after its closing reply.</summary>
internal sealed class ClosingRun(RunPlan? plan, ShowWorkCheck? toShow)
{
    public RunPlan? Plan { get; } = plan;
    public ShowWorkCheck? ToShow { get; } = toShow;
    /// <summary>Whether the run had its closing reply and has only seen to what it was asked since.</summary>
    public Func<bool>? CanSettle { get; set; }
    /// <summary>The run's result then: its closing reply, as it was.</summary>
    public Func<RunResult>? SettleOnStop { get; set; }

    public bool CanSettleOnStop => CanSettle?.Invoke() == true && SettleOnStop is not null;
}
