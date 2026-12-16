namespace Vision.Core.Tests;

/// <summary>The changed-files panel (Vision for macOS's ChatMeta): every file the agent created, edited or deleted, for the latest
/// prompt or the whole chat, with +/− lines per file and a diff — added up from the chat's checkpoints, the running turn measured
/// as it goes.</summary>
public sealed class ChangedFilesTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 15, 14, 0, 0, TimeSpan.Zero);
    private readonly TempDirectory _data = new("vision-changed-files");
    private readonly TempDirectory _work = new("vision-changed-work");
    private CheckpointStore Store => new(_data["checkpoints"]);

    public void Dispose()
    {
        _data.Dispose();
        _work.Dispose();
    }

    private static TurnCheckpoint Turn(string id, int minute, params CheckpointFile[] files) => new()
    {
        Id = id, ChatId = "chat-1", Title = id, StartedAt = T0.AddMinutes(minute), UpdatedAt = T0.AddMinutes(minute).AddSeconds(30), Files = [.. files],
    };

    private static CheckpointFile File(string path, string? before, string? after, int added = 0, int removed = 0, bool binary = false) =>
        new() { Path = path, Before = before, After = after, Added = added, Removed = removed, Binary = binary, By = "edit" };

    [Fact]
    public void EachFileIsOneRowAddedUpAcrossTurnsNewestFirst()
    {
        var turns = new[]
        {
            Turn("p1", 0, File("/w/a.cs", null, "a1", added: 10), File("/w/b.cs", "b0", "b1", added: 2, removed: 1)),
            Turn("p2", 5, File("/w/a.cs", "a1", "a2", added: 3, removed: 2), File("/w/c.png", "c0", "c1", binary: true)),
            Turn("p3", 9, File("/w/b.cs", "b1", null, removed: 4)),
        };

        var rows = ChangedFiles.Summarize(turns.Reverse()); // (any order in)

        Assert.Equal(["/w/b.cs", "/w/a.cs", "/w/c.png"], rows.Select(r => r.Path));
        var a = rows.Single(r => r.Path == "/w/a.cs");
        Assert.Equal((CheckpointChange.Created, 13, 2, 2), (a.Change, a.Added, a.Removed, a.Turns));
        Assert.Equal(("A", "Created", "+13 −2"), (a.Letter, a.Label, a.Counts));
        // The diff spans the turns: what it held before the first, what the last left.
        Assert.Equal((null, "a2"), (a.Before, a.After));
        var b = rows.Single(r => r.Path == "/w/b.cs");
        Assert.Equal((CheckpointChange.Deleted, "D", "+2 −5"), (b.Change, b.Letter, b.Counts));
        Assert.Equal(T0.AddMinutes(9).AddSeconds(30), b.LastAt);
        Assert.Equal("binary", rows.Single(r => r.Path == "/w/c.png").Counts);
        Assert.Equal("3 files · +15 −7", ChangedFiles.Totals(rows));
    }

    [Theory]
    [InlineData(CheckpointChange.Created, CheckpointChange.Modified, CheckpointChange.Created)]
    [InlineData(CheckpointChange.Created, CheckpointChange.Deleted, CheckpointChange.Deleted)]
    [InlineData(CheckpointChange.Modified, CheckpointChange.Modified, CheckpointChange.Modified)]
    [InlineData(CheckpointChange.Modified, CheckpointChange.Deleted, CheckpointChange.Deleted)]
    [InlineData(CheckpointChange.Deleted, CheckpointChange.Created, CheckpointChange.Modified)]
    public void WhatAFileAmountsToOverTheSpanIsTheMacsRule(CheckpointChange first, CheckpointChange next, CheckpointChange expected) =>
        Assert.Equal(expected, ChangedFiles.Merged(first, next));

    [Fact]
    public void AFileEditedAndPutBackInATurnIsNoChange()
    {
        var rows = ChangedFiles.Summarize([Turn("p1", 0, File("/w/same.cs", "h", "h"), File("/w/real.cs", "x", "y", 1, 1))]);
        Assert.Equal(["/w/real.cs"], rows.Select(r => r.Path));
        Assert.Equal("1 file · +1 −1", ChangedFiles.Totals(rows));
    }

    [Fact]
    public void TheLatestPromptIsItsOwnTurnAndTheHarnesssOwnThatBeganAfterIt()
    {
        var turns = new[] { Turn("p1", 0), Turn("auto-0", 1), Turn("p2", 5), Turn("auto-1", 7), Turn("rewind-1", 8) };

        Assert.Equal(["p2", "auto-1"],
            ChangedFiles.InScope(turns, ChangedFilesScope.LatestPrompt, "p2", T0.AddMinutes(5)).Select(t => t.Id));
        // Another prompt's turn never counts as the latest one's, however close in time (records keep whole seconds).
        var close = new[] { Turn("p1", 0), Turn("auto-2", 0) };
        Assert.Equal(["auto-2"], ChangedFiles.InScope(close, ChangedFilesScope.LatestPrompt, "p2", T0.AddMilliseconds(400)).Select(t => t.Id));
        // A prompt that changed nothing: nothing, not an older prompt's files.
        Assert.Empty(ChangedFiles.InScope(turns, ChangedFilesScope.LatestPrompt, "p3", T0.AddMinutes(10)));
        Assert.Empty(ChangedFiles.InScope(turns, ChangedFilesScope.LatestPrompt, null, null));
        Assert.Equal(4, ChangedFiles.InScope(turns, ChangedFilesScope.WholeChat, "p3", T0.AddMinutes(10)).Count); // (not the rewind)
    }

    [Fact]
    public void ARewindIsThePersonsDoingNotTheAgents()
    {
        // Prompt 1 created Notes.md; prompt 2 asked a question; then the person rewound prompt 1.
        var p1 = Turn("p1", 0, File("/w/Notes.md", null, "n1", added: 10));
        p1.RewoundAt = T0.AddMinutes(6);
        var p2 = Turn("p2", 5);
        var rewind = Turn("rewind-1", 6, File("/w/Notes.md", "n1", null, removed: 10));
        TurnCheckpoint[] turns = [p1, p2, rewind];

        // Not the agent deleting it in prompt 2, nor the agent's file still standing: nothing.
        Assert.Equal(["p2"], ChangedFiles.InScope(turns, ChangedFilesScope.LatestPrompt, "p2", T0.AddMinutes(5)).Select(t => t.Id));
        Assert.Empty(ChangedFiles.Summarize(ChangedFiles.InScope(turns, ChangedFilesScope.LatestPrompt, "p2", T0.AddMinutes(5))));
        Assert.Equal(["p2"], ChangedFiles.InScope(turns, ChangedFilesScope.WholeChat, "p2", T0.AddMinutes(5)).Select(t => t.Id));
        Assert.Empty(ChangedFiles.Summarize(ChangedFiles.InScope(turns, ChangedFilesScope.WholeChat, "p2", T0.AddMinutes(5))));

        // The rewind rewound in turn: the agent's file is back, as it made it.
        rewind.RewoundAt = T0.AddMinutes(8);
        var undo = Turn("rewind-2", 8, File("/w/Notes.md", null, "n1", added: 10));
        var row = Assert.Single(ChangedFiles.Summarize(ChangedFiles.InScope([p1, p2, rewind, undo], ChangedFilesScope.WholeChat, "p2", T0.AddMinutes(5))));
        Assert.Equal(("/w/Notes.md", "A", "+10 −0", 1), (row.Path, row.Letter, row.Counts, row.Turns));
    }

    [Fact]
    public void AFileWhoseLinesWerentCountedShowsNoCounts()
    {
        var notebook = File("/w/a.ipynb", CheckpointFile.NotSeen, "h2");
        notebook.Skipped = TurnRecorder.ClaudeCodeEdited;
        var rows = ChangedFiles.Summarize([Turn("p1", 0, notebook, File("/w/b.cs", "b0", "b1", added: 2, removed: 1))]);

        var row = rows.Single(r => r.Path == "/w/a.ipynb");
        Assert.Equal(("M", false, ""), (row.Letter, row.Counted, row.Counts));
        Assert.Equal("2 files · +2 −1", ChangedFiles.Totals(rows));
        Assert.Equal($"No diff: {TurnRecorder.ClaudeCodeEdited}.", ChangedFiles.Diff(Store, row));
    }

    [Fact]
    public void ATurnThatEndsWhileTheRowsAreReadCountsOnce()
    {
        var store = Store;
        var file = _work.Write("a.txt", "1\n");
        var running = new TurnRecorder(store, "chat-1", "p1", _work.Path, "Now", T0);
        running.BeforeChange(file, "edit");
        System.IO.File.WriteAllText(file, "1\n2\n");
        // The panel took the running turn on the UI thread; the turn ended and was saved before its pass read the records.
        Assert.NotNull(running.Finish(T0.AddMinutes(1)));

        var row = Assert.Single(ChangedFiles.For(store, "chat-1", running, ChangedFilesScope.WholeChat, "p1", T0));
        Assert.Equal((1, 1, 0), (row.Turns, row.Added, row.Removed));
        Assert.False(row.Live);
    }

    [Fact]
    public void ThePanelSaysWhyItIsEmpty()
    {
        Assert.Equal("No chat open.", ChangedFiles.Empty(ChangedFilesScope.WholeChat, hasChat: false));
        Assert.Equal("The latest prompt hasn't changed any files.", ChangedFiles.Empty(ChangedFilesScope.LatestPrompt, hasChat: true));
        Assert.Equal("No files changed in this chat yet.", ChangedFiles.Empty(ChangedFilesScope.WholeChat, hasChat: true));
    }

    [Fact]
    public void TheRunningTurnIsMeasuredAsItGoesWithoutBeingSaved()
    {
        var store = Store;
        var old = _work.Write("old.txt", "one\n");
        var earlier = new TurnRecorder(store, "chat-1", "p1", _work.Path, "Earlier", T0);
        earlier.BeforeChange(old, "write_file");
        System.IO.File.WriteAllText(old, "one\ntwo\n");
        Assert.NotNull(earlier.Finish(T0.AddMinutes(1)));

        var running = new TurnRecorder(store, "chat-1", "p2", _work.Path, "Now", T0.AddMinutes(5));
        var fresh = _work["fresh.txt"];
        running.BeforeChange(fresh, "write_file");
        System.IO.File.WriteAllText(fresh, "a\nb\nc\n");
        running.BeforeChange(old, "edit");
        System.IO.File.WriteAllText(old, "one\n2\n");

        var latest = ChangedFiles.For(store, "chat-1", running, ChangedFilesScope.LatestPrompt, "p2", T0.AddMinutes(5));
        var created = latest.Single(r => r.Path == fresh);
        Assert.Equal((CheckpointChange.Created, 3, 0, true), (created.Change, created.Added, created.Removed, created.Live));
        var edited = latest.Single(r => r.Path == old);
        Assert.Equal((CheckpointChange.Modified, 1, 1), (edited.Change, edited.Added, edited.Removed));
        Assert.Null(store.Load("chat-1", "p2")); // measured, not saved
        // Nor is what the files hold now kept: each pass would leave another copy behind.
        Assert.False(store.Has(CheckpointStore.Hash(System.IO.File.ReadAllBytes(fresh))));
        Assert.False(store.Has(CheckpointStore.Hash(System.IO.File.ReadAllBytes(old))));

        var whole = ChangedFiles.For(store, "chat-1", running, ChangedFilesScope.WholeChat, "p2", T0.AddMinutes(5));
        var both = whole.Single(r => r.Path == old);
        Assert.Equal((2, 2, 1), (both.Turns, both.Added, both.Removed));
        // Across the chat, the diff runs from before the first turn to what is there now.
        var diff = ChangedFiles.Diff(store, both, _work.Path);
        Assert.Contains("--- a/old.txt", diff, StringComparison.Ordinal);
        Assert.Contains("+2", diff, StringComparison.Ordinal);
        Assert.DoesNotContain("+two", diff, StringComparison.Ordinal);
        Assert.Contains("--- /dev/null", ChangedFiles.Diff(store, whole.Single(r => r.Path == fresh), _work.Path), StringComparison.Ordinal);
        // The diff is read from the file as it is when it is shown.
        System.IO.File.WriteAllText(old, "one\nthree\n");
        Assert.Contains("+three", ChangedFiles.Diff(store, both, _work.Path), StringComparison.Ordinal);
    }

    [Fact]
    public void ATurnThatPutEverythingBackShowsNothingWhileItRuns()
    {
        var file = _work.Write("x.txt", "same\n");
        var running = new TurnRecorder(Store, "chat-1", "p1", _work.Path, "Now", T0);
        running.BeforeChange(file, "edit");
        Assert.Empty(ChangedFiles.For(Store, "chat-1", running, ChangedFilesScope.LatestPrompt, "p1", T0));
    }
}
