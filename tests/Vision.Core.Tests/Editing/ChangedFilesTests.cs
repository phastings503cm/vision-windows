using System.Diagnostics;

namespace Vision.Core.Tests;

/// <summary>The Changed Files panel's rows from both sources: what the turns' checkpoints hold of a file wins, the chat's own
/// records speak for the rest, and a file both know is listed once.</summary>
public sealed class ChangedFilesTests : IDisposable
{
    private readonly TempDirectory _data = new("vision-checkpoints");
    private readonly TempDirectory _root = new("vision-changed");
    private readonly CheckpointStore _store;
    private readonly List<FileEditRecord> _told = [];
    private DateTimeOffset _at = DateTimeOffset.Now.AddHours(-1);

    public ChangedFilesTests() => _store = new CheckpointStore(_data["checkpoints"]);

    public void Dispose()
    {
        _data.Dispose();
        _root.Dispose();
    }

    private string PathOf(string name) => Path.GetFullPath(_root[name]);

    /// <summary>A turn begins, a minute after the last one did.</summary>
    private TurnRecorder Begin(string id) => new(_store, "chat-1", id, _root.Path, id, _at = _at.AddMinutes(1));

    private TurnCheckpoint? End(TurnRecorder recorder) => recorder.Finish(_at.AddSeconds(30));

    /// <summary>A tool leaves a file with this text (null = deletes it) in a recorded turn.</summary>
    private void Change(TurnRecorder recorder, string name, string? text)
    {
        recorder.BeforeChange(PathOf(name), "edit");
        if (text is null) File.Delete(PathOf(name));
        else _root.Write(name, text);
    }

    /// <summary>What a tool call said it did, <paramref name="after"/> seconds into the turn.</summary>
    private void Told(string prompt, string name, FileEditOperation operation, int? added = null, int? removed = null, double after = 5) =>
        _told.Add(new FileEditRecord(new FileEdit(Path.IsPathRooted(name) || FileEdits.IsWindowsRooted(name) ? name : PathOf(name), operation, added, removed), prompt, _at.AddSeconds(after)));

    private IReadOnlyList<ChangedFile> Files(TurnRecorder? running = null, string? since = null) =>
        since is null ? ChangedFiles.Rows(_store, "chat-1", running, _told)
            : ChangedFiles.Rows(_store, "chat-1", running, _told.Where(r => r.PromptId == since).ToList(), (since, _at));

    /// <summary>"a.txt Edited +1 −0" per row, by name; no counts where they aren't known.</summary>
    private List<string> Rows(TurnRecorder? running = null, string? since = null) => Files(running, since).OrderBy(r => r.Path, StringComparer.Ordinal)
        .Select(r => $"{FileEdits.NameOf(r.Path)} {r.Operation.Label()}" + (r.Added is null && r.Removed is null ? "" : $" +{r.Added} −{r.Removed}")).ToList();

    private async Task<FileDiffResult> Diff(ChangedFile file, GitSync.Runner? git = null) =>
        await ChangedFileDiff.LoadAsync(file, _store, _root.Path, git ?? ((_, _, _, _) => Task.FromResult((128, "fatal: not a git repository"))));

    private void Rewind(string turnId, bool changedSinceToo = false)
    {
        var recorder = Begin(TurnCheckpoint.RewindPrefix + Guid.NewGuid());
        CheckpointRewind.Apply(_store, CheckpointRewind.Plan(_store, _store.Load("chat-1", turnId)!), includeConflicts: changedSinceToo, recorder, _at);
        recorder.Finish(_at);
    }

    // MARK: Both sources

    [Fact]
    public async Task AFileBothKnowIsListedOnceWithTheLinesItsContentsSay()
    {
        _root.Write("a.txt", "1\n2\n3\n");
        var turn = Begin("t1");
        Change(turn, "a.txt", "1\n2\n3\n4\n");
        Told("t1", "a.txt", FileEditOperation.Modified, 1, 0, after: 4);
        Change(turn, "a.txt", "1\n2\n3\n4\n5\n"); // a whole file written over it, whose call can't tell what went
        Told("t1", "a.txt", FileEditOperation.Modified, 5, after: 8);
        Change(turn, "sub.txt", "by a subagent\n"); // no call of the chat's own says so
        End(turn);

        Assert.Equal(["a.txt Edited +2 −0", "sub.txt Created +1 −0"], Rows());
        Assert.Equal(["a.txt Edited +2 −0", "sub.txt Created +1 −0"], Rows(since: "t1"));
        var row = Files().Single(r => r.Path == PathOf("a.txt"));
        Assert.Equal((2, _told[1].At), (row.Touches, row.LastAt));

        // The diff is the change itself: no repository is needed, and nobody else's work is in it.
        var lines = Assert.IsType<FileDiffResult.Lines>(await Diff(row)).Text;
        Assert.Equal(["--- a/a.txt", "+++ b/a.txt", "@@ -1,3 +1,5 @@", " 1", " 2", " 3", "+4", "+5"], lines);
        var made = Files().Single(r => r.Path == PathOf("sub.txt"));
        Assert.Contains("+by a subagent", Assert.IsType<FileDiffResult.Lines>(await Diff(made)).Text);
    }

    [Fact]
    public void OneFileWrittenInTwoWaysIsOneRow()
    {
        var before = _store.Put("1\n"u8.ToArray());
        var after = _store.Put("1\n2\n"u8.ToArray());
        _at = _at.AddMinutes(1);
        _store.Save(new TurnCheckpoint
        {
            Id = "t1", ChatId = "chat-1", StartedAt = _at, UpdatedAt = _at.AddSeconds(30),
            Files = [new CheckpointFile { Path = @"C:\Repo\Src\A.cs", Before = before, After = after, Added = 1 }],
        });
        Told("t1", "c:/repo/src/a.cs", FileEditOperation.Modified, 1, 0);
        Told("t1", @"C:\repo\SRC\a.cs", FileEditOperation.Modified, 1, 0);
        var row = Assert.Single(Files());
        Assert.Equal((1, 0, 2), (row.Added, row.Removed, row.Touches));
        Assert.NotNull(row.Recorded);
    }

    [Fact]
    public async Task WhatNoCheckpointKnowsIsStillListedAndGitIsAsked()
    {
        _root.Write("a.txt", "1\n");
        _at = _at.AddMinutes(1);
        Told("t0", "old.txt", FileEditOperation.Created, 3, 0); // a turn whose checkpoint is no longer kept
        Told("t0", "a.txt", FileEditOperation.Created, 10, 0);
        var turn = Begin("t1");
        Change(turn, "a.txt", "1\n2\n");
        Told("t1", "a.txt", FileEditOperation.Modified, 1, 0);
        End(turn);

        Assert.Equal(["a.txt Created +11 −0", "old.txt Created +3 −0"], Rows());
        Assert.Equal(["a.txt Edited +1 −0"], Rows(since: "t1"));
        var old = Files().Single(r => r.Path == PathOf("old.txt"));
        Assert.Null(old.Recorded);
        Assert.Equal(ChangedFileDiff.NotInRepository, Assert.IsType<FileDiffResult.Message>(await Diff(old)).Text);
        var lines = Assert.IsType<FileDiffResult.Lines>(await Diff(old, (_, args, _, _) => Task.FromResult(args[0] == "diff" ? (0, "@@ -1 +1 @@\n+x\n") : (0, _root.Path))));
        Assert.Equal("+x", lines.Text[^1]);
    }

    [Fact]
    public async Task ACommittedChangeStillHasItsDiffAndNobodyElsesWorkIsInIt()
    {
        void Git(params string[] args)
        {
            var start = new ProcessStartInfo("git") { WorkingDirectory = _root.Path, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            start.Environment["GIT_AUTHOR_NAME"] = start.Environment["GIT_COMMITTER_NAME"] = "Test";
            start.Environment["GIT_AUTHOR_EMAIL"] = start.Environment["GIT_COMMITTER_EMAIL"] = "test@example.com";
            using var process = Process.Start(start)!;
            process.WaitForExit(20_000);
            Assert.Equal(0, process.ExitCode);
        }
        _root.Write("a.txt", "1\n");
        Git("init", "-q");
        Git("config", "core.autocrlf", "false");
        Git("add", ".");
        Git("commit", "-q", "-m", "start");
        _root.Write("a.txt", "0\n1\n"); // the person's own, uncommitted
        var turn = Begin("t1");
        Change(turn, "a.txt", "0\n1\n2\n");
        Told("t1", "a.txt", FileEditOperation.Modified, 1, 0);
        End(turn);
        async Task<IReadOnlyList<string>> Lines() => Assert.IsType<FileDiffResult.Lines>(await Diff(Assert.Single(Files()), GitSync.ProcessRunner())).Text;
        string[] expected = ["--- a/a.txt", "+++ b/a.txt", "@@ -1,2 +1,3 @@", " 0", " 1", "+2"];
        Assert.Equal(expected, await Lines());
        Git("commit", "-q", "-am", "done");
        Assert.Equal(expected, await Lines());
    }

    // MARK: Prompts

    [Fact]
    public void TheLatestPromptAndTheWholeChatEachHaveTheirOwnChange()
    {
        _root.Write("a.txt", "1\n");
        var first = Begin("t1");
        Change(first, "a.txt", "1\n2\n");
        Told("t1", "a.txt", FileEditOperation.Modified, 1, 0);
        Change(first, "b.txt", "x\n");
        Told("t1", "b.txt", FileEditOperation.Created, 1, 0);
        End(first);
        var second = Begin("t2");
        Change(second, "a.txt", "1\n3\n");
        Told("t2", "a.txt", FileEditOperation.Modified, 1, 1);
        Assert.Equal(["a.txt Edited +1 −1"], Rows(running: second, since: "t2")); // at work
        Assert.Equal(["a.txt Edited +1 −0", "b.txt Created +1 −0"], Rows(running: second));
        End(second);
        Assert.Equal(["a.txt Edited +1 −1"], Rows(since: "t2"));
        Assert.Equal(["a.txt Edited +1 −0", "b.txt Created +1 −0"], Rows());
    }

    [Fact]
    public void AFileThatCameOutAsItWentInIsntListed()
    {
        var turn = Begin("t1");
        Change(turn, "scratch.py", "print(1)\n");
        Told("t1", "scratch.py", FileEditOperation.Created, 1, 0);
        Change(turn, "scratch.py", null);
        Told("t1", "scratch.py", FileEditOperation.Deleted);
        Assert.Empty(Rows(running: turn));
        Assert.Null(End(turn));
        Assert.Empty(Rows());
        Assert.Empty(Rows(since: "t1"));
        Assert.Empty(_store.List("chat-1")); // nothing to rewind
        // As long as the turn's record is kept, which is as long as any other's.
        _store.Prune(now: DateTimeOffset.Now.AddDays(2));
        Assert.Empty(Rows());
    }

    [Fact]
    public void ARewoundTurnsFilesGoAndComeBackWithTheRewindRewound()
    {
        _root.Write("a.txt", "1\n");
        var turn = Begin("t1");
        Change(turn, "a.txt", "1\n2\n");
        Told("t1", "a.txt", FileEditOperation.Modified, 1, 0);
        Change(turn, "new.txt", "x\n");
        Told("t1", "new.txt", FileEditOperation.Created, 1, 0);
        End(turn);
        Assert.Equal(2, Rows().Count);

        Rewind("t1");
        Assert.Empty(Rows());
        Assert.Empty(ChangedFiles.Rows(_store, "chat-1", null, _told, ("t1", _told[0].At)));

        Rewind(_store.List("chat-1").Single(t => t.IsRewind).Id);
        Assert.Equal(["a.txt Edited +1 −0", "new.txt Created +1 −0"], Rows());
    }

    [Fact]
    public void ARewoundTurnLeavesWhatEarlierOnesDid()
    {
        _at = _at.AddMinutes(1);
        Told("t0", "a.txt", FileEditOperation.Created, 10, 0); // no checkpoint of it is kept
        _root.Write("a.txt", "1\n");
        var turn = Begin("t1");
        Change(turn, "a.txt", "1\n2\n");
        Told("t1", "a.txt", FileEditOperation.Modified, 1, 0);
        End(turn);
        Rewind("t1");
        Assert.Equal(["a.txt Created +10 −0"], Rows());
    }

    // MARK: After the turn

    [Fact]
    public async Task ABackgroundAgentsFilesAreReadAsTheyAreNow()
    {
        _root.Write("a.txt", "1\n");
        _root.Write("b.txt", "1\n");
        _root.Write("gone.txt", "1\n");
        var first = Begin("t1");
        Change(first, "a.txt", "1\n2\n");
        Told("t1", "a.txt", FileEditOperation.Modified, 1, 0);
        End(first);
        // The agent it started goes on after its end, into the next prompt, and is told of there.
        Change(first, "a.txt", "1\n2\n3\n");
        Change(first, "b.txt", "1\n2\n");
        Change(first, "gone.txt", null);
        Assert.Equal(["a.txt Edited +1 −0", "b.txt Edited +1 −0", "gone.txt Deleted +0 −1"], Rows()); // still at work
        var second = Begin("t2");
        _at = DateTimeOffset.Now.AddSeconds(5);
        foreach (var (name, operation) in new[] { ("a.txt", FileEditOperation.Modified), ("b.txt", FileEditOperation.Modified), ("gone.txt", FileEditOperation.Deleted) })
            Told("t2", name, operation);
        End(second);

        Assert.Equal(["a.txt Edited +2 −0", "b.txt Edited +1 −0", "gone.txt Deleted +0 −1"], Rows());
        // Of the prompt it ended in: what it did, where that turn's record has it apart from the turn's own.
        Assert.Equal(["a.txt Edited", "b.txt Edited +1 −0", "gone.txt Deleted +0 −1"], Rows(since: "t2"));
        Assert.Contains("+3", Assert.IsType<FileDiffResult.Lines>(await Diff(Files().Single(r => r.Path == PathOf("a.txt")))).Text);
        Assert.Contains("+++ /dev/null", Assert.IsType<FileDiffResult.Lines>(await Diff(Files().Single(r => r.Path == PathOf("gone.txt")))).Text);

        // Nobody tells of it after a relaunch; the record does.
        _told.RemoveAll(r => r.PromptId == "t2");
        Assert.Equal(["a.txt Edited +1 −0", "b.txt Edited +1 −0", "gone.txt Deleted +0 −1"], Rows());
    }

    [Fact]
    public void WhatABackgroundAgentDidGoesWithItsTurnWhenThatIsRewound()
    {
        _root.Write("b.txt", "1\n");
        var first = Begin("t1");
        Change(first, "a.txt", "1\n");
        End(first);
        Change(first, "b.txt", "1\n2\n"); // after its end, and told of in the next prompt
        End(Begin("t2"));
        Told("t2", "b.txt", FileEditOperation.Modified);
        Assert.Equal(["b.txt Edited +1 −0"], Rows(since: "t2"));
        Rewind("t1", changedSinceToo: true);
        Assert.Equal("1\n", File.ReadAllText(PathOf("b.txt")));
        Assert.Empty(Rows(since: "t2"));
        Assert.Empty(Rows());
    }

    // MARK: Commands

    [Fact]
    public void ACommandsFilesHaveTheirLinesAndItsFoldersArentFiles()
    {
        _root.Write("a.txt", "1\n");
        _root.Write("dir/other.txt", "x\n");
        var turn = Begin("t1");
        void Run(string command, Action work)
        {
            var before = turn.BeforeShell(_root.Path, new ShellCommandLine(command, _root.Path, ShellKind.Bash, "run_shell_command"));
            work();
            var changes = turn.AfterShell(before, "run_shell_command");
            foreach (var edit in FileEdits.OfFinishedCall("run_shell_command", System.Text.Json.JsonSerializer.Serialize(new { command }), "", true, changes,
                         _root.Path, ShellKind.Bash, before?.Looked))
                _told.Add(new FileEditRecord(edit, "t1", _at.AddSeconds(_told.Count + 1)));
        }
        Run("rm missing.txt", () => { });
        Run("mv a.txt dir", () => File.Move(PathOf("a.txt"), PathOf("dir/a.txt")));
        Run("echo one > new.txt", () => _root.Write("new.txt", "one\n"));
        string[] expected = ["a.txt Deleted +0 −1", "a.txt Created +1 −0", "new.txt Created +1 −0"];
        Assert.Equal(expected, Rows(running: turn));
        End(turn);
        Assert.Equal(expected, Rows());
        // And without the checkpoint, once it is pruned, the same files.
        _store.DeleteChat("chat-1");
        Assert.Equal(["a.txt Deleted", "a.txt Created", "new.txt Created"], Rows());
        // A folder a record from before names isn't listed where its files are known.
        turn = Begin("t2");
        Change(turn, "dir/b.txt", "x\n");
        End(turn);
        _told.Clear();
        Told("t2", "dir", FileEditOperation.Created);
        Assert.Equal(["b.txt Created +1 −0"], Rows());
    }

    // MARK: Large and binary files

    [Fact]
    public async Task AFileTooLargeToKeepHasTheLinesItsCallsSaid()
    {
        var path = PathOf("big.log");
        using (var big = File.Create(path)) big.SetLength(CheckpointStore.MaxFileBytes + 10);
        var turn = Begin("t1");
        turn.BeforeChange(path, "edit");
        using (var big = File.OpenWrite(path)) big.SetLength(CheckpointStore.MaxFileBytes + 20);
        Told("t1", "big.log", FileEditOperation.Modified, 2, 1);
        End(turn);
        Assert.Equal(["big.log Edited +2 −1"], Rows());
        var row = Assert.Single(Files());
        Assert.StartsWith("No diff: too large to keep", Assert.IsType<FileDiffResult.Message>(await Diff(row)).Text);
        // git may still have it.
        var lines = await Diff(row, (_, args, _, _) => Task.FromResult(args[0] == "diff" ? (0, "@@ -1 +1 @@\n+x\n") : (0, _root.Path)));
        Assert.Equal("+x", Assert.IsType<FileDiffResult.Lines>(lines).Text[^1]);

        // One that has grown too large since a turn ended isn't read either.
        _told.Clear();
        _root.Write("grown.log", "1\n");
        var late = Begin("t2");
        Change(late, "x.txt", "x\n");
        End(late);
        late.BeforeChange(PathOf("grown.log"), "edit");
        using (var big = File.OpenWrite(PathOf("grown.log"))) big.SetLength(CheckpointStore.MaxFileBytes + 10);
        row = Files().Single(r => r.Path == PathOf("grown.log"));
        Assert.Equal((FileEditOperation.Modified, null, null), (row.Operation, row.Added, row.Removed));
        Assert.StartsWith("No diff: too large to keep", Assert.IsType<FileDiffResult.Message>(await Diff(row)).Text);
    }

    [Fact]
    public async Task ABinaryFileHasNoLinesAndALongOneStillHasItsDiff()
    {
        File.WriteAllBytes(PathOf("a.png"), [0x89, 0, 1, 2]);
        _root.Write("long.txt", string.Concat(Enumerable.Range(0, 30_000).Select(i => $"{i}\n")));
        var turn = Begin("t1");
        turn.BeforeChange(PathOf("a.png"), "run_shell_command");
        File.WriteAllBytes(PathOf("a.png"), [0x89, 0, 1, 2, 3, 0xff]);
        Change(turn, "long.txt", File.ReadAllText(PathOf("long.txt")) + "one more\n");
        End(turn);
        Assert.Equal(["a.png Edited", "long.txt Edited +1 −0"], Rows());
        Assert.StartsWith("Binary file:", Assert.IsType<FileDiffResult.Message>(await Diff(Files().Single(r => r.Path == PathOf("a.png")))).Text);
        Assert.Contains("+one more", Assert.IsType<FileDiffResult.Lines>(await Diff(Files().Single(r => r.Path == PathOf("long.txt")))).Text);
    }

    [Fact]
    public void ARowIsTheSameUntilSomethingInItChanges()
    {
        var turn = Begin("t1");
        Change(turn, "a.txt", "1\n");
        var one = Assert.Single(Files(turn));
        Assert.True(one.Shows(Assert.Single(Files(turn)))); // (a turn at work doesn't make its rows new each time they are read)
        Change(turn, "a.txt", "2\n");
        Assert.False(one.Shows(Assert.Single(Files(turn)))); // as many lines, but another diff
    }
}
