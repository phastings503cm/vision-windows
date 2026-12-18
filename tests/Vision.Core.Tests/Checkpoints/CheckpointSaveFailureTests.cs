namespace Vision.Core.Tests;

/// <summary>A turn whose checkpoint can't be written says so instead of passing in silence (Vision for macOS 0.23:
/// GoalCheckpointTests.testASaveThatFailsSaysSo — on Windows the turn checkpoints carry it).</summary>
public sealed class CheckpointSaveFailureTests : IDisposable
{
    private readonly TempDirectory _data = new("vision-checkpoint-fail");
    private readonly ToolTestContext _tools = new();

    public void Dispose()
    {
        _data.Dispose();
        _tools.Dispose();
    }

    [Fact]
    public async Task ASaveThatFailsSaysSo()
    {
        // A file where the folder should be: nothing can be written.
        var store = new CheckpointStore(_data.Write("checkpoints", "not a folder"));
        var told = new List<string>();
        store.WriteFailed += reason =>
        {
            lock (told) told.Add(reason);
        };
        _tools.Root.Write("src/Stock.cs", "line one\n");
        var recorder = new TurnRecorder(store, "chat-1", "turn-1", _tools.Root.Path, "Fix the stock bug");
        var context = _tools.Context with { Checkpoint = recorder };
        await new EditTool().ExecuteAsync(Args.Json(new { file_path = "src/Stock.cs", old_string = "line one", new_string = "line 1" }), context, default);
        var turn = recorder.Finish();

        Assert.NotNull(turn); // the turn still knows what it changed
        Assert.NotEmpty(told);
        Assert.All(told, reason => Assert.False(string.IsNullOrWhiteSpace(reason)));
        Assert.Equal("a turn's checkpoint", CheckpointStore.What);
    }
}
