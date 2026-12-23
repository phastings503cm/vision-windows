using Vision.Core;

namespace Vision.App.Model;

// MARK: - Picking an unfinished goal back up
//
// A /goal stopped by accident, cut off by a failure or a restart, or paused for an answer is read back from the chat's own
// timeline (GoalRecall): its rounds, the task list it last wrote, its last words and how it ended. /goal-resume — and a bare
// /goal, or Resume Goal on the bar above the prompt box and in the plan panel — restarts it with all of that, counting its
// rounds on from where it was. The bar's ✕ forgets the goal: a "Goal forgotten" notice stays in the transcript, so nothing
// before it is offered again (the same behaviour and words as Vision for macOS's GoalResumeBanner).

public sealed partial class AgentHost
{
    /// <summary>What the Resume Goal button says when hovered.</summary>
    public const string ResumeGoalTooltip = "Restart this goal where it left off: the agent is told which rounds and steps were already done.";

    /// <summary>Read the chat's unfinished goal again (null while one runs). Called when the chat is opened, when a run ends,
    /// and after the goal is dropped or forgotten.</summary>
    internal void RefreshResumableGoal(SessionVM vm) =>
        vm.ResumableGoal = vm.Goal is null && !vm.Running && HasGoalKickoff(vm) ? GoalRecall.Find(LogRows(vm.Entries, vm.Id)) : null;

    /// <summary>Whether the chat ever started a /goal (most never do: their timeline isn't read for one).</summary>
    private static bool HasGoalKickoff(SessionVM vm) =>
        vm.Entries.Any(e => e is MessageEntryVM { Role: MessageRole.User or MessageRole.Notice } m
                            && (m.Text.StartsWith(GoalRecall.KickoffPrefix, StringComparison.Ordinal)
                                || m.Text.StartsWith(GoalRecall.UndeliveredPrefix + GoalRecall.KickoffPrefix, StringComparison.Ordinal)));

    /// <summary>The Resume Goal bar's ✕: the chat's unfinished goal is let go of, and the notice that says so stays in the
    /// transcript so neither /goal-resume nor a bare /goal finds it again.</summary>
    public void ForgetGoal(SessionVM vm)
    {
        if (vm.Running) return;
        var goal = vm.ResumableGoal?.Goal ?? vm.BlockedGoal ?? vm.LastGoal;
        vm.LastGoal = null;
        vm.BlockedGoal = null;
        vm.ResumableGoal = null;
        var text = GoalRecall.ForgottenPrefix + (goal is null ? "." : $": {goal}");
        vm.Note(text);
        Log.RecordItem(vm.Id, "notice", text);
    }

    /// <summary>Bring <paramref name="progress"/>'s goal back: the plan panel shows its steps again, the chat says where it picks
    /// up, and the model is told what was done before (<see cref="GoalRecall.ResumeMessage"/>).</summary>
    private Task ResumeGoal(SessionVM vm, GoalProgress progress)
    {
        // The plan panel shows the goal's own steps again straight away (after a restart, or over a later chat's list).
        if (progress.Steps.Count > 0) vm.SetTodos(progress.Steps);
        // (Whatever the user asked in between, this goes on with the goal's own plan.)
        if (progress.Steps.Count > 0) vm.PlanIsCurrent = true;
        vm.BlockedGoal = null;
        var resumed = GoalRecall.Notice(progress);
        vm.Note(resumed);
        Log.RecordItem(vm.Id, "notice", resumed);
        UserSpoke(vm.Id);
        return StartRun(vm, ct => RunTurnAsync(vm, progress.Goal, [], goal: progress.Goal, modelText: null, ct, resumingGoal: true,
            progress: progress));
    }

    /// <summary>A bare /goal picks <paramref name="previous"/> back up with its progress when the timeline still has it as the
    /// chat's unfinished goal (the same as /goal-resume); null when it doesn't.</summary>
    private GoalProgress? ProgressToResume(SessionVM vm, string previous) =>
        GoalRecall.Find(LogRows(vm.Entries, vm.Id)) is { } progress && progress.Goal == previous ? progress : null;
}
