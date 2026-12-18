using Vision.Core;

namespace Vision.App.Model;

// MARK: - The plan card only for planned work (Vision for macOS 0.20 TurnStyle, Automatic by default again in 0.23)
//
// Every prompt runs its phases (they time the turn and feed the Prompts timeline), but the Planning → Execution → Validation →
// Results card — and the plan panel opening by itself — is for planned work. Under Automatic (the default) a turn begins without
// it and shows it once the agent lays out a step list (a to-do list of more than one item: one item is a note, not a plan),
// proposes a plan, or writes one in prose, and for a /goal or a task-list task from the start. Always plan shows it on every turn;
// Just talk keeps it away except for a /goal or a task-list task. Settings › General › Planning.

public sealed partial class AgentHost
{
    /// <summary>The turn turned out to be planned work: from here it shows the plan card. <paramref name="longRunning"/>: a /goal
    /// or a task-list task, which gets it whatever the style.</summary>
    private void MarkPlanned(SessionVM vm, bool longRunning = false)
    {
        if (vm.TurnPlanned || !Config.TurnStyle.ShowsPlannedWork(longRunning)) return;
        vm.TurnPlanned = true;
    }

    /// <summary>The agent set its to-do list (its own engine's todo_write, or Claude Code's): more than one item is a plan; a list
    /// with anything in it may open the plan panel, once per chat, if the turn shows its plan.</summary>
    private void TodosArrived(SessionVM vm, IReadOnlyList<TodoItem> todos)
    {
        if (todos.Count > 1) MarkPlanned(vm);
        if (todos.Count > 0) AutoOpenPlan(vm);
    }
}
