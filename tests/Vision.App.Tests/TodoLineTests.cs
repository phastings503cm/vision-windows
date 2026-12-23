using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>The to-do list is one quiet line in the transcript (Vision for macOS 0.23 CollapsedTodoCard): "To-do list · 3 of 6
/// done ›", opening to the items.</summary>
public sealed class TodoLineTests
{
    private static TodoItem Item(string id, TodoStatus status) => new(id, $"step {id}", status);

    [Fact]
    public void TheListIsOneLineSayingHowFarItIs() => UiThread.Run(() =>
    {
        // (While its work goes on; Vision for macOS 0.26 says "steps", and how it ended once it is over.)
        var chat = new SessionVM("c", "Chat", null) { Running = true, PlanIsCurrent = true };
        chat.SetTodos([Item("1", TodoStatus.Completed), Item("2", TodoStatus.Completed), Item("3", TodoStatus.Completed),
                       Item("4", TodoStatus.InProgress), Item("5", TodoStatus.Pending), Item("6", TodoStatus.Pending)]);
        var list = Assert.Single(chat.Entries.OfType<TodosEntryVM>());
        Assert.Equal("To-do list · 3 of 6 steps done", list.Summary);
        chat.Running = false;
        Assert.Equal("To-do list · Ended with 3 of 6 steps open", list.Summary);
        Assert.False(list.IsExpanded); // closed until opened
        return Task.CompletedTask;
    });

    [Fact]
    public void AnOpenedListStaysOpenWhenItChanges() => UiThread.Run(() =>
    {
        var chat = new SessionVM("c", "Chat", null);
        chat.SetTodos([Item("1", TodoStatus.InProgress), Item("2", TodoStatus.Pending)]);
        chat.Entries.OfType<TodosEntryVM>().Single().IsExpanded = true;
        chat.SetTodos([Item("1", TodoStatus.Completed), Item("2", TodoStatus.InProgress)]);
        var list = Assert.Single(chat.Entries.OfType<TodosEntryVM>());
        Assert.True(list.IsExpanded);
        Assert.Equal("To-do list · Ended with 1 of 2 steps open", list.Summary);
        Assert.Same(list, chat.Entries[^1]); // where the list last changed
        return Task.CompletedTask;
    });

    [Fact]
    public void ADoneListSaysSoAndATickLeavesALine() => UiThread.Run(() =>
    {
        var chat = new SessionVM("c", "Chat", null) { Running = true };
        chat.ApplyPlan([Item("1", TodoStatus.InProgress), Item("2", TodoStatus.Pending)]);
        Assert.True(chat.PlanIsCurrent);
        Assert.Equal("Step 1 of 2: step 1", chat.PlanLine);
        Assert.Equal("0 of 2", chat.PlanCount);
        Assert.Empty(chat.Entries.OfType<TicksEntryVM>()); // a new plan ticks nothing
        var ticks = chat.ApplyPlan([Item("1", TodoStatus.Completed), Item("2", TodoStatus.InProgress)]);
        Assert.Equal("Step 1 of 2: step 1", ticks?.Line);
        Assert.Equal("Step 1 of 2: step 1", Assert.Single(chat.Entries.OfType<TicksEntryVM>()).Line);
        Assert.Equal("Step 2 of 2: step 2", chat.PlanLine);
        chat.ApplyPlan([Item("1", TodoStatus.Completed), Item("2", TodoStatus.Completed)]);
        var list = Assert.Single(chat.Entries.OfType<TodosEntryVM>());
        Assert.True(list.IsDone);
        Assert.Equal("All 2 steps done", list.Summary);
        Assert.Equal(2, chat.Entries.OfType<TicksEntryVM>().Count());
        Assert.IsType<TicksEntryVM>(chat.Entries[^2]); // each tick where it happened, the card last
        Assert.Null(chat.PlanLine); // nothing left to follow
        chat.Running = false;
        Assert.Null(chat.PlanLine);
        return Task.CompletedTask;
    });

    [Fact]
    public void APlanSetAsideComesBackWithContinue() => UiThread.Run(() =>
    {
        var chat = new SessionVM("c", "Chat", null);
        chat.ApplyPlan([Item("1", TodoStatus.Completed), Item("2", TodoStatus.Pending)]);
        chat.BeginPlan(SessionVM.PlanPart.SetsAside); // "what does this error mean?"
        Assert.False(chat.PlanIsCurrent);
        Assert.Equal(SessionVM.Aside.Waiting, chat.PlanAside);
        chat.BeginPlan(SessionVM.PlanPart.TakesUp); // "continue"
        Assert.True(chat.PlanIsCurrent);
        // Other work since: "continue" is about that.
        chat.BeginPlan(SessionVM.PlanPart.SetsAside);
        chat.WorkedBesidePlan(finished: true);
        Assert.Null(chat.PlanAside);
        chat.BeginPlan(SessionVM.PlanPart.TakesUp);
        Assert.False(chat.PlanIsCurrent);
        return Task.CompletedTask;
    });

    [Fact]
    public void APlanNobodyBeganMayBeMeant() => UiThread.Run(() =>
    {
        var chat = new SessionVM("c", "Chat", null);
        chat.ApplyPlan([Item("1", TodoStatus.Pending), Item("2", TodoStatus.Pending)]);
        chat.BeginPlan(SessionVM.PlanPart.SetsAside); // "looks good, build it"
        Assert.True(chat.PlanMayBeMeant);
        chat.WorkedBesidePlan(finished: true);
        Assert.Equal(SessionVM.Aside.PassedOver, chat.PlanAside); // still meant, maybe
        chat.BeginPlan(SessionVM.PlanPart.SetsAside);
        Assert.Null(chat.PlanAside); // asked something else again: it isn't
        // Read back after a relaunch: the latest turn's own when nothing was asked after it.
        var reopened = new SessionVM("d", "Chat", null);
        reopened.RestorePlan([Item("1", TodoStatus.Completed), Item("2", TodoStatus.Pending)], askedSince: false, workedSince: false);
        Assert.True(reopened.PlanIsCurrent);
        var asked = new SessionVM("e", "Chat", null);
        asked.RestorePlan([Item("1", TodoStatus.Completed), Item("2", TodoStatus.Pending)], askedSince: true, workedSince: false);
        Assert.False(asked.PlanIsCurrent);
        Assert.Equal(SessionVM.Aside.Waiting, asked.PlanAside);
        return Task.CompletedTask;
    });
}
