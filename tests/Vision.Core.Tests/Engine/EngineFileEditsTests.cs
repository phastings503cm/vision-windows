using System.Text.Json;

namespace Vision.Core.Tests;

/// <summary>A finished tool call carries the files it changed on its event, worked out on the engine's thread.</summary>
public sealed class EngineFileEditsTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-engine-edits");

    public void Dispose() => _root.Dispose();

    private async Task<IReadOnlyList<EngineEvent.ToolFinished>> Run(params ToolCall[] calls)
    {
        var client = new ScriptedClient(Turn.Calling(calls), new Turn("done"));
        var engine = new Engine(client, new ToolRegistry([new ReadFileTool(), new WriteFileTool(), new EditTool()]), "system",
            new EngineConfig("test") { MaxIterations = 5, ToolTimeout = TimeSpan.FromSeconds(5) },
            _root.Path, new PermissionPolicy(PermissionPreset.WorkspaceWrite, _root.Path), Gates.Allow);
        var events = new EventRecorder();
        await engine.RunAsync([], "go", sink: events.Record);
        return events.Of<EngineEvent.ToolFinished>();
    }

    private static string Args(object value) => JsonSerializer.Serialize(value);

    [Fact]
    public async Task AnEditCarriesItsLineCounts()
    {
        _root.Write("a.txt", "one\ntwo\nthree\n");
        var finished = Assert.Single(await Run(new ToolCall("c1", "edit", Args(new { file_path = "a.txt", old_string = "two", new_string = "TWO\nmore" }))));
        Assert.True(finished.Ok);
        var edit = Assert.Single(finished.Edits!);
        Assert.Equal("a.txt", Path.GetFileName(edit.Path));
        Assert.True(Path.IsPathFullyQualified(edit.Path));
        Assert.Equal((FileEditOperation.Modified, 2, 1), (edit.Operation, edit.Added, edit.Removed));
    }

    [Fact]
    public async Task ANewFileIsCreated()
    {
        var finished = Assert.Single(await Run(new ToolCall("c1", "write_file", Args(new { file_path = "n.txt", content = "a\nb\n" }))));
        Assert.Equal((FileEditOperation.Created, 2, 0), (finished.Edits![0].Operation, finished.Edits[0].Added, finished.Edits[0].Removed));
    }

    [Fact]
    public async Task AReadOrAFailedCallChangesNothing()
    {
        _root.Write("a.txt", "x\n");
        var events = await Run(
            new ToolCall("c1", "read_file", Args(new { file_path = "a.txt" })),
            new ToolCall("c2", "edit", Args(new { file_path = "a.txt", old_string = "missing", new_string = "y" })));
        Assert.Empty(events[0].Edits ?? []);
        Assert.False(events[1].Ok);
        Assert.Empty(events[1].Edits ?? []);
    }
}
