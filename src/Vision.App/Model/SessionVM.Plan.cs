using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - A plan that keeps up (Vision for macOS 0.26)
//
// The agent ticks its plan off as it goes. Each tick leaves a line in the transcript ("✓ Step 2 of 5: Add the option", TicksEntryVM),
// a line above the prompt box names the step it is on while it works ("Step 3 of 6: Wire the flag", PlanLine), and the to-do card
// says how the plan ended: "All 6 steps done", or "Ended with 2 of 6 steps open" (WorkPlan.Headline). Whose plan it is matters: the
// latest turn's own (PlanIsCurrent), one set aside for something else the user asked (PlanAside), or one nobody has said yes to yet
// that may well be meant ("looks good, build it": PlanMayBeMeant). The same rules as Vision for macOS's SessionVM (planIsCurrent,
// beginPlan, workedBesidePlan, restorePlan).

/// <summary>Steps of the to-do list ticked off, at the point where they were: "✓ Step 2 of 5: Add the option".</summary>
public sealed class TicksEntryVM(PlanTicks ticks, DateTimeOffset? at = null) : ChatEntryVM(null, at)
{
    public PlanTicks Ticks { get; } = ticks;

    /// <summary>"Step 2 of 5: Add the option".</summary>
    public string Line => Ticks.Line;
}

public sealed partial class TodosEntryVM
{
    /// <summary>The work the list is for is still going on (its turn runs, or background agents it started do): a step only turns
    /// while somebody works on it, and "3 of 7 steps done" only says how far it has got while it is live.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Summary), nameof(Headline))] private bool _live;

    /// <summary>Every step done: the line says so with a check mark.</summary>
    public bool IsDone => WorkPlan.IsDone(Items);

    /// <summary>"1 of 4 steps done", "All 4 steps done", "Ended with 3 of 4 steps open".</summary>
    public string Headline => WorkPlan.Headline(Items, Live);
}

public sealed partial class SessionVM
{
    /// <summary>The latest turn worked on <see cref="Todos"/>: it wrote or changed the list, or carried on with what the list was made
    /// for. False for a list left over from an earlier request.</summary>
    [ObservableProperty] private bool _planIsCurrent;

    partial void OnPlanIsCurrentChanged(bool value)
    {
        if (value) PlanAside = null;
    }

    /// <summary>An unfinished plan the user has written something else after (AgentHost.PlanPartFor).</summary>
    public enum Aside
    {
        /// <summary>Nothing came of that but words: "continue" takes the plan up again.</summary>
        Waiting,
        /// <summary>Files were changed since, and not a word was said about the plan: "continue" may be about it, or about that.</summary>
        PassedOver,
    }

    public Aside? PlanAside { get; private set; }

    /// <summary>Nothing of the plan was begun when the user wrote something else than "go on". That may well have been their yes to it
    /// ("looks good, build it"), so the run is told of the plan as one that may be its own (PlanKeeper.IsAGuess).</summary>
    public bool PlanMayBeMeant => PlanAside is not null && Todos.All(t => t.Status == TodoStatus.Pending);

    /// <summary>The work <see cref="Todos"/> is for is still going on: its turn runs, or background agents it started do.</summary>
    public bool PlanIsLive => PlanIsCurrent && Todos.Count > 0 && (Running || RunningBackgroundJobs.Count > 0);

    /// <summary>When the last turn's (or round's) own work began: after the project was brought level with origin.</summary>
    public DateTimeOffset? WorkBegan { get; set; }

    /// <summary>What a turn has to do with the plan the chat has.</summary>
    public enum PlanPart
    {
        /// <summary>The user said to go on: with the plan too, also when it was set aside.</summary>
        TakesUp,
        /// <summary>It goes on with what the last turn did.</summary>
        CarriesOn,
        /// <summary>The user asked for something, or for a picture of the work.</summary>
        SetsAside,
    }

    /// <summary>A turn begins (or, once more, its timeline was just read).</summary>
    public void BeginPlan(PlanPart part)
    {
        switch (part)
        {
            case PlanPart.TakesUp:
                if (PlanAside == Aside.Waiting) PlanIsCurrent = true;
                break;
            case PlanPart.SetsAside:
                if (PlanIsCurrent)
                {
                    PlanAside = WorkPlan.Open(Todos).Count == 0 ? null : Aside.Waiting;
                    PlanIsCurrent = false;
                }
                else if (PlanAside == Aside.PassedOver)
                {
                    PlanAside = null;
                }
                break;
        }
    }

    /// <summary>A turn that left the plan aside has changed files; <paramref name="finished"/>: and ended by itself. From here on
    /// "continue" is about that work. Only a plan nothing was begun of may still be meant, and is when the turn was cut short: the agent
    /// had no time to say so.</summary>
    public void WorkedBesidePlan(bool finished)
    {
        if (PlanAside is null) return;
        if (!PlanMayBeMeant) PlanAside = null;
        else if (finished) PlanAside = Aside.PassedOver;
    }

    /// <summary>The list as it was left when the chat was last open; <paramref name="askedSince"/>: the user has written something else
    /// since then, <paramref name="workedSince"/>: and files were changed after that.</summary>
    public void RestorePlan(IReadOnlyList<TodoItem> items, bool askedSince, bool workedSince)
    {
        Todos = items;
        if (!askedSince)
        {
            PlanIsCurrent = true;
        }
        else if (!PlanIsCurrent)
        {
            // (A resumed goal has said already that this is its plan: what was asked in between doesn't change that.)
            PlanAside = WorkPlan.Open(items).Count == 0 ? null : Aside.Waiting;
            if (workedSince) WorkedBesidePlan(finished: true);
        }
    }

    /// <summary>The agent changed its to-do list. Steps it ticked off get a line of their own in the transcript, which stays where it
    /// is; it is returned, for the log.</summary>
    public PlanTicks? ApplyPlan(IReadOnlyList<TodoItem> items)
    {
        var ticks = PlanTicks.Between(Todos, items);
        SetTodos(items);
        PlanIsCurrent = items.Count > 0;
        PlanAside = null;
        if (ticks is not null && items.Count > 0)
        {
            // Just above the card, which is the newest entry: a tick stays where it happened when the card moves on.
            var at = Entries.Count > 0 && Entries[^1] is TodosEntryVM ? Entries.Count - 1 : Entries.Count;
            Entries.Insert(at, new TicksEntryVM(ticks));
        }
        RefreshPlanLive();
        return ticks;
    }

    // MARK: The line above the prompt box

    /// <summary>"Step 3 of 6: Wire the flag" while the running turn has a plan with open steps; null when there is nothing to follow.
    /// (One item is a note, not a plan.)</summary>
    public string? PlanLine => Running && PlanIsCurrent && Todos.Count > 1 ? WorkPlan.CurrentLine(Todos) : null;

    /// <summary>How many steps are done, for the line's progress.</summary>
    public int PlanStepsDone => Todos.Count - WorkPlan.Open(Todos).Count;

    /// <summary>"3 of 6".</summary>
    public string PlanCount => $"{PlanStepsDone} of {Todos.Count}";

    /// <summary>The to-do card and the line follow whether the plan's work still goes on.</summary>
    private void RefreshPlanLive()
    {
        var live = PlanIsLive;
        foreach (var card in Entries.OfType<TodosEntryVM>()) card.Live = live;
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(Todos) or nameof(Running) or nameof(PlanIsCurrent) or nameof(RunningBackgroundJobs))
        {
            base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(PlanIsLive)));
            base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(PlanLine)));
            base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(PlanStepsDone)));
            base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(PlanCount)));
            RefreshPlanLive();
        }
    }
}
