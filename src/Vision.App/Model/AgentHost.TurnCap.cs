using Vision.Core;

namespace Vision.App.Model;

// MARK: - Chats run until they're done
//
// A chat turn has no step cap unless the user set one (Settings › General › Cap how long a turn can run): it works until it is
// done, the user presses Stop, an error ends it, or it goes in circles (StallTracker, and the engine's CircleWatch for the long
// circles). The engine still checkpoints every 30 steps, which gives a long run a fresh compaction allowance, but never stops at
// one. With a cap, the turn pauses there and says so; "continue" carries on. A /goal or a task-list task isn't held to the cap:
// it works in rounds of up to 100 steps, saving its progress between them, and goes on by itself. Taking a picture of a finished
// goal gets a round's worth of steps too, whatever the cap: a small one could be used up starting the app.
//
// When a turn stops before its work is done and leaves it to the user how to go on — at the cap, going in circles, short of
// what it said it would do — background agents finishing don't start the chat again, as after Stop. Otherwise a chat waiting
// for its background agents carries on each time they finish: without a cap as long as they bring something new, and with a
// cap, or when they bring nothing new, three times in a row at most. On a plan for interactive use only, it asks instead.
// The same rules and words as Vision for macOS (0.25: AppTransport.stepCap, continueAfterBackgroundAgents).

public sealed partial class AgentHost
{
    /// <summary>The most steps one round of a /goal or a task-list task takes (Vision for macOS: goalRoundSteps).</summary>
    public const int GoalRoundSteps = 100;

    /// <summary>How often a turn without a cap checkpoints: a fresh compaction allowance, never a stop.</summary>
    private const int UncappedSegmentSteps = 30;

    /// <summary>What bounds one run of the engine: its step limit, whether reaching it is only a checkpoint, and how many
    /// checkpoints it may pass (0 = no limit).</summary>
    internal readonly record struct StepLimits(int MaxIterations, bool ContinueAfterLimit, int MaxCheckpoints)
    {
        public bool Matches(EngineConfig config) =>
            config.MaxIterations == MaxIterations && config.ContinueAfterLimit == ContinueAfterLimit && config.MaxCheckpoints == MaxCheckpoints;
    }

    private static readonly StepLimits Uncapped = new(UncappedSegmentSteps, ContinueAfterLimit: true, MaxCheckpoints: 0);

    /// <summary>The step limits of the chat's next run: a goal's rounds, a picture's round, the user's cap, or none.</summary>
    internal StepLimits StepLimitsFor(SessionVM vm)
    {
        if (vm.Goal is not null) return new(GoalRoundSteps, false, 0);
        var cap = Config.TurnStepCap;
        if (IsTakingScreenshot(vm.Id)) return cap is { } steps ? new(Math.Max(steps, GoalRoundSteps), false, 0) : Uncapped;
        return cap is { } limit ? new(limit, false, 0) : Uncapped;
    }

    /// <summary>The chat's engine was built for other step limits (the cap changed, a goal began or ended, a picture is taken).</summary>
    private bool StepLimitsChanged(SessionVM vm, Engine engine) => !StepLimitsFor(vm).Matches(engine.Config);

    /// <summary>What stopped a turn before its work was done, for its plan card; null for one that ended by itself.</summary>
    internal static string? CutShort(RunResult result)
    {
        if (result.HitIterationLimit) return "Paused at the turn cap.";
        if (result.Stalled) return "Stopped: the same calls kept giving the same result.";
        return result.Unfinished switch
        {
            null => null,
            FollowThrough.Gap.CutOff => "Stopped short: the reply hit the model's output limit.",
            FollowThrough.Gap.Silent => "Stopped short: the model stopped answering in the middle of the work.",
            _ => "Stopped short: the agent said what it would do next but didn't do it.",
        };
    }

    /// <summary>What the chat says when a turn (not a goal's round: the next one follows by itself) stopped before its work was done:
    /// at the cap, or short of what it was doing. Going in circles says its own (the run's last words).</summary>
    internal string? StoppedEarlyNote(RunResult result, EngineConfig config, bool picture)
    {
        if (result.HitIterationLimit)
        {
            var steps = config.MaxIterations;
            if (picture) return $"Paused after {steps} steps. Say \u201Ccontinue\u201D to keep going.";
            return $"Paused after {steps} steps, the turn cap in Settings \u203A General. " + (Config.TurnStepCap is null
                ? "It is off now: say \u201Ccontinue\u201D to carry on until it's done."
                : "Say \u201Ccontinue\u201D to keep going, or turn the cap off there to let chats run until they're done.");
        }
        if (result.Stalled) return null;
        // Without this the chat would just stop there, looking done.
        return result.Unfinished switch
        {
            null => null,
            FollowThrough.Gap.CutOff => "The reply hit the model's output limit several times in a row. Say \u201Ccontinue\u201D to carry on.",
            FollowThrough.Gap.Silent => "The model stopped answering in the middle of the work. Say \u201Ccontinue\u201D to carry on.",
            _ => "The agent said what it would do next but didn't do it. Say \u201Ccontinue\u201D to carry on.",
        };
    }

    /// <summary>After a turn: say why it stopped early, if it did, and keep the chat from starting again by itself until the user
    /// says how to go on.</summary>
    private void NoteStoppedEarly(SessionVM vm, RunResult result, EngineConfig config)
    {
        if (vm.Goal is not null) return;
        if (StoppedEarlyNote(result, config, IsTakingScreenshot(vm.Id)) is { } note)
        {
            vm.Note(note);
            Log.RecordItem(vm.Id, "notice", note);
        }
    }

    /// <summary>A turn stopped before its work was done and left it to the user how to go on (the cap, going in circles, short of
    /// what it said it would do, a goal that needs an answer): finished background agents wait for the user's next message, as
    /// after Stop.</summary>
    private void PauseForTheUser(string sessionId)
    {
        if (IsLive(sessionId)) _stoppedChats.Add(sessionId);
    }

    // MARK: Background agents bringing something new

    /// <summary>Per chat: what its background agents last brought it, without the numbers in it (see <see cref="BringsNothingNew"/>).</summary>
    private readonly Dictionary<string, HashSet<string>> _lastReports = new(StringComparer.Ordinal);
    /// <summary>Per chat: the finished background agents it has last asked the user to reply about.</summary>
    private readonly Dictionary<string, HashSet<string>> _askedAbout = new(StringComparer.Ordinal);

    /// <summary>The automatic message of a chat carrying on after its background agents (the engine hands the reports over itself,
    /// at the start of the run).</summary>
    private const string AgentsFinishedModelText =
        "(Automatic — not from the user.) Your background agents finished. Their reports follow; continue the task with them.";

    /// <summary>Whether a chat whose background agents finished carries on by itself now. Without a cap a chat works until it's
    /// done, as long as its agents bring it something: one that starts the same failing agent again each time would never be.
    /// With a cap, or when they bring nothing new, only a few automatic continuations in a row: each is a turn of its own, so
    /// without a limit the chat would go past the cap by itself. A turn that stopped before its work was done waits for the user,
    /// and carrying on by itself is unattended work, which an interactive-only plan doesn't allow: then the user is asked, once
    /// for these agents (/compact comes by here as well), and the reports go with their next message.</summary>
    private bool MayCarryOnAfterAgents(SessionVM vm, IReadOnlyList<BackgroundAgentJob> waiting)
    {
        var counts = Config.TurnStepCap is not null || BringsNothingNew(waiting, vm.Id);
        var used = _autoContinuations.GetValueOrDefault(vm.Id);
        var usedUp = counts && used >= MaxAutoContinuations;
        if (usedUp || vm.BlockedGoal is not null || _stoppedChats.Contains(vm.Id) || InteractiveOnlyRoute(vm) is not null)
        {
            var finished = waiting.Select(j => j.Id).ToHashSet(StringComparer.Ordinal);
            if (!(_askedAbout.TryGetValue(vm.Id, out var asked) && asked.SetEquals(finished)) && vm.BlockedGoal is null)
                vm.Note("Background agents finished — reply to continue.");
            _askedAbout[vm.Id] = finished;
            // Once it has asked for a reply, it waits for one: agents finishing later don't start it either.
            PauseForTheUser(vm.Id);
            return false;
        }
        _autoContinuations[vm.Id] = counts ? used + 1 : 0;
        _lastReports[vm.Id] = Gist(waiting);
        return true;
    }

    /// <summary>Whether a chat's finished background agents give it no reason to go on: they all failed, or they say what the last
    /// ones said.</summary>
    private bool BringsNothingNew(IReadOnlyList<BackgroundAgentJob> finished, string sessionId) =>
        finished.All(j => j.Status == BackgroundAgentStatus.Failed)
        || (_lastReports.TryGetValue(sessionId, out var last) && last.SetEquals(Gist(finished)));

    /// <summary>What finished background agents were for and what they say, without the numbers in it: how long something took
    /// makes it no other news. ("No issues found" about the next file does.)</summary>
    private static HashSet<string> Gist(IReadOnlyList<BackgroundAgentJob> finished) =>
        finished.Select(j => j.Description + "\n" + CircleWatch.WithoutDigits(j.Report ?? "")).ToHashSet(StringComparer.Ordinal);

    /// <summary>A deleted chat leaves none of this behind.</summary>
    private void ForgetLongRunState(string id)
    {
        _lastReports.Remove(id);
        _askedAbout.Remove(id);
    }
}
