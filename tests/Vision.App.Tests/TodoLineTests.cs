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
        var chat = new SessionVM("c", "Chat", null);
        chat.SetTodos([Item("1", TodoStatus.Completed), Item("2", TodoStatus.Completed), Item("3", TodoStatus.Completed),
                       Item("4", TodoStatus.InProgress), Item("5", TodoStatus.Pending), Item("6", TodoStatus.Pending)]);
        var list = Assert.Single(chat.Entries.OfType<TodosEntryVM>());
        Assert.Equal("To-do list · 3 of 6 done", list.Summary);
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
        Assert.Equal("To-do list · 1 of 2 done", list.Summary);
        Assert.Same(list, chat.Entries[^1]); // where the list last changed
        return Task.CompletedTask;
    });
}
