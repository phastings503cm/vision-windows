using Vision.Core;

namespace Vision.App.Model;

// MARK: - A plan that keeps up (Vision for macOS 0.26)
//
// The agent's plan is the chat's: each change to it is kept in the chat's timeline ("todos" rows, the last of which is how it was left,
// and a "ticks" row for every step ticked off), so it is still there after a relaunch, and "continue" goes on with it. What a turn has to
// do with the plan is decided when it starts (PlanPartFor): "continue" takes it up again, a goal's next round carries on with it, and
// anything else the user asks sets it aside, unless nothing of it was begun yet ("looks good, build it" may be the yes to it). The
// engine is handed the plan as it stands and whose it is (RunPlan), and ticks, reminds and asks with it (PlanKeeper, ClosingAsk). When a
// turn ends, the results say how the plan ended: "All 6 steps done", or "Ended with 2 of 6 steps open". The same as Vision for macOS's
// AppTransport (planPart, settlePlan, notePlan, restorePlan).

public sealed partial class AgentHost
{
    /// <summary>The to-do list, when it is this turn's and not one left over from an earlier request.</summary>
    internal static IReadOnlyList<TodoItem> CurrentPlan(SessionVM vm) => vm.PlanIsCurrent ? vm.Todos : [];

    /// <summary>What a turn with <paramref name="text"/> has to do with the chat's plan.</summary>
    internal static SessionVM.PlanPart PlanPartFor(SessionVM vm, string text, bool isGoal, bool resumingGoal, bool automatic)
    {
        // (Its background agents finished. They may have been the user's side question: a plan nobody has said yes to yet isn't begun
        // because of them.)
        if (automatic) return vm.PlanMayBeMeant ? SessionVM.PlanPart.CarriesOn : SessionVM.PlanPart.TakesUp;
        if (resumingGoal) return SessionVM.PlanPart.CarriesOn;
        return !isGoal && Compaction.IsGoAhead(text) ? SessionVM.PlanPart.TakesUp : SessionVM.PlanPart.SetsAside;
    }

    /// <summary>The turn is over: what it leaves of a plan it wasn't about. A picture changes nothing about it, and neither does a
    /// question in between; other work does.</summary>
    internal static void SettlePlan(SessionVM vm, DateTimeOffset began, bool finished, bool tookPicture, bool wasCurrent)
    {
        if (tookPicture)
        {
            if (wasCurrent) vm.BeginPlan(SessionVM.PlanPart.TakesUp);
        }
        else if (vm.EditRecords.Count > 0 && vm.EditRecords[^1].At >= began)
        {
            vm.WorkedBesidePlan(finished);
        }
    }

    /// <summary>The agent changed its plan (its own engine's todo_write, or Claude Code's): shown, with a line for each step it ticked
    /// off, and kept with the chat.</summary>
    private void PlanArrived(SessionVM vm, IReadOnlyList<TodoItem> todos)
    {
        var ticks = vm.ApplyPlan(todos);
        // Kept as it is now, for when the chat is opened again; the steps it ticked off have a line of their own.
        if (ticks is not null) Log.RecordItem(vm.Id, "ticks", "✓ " + ticks.Line, output: ticks.Stored);
        Log.RecordItem(vm.Id, "todos", null, output: WorkPlan.Stored(todos));
    }

    /// <summary>How the turn leaves its plan, in a few words. When it ended with steps open, the results say how many, and which. (Not
    /// while its background agents work: the steps are in their hands, and the plan goes on.)</summary>
    private static string NotePlan(IReadOnlyList<TodoItem> steps, SessionVM vm, TurnPhaseState state)
    {
        var left = WorkPlan.Open(steps);
        var agentsWork = vm.RunningBackgroundJobs.Count > 0;
        state.StepsOpen = left.Count == 0 || agentsWork ? null : left.Count;
        if (left.Count == 0) return WorkPlan.Headline(steps, live: false);
        if (agentsWork) return WorkPlan.Headline(steps, live: true) + " when the turn ended, with background agents still working";
        state.AddEvidence(new Evidence(EvidenceKind.Note, "Open in the plan", string.Join("\n", left.Select(s => $"{s.Number}. {s.Step.Content}")),
                                       DateTimeOffset.Now));
        return WorkPlan.Headline(steps, live: false);
    }

    /// <summary>What the results say of a turn that passed validation: the plan's outcome when it had one.</summary>
    private static string PlanResults(SessionVM vm, TurnPhaseState state)
    {
        var steps = CurrentPlan(vm);
        var outcome = NotePlan(steps, vm, state);
        if (steps.Count == 0) return "Validated: the reply matches what was asked.";
        return WorkPlan.IsDone(steps) ? $"Validated against the plan: {outcome}." : outcome + ".";
    }

    /// <summary>The chat was opened: the to-do list as it was left. It is still the latest turn's when nothing was asked after it.</summary>
    private static void RestorePlanOnLoad(SessionVM vm)
    {
        var place = -1;
        for (var i = vm.Entries.Count - 1; i >= 0; i--)
        {
            if (vm.Entries[i] is not TodosEntryVM) continue;
            place = i;
            break;
        }
        if (place < 0 || vm.Entries[place] is not TodosEntryVM list || list.Items.Count == 0) return;
        DateTimeOffset? asked = null;
        for (var i = place + 1; i < vm.Entries.Count; i++)
        {
            if (vm.Entries[i] is not MessageEntryVM message || !AsksSomethingNew(message)) continue;
            asked = message.At;
            break;
        }
        var worked = asked is { } since && vm.EditRecords.Count > 0 && vm.EditRecords[^1].At >= since;
        vm.RestorePlan(list.Items, asked is not null, worked);
    }

    /// <summary>Whether a message starts new work: the user wrote it as a prompt of its own, and it doesn't only say to go on. (A goal's
    /// rounds and what the chat sends itself after its background agents go on with what was asked before, and a picture of the work
    /// changes nothing about it.)</summary>
    internal static bool AsksSomethingNew(MessageEntryVM message)
    {
        if (message.Role != MessageRole.User || message.Steering is not null || Compaction.IsGoAhead(message.Text) || GoalScreenshot.IsPrompt(message.Text))
            return false;
        string[] goesOn = ["↻ round ", "↻ validation", "🤖 Background agents finished", GoalRecall.ResumingPrefix, "📋 Task (resuming)"];
        return !goesOn.Any(prefix => message.Text.StartsWith(prefix, StringComparison.Ordinal));
    }

    /// <summary>The plan as the model reads it back when the chat's transcript is rebuilt from its timeline: it is ticked by its
    /// numbers, so a model that goes on with it needs to see them. Null when there is none, or every step is done.</summary>
    internal static string? PlanForReplay(TodosEntryVM list) =>
        WorkPlan.IsDone(list.Items) || list.Items.Count == 0 ? null : "- the plan as it stands:\n" + WorkPlan.Shown(list.Items);
}
