using System.Text;
using System.Text.Json.Nodes;

namespace Vision.Core.Tests;

/// <summary>What Claude Code's own tools change goes into the turn's checkpoint, as Vision's file tools' changes do — so the
/// changed-files panel lists it, the turn ends with "Files changed (N)", and what can be rewound exactly is.</summary>
public sealed class ClaudeCodeCheckpointsTests : IDisposable
{
    private readonly TempDirectory _data = new("vision-cc-checkpoints");
    private readonly TempDirectory _work = new("vision-cc-work");
    private readonly List<EngineEvent> _events = [];
    private readonly CheckpointStore _store;
    private readonly CheckpointSlot _slot = new();
    private readonly ClaudeCodeCheckpoints _checkpoints;
    private readonly ClaudeCodeStream _stream;

    public ClaudeCodeCheckpointsTests()
    {
        _store = new CheckpointStore(_data["checkpoints"]);
        _slot.Current = new TurnRecorder(_store, "chat-1", "p1", _work.Path, "Do it");
        _checkpoints = new ClaudeCodeCheckpoints(_slot, _work.Path);
        _stream = new ClaudeCodeStream(_events.Add, _work.Path) { Checkpoints = _checkpoints };
    }

    public void Dispose()
    {
        _data.Dispose();
        _work.Dispose();
    }

    /// <summary>Claude Code calls a tool (the assistant line), then reports its result (the user line).</summary>
    private void Call(string id, string tool, object input, object? result)
    {
        var use = new JsonObject
        {
            ["type"] = "assistant", ["parent_tool_use_id"] = null,
            ["message"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_use", ["id"] = id, ["name"] = tool, ["input"] = JsonNode.Parse(Args.Json(input)) }) },
        };
        _stream.Feed(use.ToJsonString());
        Finish(id, result);
    }

    private void Finish(string id, object? result, bool isError = false)
    {
        var done = new JsonObject
        {
            ["type"] = "user", ["parent_tool_use_id"] = null,
            ["message"] = new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = id, ["content"] = "ok", ["is_error"] = isError }),
            },
            ["tool_use_result"] = result is null ? null : JsonNode.Parse(Args.Json(result)),
        };
        _stream.Feed(done.ToJsonString());
    }

    private static ClaudeCodePermissionRequest Question(string id, string tool, object input) =>
        new("req-" + id, tool, JsonNode.Parse(Args.Json(input)), id);

    private string Text(string? hash) => Encoding.UTF8.GetString(_store.Get(hash!)!);

    [Fact]
    public void AFileItCreatedAndOneItEditedWithoutAskingAreRecordedFromTheirResults()
    {
        // Full access: Claude Code wrote both without a permission question; Vision hears of them only from the results.
        var hello = _work.Write("hello.txt", "hi\n");
        Call("t1", "Write", new { file_path = hello, content = "hi\n" }, new { type = "create", filePath = hello, content = "hi\n", originalFile = (string?)null });
        var notes = _work.Write("notes.md", "one\r\n2\r\n"); // Claude Code keeps a file's CRLF line breaks...
        Call("t2", "Edit", new { file_path = notes, old_string = "two", new_string = "2" },
            new { filePath = notes, oldString = "two", newString = "2", originalFile = "one\ntwo\n" }); // ...and reports its text with \n

        Assert.Equal([hello, notes], _events.OfType<EngineEvent.FilesChanged>().SelectMany(c => c.Changes).Select(c => c.Path));
        var turn = _slot.Current!.Finish()!;
        Assert.Equal("Files changed (2)", turn.Heading);
        var created = turn.Files.Single(f => f.Path == hello);
        Assert.Equal((CheckpointChange.Created, 1, 0, null, "write_file"), (created.Change, created.Added, created.Removed, created.Skipped, created.By));
        var edited = turn.Files.Single(f => f.Path == notes);
        Assert.Equal("one\r\ntwo\r\n", Text(edited.Before)); // the file as it was, line breaks and all
        Assert.Equal((CheckpointChange.Modified, 1, 1, "edit"), (edited.Change, edited.Added, edited.Removed, edited.By));

        // Its diff and counts show; but it is Claude Code's account of the file, not a copy Vision took: a rewind leaves it be,
        // while the file it created (which wasn't there before, exactly) can go.
        var rows = ChangedFiles.Summarize([turn]);
        Assert.Contains("+2", ChangedFiles.Diff(_store, rows.Single(r => r.Path == notes), _work.Path), StringComparison.Ordinal);
        var plan = CheckpointRewind.Plan(_store, turn);
        Assert.Equal([hello], plan.Safe.Select(i => i.Path));
        Assert.Equal(TurnRecorder.ClaudeCodeEdited, Assert.Single(plan.Skipped).Skipped);
    }

    [Fact]
    public void ACallItAskedAboutIsKeptExactlyJustBeforeItRuns()
    {
        var notes = _work.Write("notes.md", "v1\n");
        _checkpoints.Allowed(Question("t1", "Edit", new { file_path = notes, old_string = "v1", new_string = "v2" }));
        File.WriteAllText(notes, "v2\n"); // the call runs
        Call("t1", "Edit", new { file_path = notes }, new { filePath = notes, originalFile = "v1\n" });

        var edited = Assert.Single(_slot.Current!.Finish()!.Files);
        Assert.Equal(("v1\n", null), (Text(edited.Before), edited.Skipped)); // Vision's own copy: rewindable
        Assert.Equal((1, 1), (edited.Added, edited.Removed));
    }

    [Fact]
    public void ACommandItAskedAboutKeepsTheFilesItNames()
    {
        // Not a git repository: what the command names is followed.
        var old = _work.Write("old.txt", "old\n");
        const string command = "rm old.txt && echo hi > out.txt";
        _checkpoints.Allowed(Question("t1", "Bash", new { command }));
        File.Delete(old);
        var made = _work.Write("out.txt", "hi\n");
        // (It failed afterwards: what it changed still counts.)
        Finish("t1", new { stdout = "", stderr = "boom", interrupted = false }, isError: true);

        var changes = Assert.Single(_events.OfType<EngineEvent.FilesChanged>()).Changes;
        Assert.Equal([(made, FileChangeKind.Created), (old, FileChangeKind.Deleted)], changes.Select(c => (c.Path, c.Kind)).OrderBy(c => c.Kind));
        var turn = _slot.Current!.Finish()!;
        Assert.Equal("old\n", Text(turn.Files.Single(f => f.Path == old).Before));
        Assert.Equal("run_shell_command", turn.Files.Single(f => f.Path == made).By);
    }

    [Fact]
    public void AnEditWhoseEarlierTextIsntReportedIsListedWithoutCounts()
    {
        var book = _work.Write("a.ipynb", "{}\n");
        Call("t1", "NotebookEdit", new { notebook_path = book }, new { notebook_path = book });

        var row = Assert.Single(ChangedFiles.For(_store, "chat-1", _slot.Current, ChangedFilesScope.WholeChat, "p1", null));
        Assert.Equal(("M", false), (row.Letter, row.Counted));
        Assert.Equal($"No diff: {TurnRecorder.ClaudeCodeEdited}.", ChangedFiles.Diff(_store, row));
    }

    [Fact]
    public void WithNoTurnRunningNothingIsRecorded()
    {
        _slot.Current = null;
        var hello = _work.Write("hello.txt", "hi\n");
        Call("t1", "Write", new { file_path = hello }, new { type = "create", filePath = hello });
        Assert.Single(_events.OfType<EngineEvent.FilesChanged>()); // the editor and the chips still hear of it
    }
}
