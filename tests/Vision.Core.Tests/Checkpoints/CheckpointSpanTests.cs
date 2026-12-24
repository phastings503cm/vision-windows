namespace Vision.Core.Tests;

/// <summary>What a span of turns (the latest prompt's, the whole chat's) changed, one row per file: from before the first turn
/// that touched it to after the last, a running turn included, and without what a rewind put back.</summary>
public sealed class CheckpointSpanTests : IDisposable
{
    private readonly TempDirectory _data = new("vision-checkpoints");
    private readonly TempDirectory _root = new("vision-span");
    private readonly CheckpointStore _store;
    private DateTimeOffset _at = DateTimeOffset.Now.AddHours(-1);

    public CheckpointSpanTests() => _store = new CheckpointStore(_data["checkpoints"]);

    public void Dispose()
    {
        _data.Dispose();
        _root.Dispose();
    }

    private string PathOf(string name) => Path.GetFullPath(_root[name]);

    private TurnRecorder Begin(string id) => new(_store, "chat-1", id, _root.Path, id, _at = _at.AddMinutes(1));

    /// <summary>A turn that leaves each file with this text (null = deletes it).</summary>
    private TurnCheckpoint Turn(string id, params (string Name, string? Text)[] files)
    {
        var recorder = Begin(id);
        Write(recorder, files);
        return recorder.Finish(_at.AddSeconds(30))!;
    }

    private void Write(TurnRecorder recorder, params (string Name, string? Text)[] files)
    {
        foreach (var (name, text) in files)
        {
            recorder.BeforeChange(PathOf(name), "edit");
            if (text is null) File.Delete(PathOf(name));
            else _root.Write(name, text);
        }
    }

    private TurnCheckpoint? Rewind(string turnId, bool includeConflicts = false)
    {
        var recorder = Begin(TurnCheckpoint.RewindPrefix + Guid.NewGuid());
        CheckpointRewind.Apply(_store, CheckpointRewind.Plan(_store, _store.Load("chat-1", turnId)!), includeConflicts, recorder, _at);
        return recorder.Finish(_at);
    }

    /// <summary>"a.txt Modified +1 −0" per row, by name.</summary>
    private List<string> Rows(string? since = null, TurnRecorder? running = null, DateTimeOffset? sentAt = null)
    {
        var turns = CheckpointSpan.Turns(_store, "chat-1", running);
        return CheckpointSpan.Changes(_store, since is null ? turns : CheckpointSpan.Since(turns, since, sentAt ?? _at)).OrderBy(c => c.File.Path, StringComparer.Ordinal)
            .Select(c => $"{Path.GetFileName(c.File.Path)} {c.File.Change} +{c.File.Added} −{c.File.Removed}").ToList();
    }

    [Fact]
    public void AFilesRowRunsFromBeforeItsFirstTurnToAfterItsLast()
    {
        _root.Write("a.txt", "1\n");
        Turn("t1", ("a.txt", "1\n2\n"), ("new.txt", "x\n"), ("passing.txt", "x\n"));
        Turn("t2", ("a.txt", "1\n2\n3\n"), ("passing.txt", null));

        Assert.Equal(["a.txt Modified +2 −0", "new.txt Created +1 −0"], Rows());
        Assert.Equal(["a.txt Modified +1 −0", "passing.txt Deleted +0 −1"], Rows(since: "t2"));

        var row = CheckpointSpan.Changes(_store, CheckpointSpan.Turns(_store, "chat-1"))[0];
        Assert.Equal((PathOf("a.txt"), 2, "edit"), (row.File.Path, row.Turns, row.File.By)); // the most recently touched first
        var diff = CheckpointRewind.Diff(_store, row.File, _root.Path);
        Assert.Contains("+2", diff);
        Assert.Contains("+3", diff);
    }

    [Fact]
    public void TheTurnAtWorkCountsAsItStands()
    {
        _root.Write("a.txt", "1\n");
        Turn("t1", ("a.txt", "1\n2\n"));
        var running = Begin("t2");
        Write(running, ("a.txt", "1\n2\n3\n"));
        // A command still going has deleted this one already.
        var gone = _root.Write("gone.txt", "x\n");
        running.BeforeShell(_root.Path, new ShellCommandLine("rm gone.txt && sleep 9", _root.Path, ShellKind.Bash, "run_shell_command"));
        File.Delete(gone);

        Assert.Equal(["a.txt Modified +1 −0", "gone.txt Deleted +0 −1"], Rows(since: "t2", running: running));
        Assert.Equal(["a.txt Modified +2 −0", "gone.txt Deleted +0 −1"], Rows(running: running));
        Write(running, ("a.txt", "1\n"));
        Assert.Equal(["gone.txt Deleted +0 −1"], Rows(running: running));
        running.Finish();
        Assert.Equal(["gone.txt Deleted +0 −1"], Rows());
    }

    [Fact]
    public void LookingAtATurnAtWorkLeavesNoCopiesBehind()
    {
        _root.Write("a.txt", "1\n");
        Turn("t1", ("a.txt", "1\n2\n"));
        var running = Begin("t2");
        for (var i = 0; i < 3; i++)
        {
            Write(running, ("a.txt", $"1\n2\nstep {i}\n"));
            var row = Assert.Single(CheckpointSpan.Changes(_store, CheckpointSpan.Turns(_store, "chat-1", running)));
            Assert.Equal((2, 0), (row.File.Added, row.File.Removed));
            Assert.Contains($"+step {i}", CheckpointRewind.Diff(_store, row.File, _root.Path)); // as it stands
            Assert.False(_store.Has(CheckpointStore.Hash(File.ReadAllBytes(PathOf("a.txt")))));
        }
        // The end of the turn keeps what it left, though the file hasn't moved since it was last looked at.
        var turn = running.Finish()!;
        Assert.True(_store.Has(Assert.Single(turn.Files).After!));
        Assert.Contains("+step 2", CheckpointRewind.Diff(_store, turn.Files[0], _root.Path));
    }

    [Fact]
    public void ARewoundTurnIsLeftOutUntilItsRewindIsRewound()
    {
        _root.Write("a.txt", "1\n");
        Turn("t1", ("a.txt", "1\n2\n"));
        Turn("t2", ("a.txt", "1\n2\n3\n"), ("new.txt", "x\n"));
        var rewind = Rewind("t2")!;
        Assert.Empty(Rows(since: "t2"));
        Assert.Equal(["a.txt Modified +1 −0"], Rows());

        Rewind(rewind.Id);
        Assert.Equal(["a.txt Modified +1 −0", "new.txt Created +1 −0"], Rows(since: "t2"));
        Assert.Equal(["a.txt Modified +2 −0", "new.txt Created +1 −0"], Rows());
    }

    /// <summary>Saved times are whole seconds, and a rewind's id is made up: neither says which of the two came first.</summary>
    [Theory]
    [InlineData("a", "b")]
    [InlineData("b", "a")]
    public void ARewindRewoundWithinTheSecondStillBringsItsTurnBack(string first, string second)
    {
        _root.Write("a.txt", "1\n");
        Turn("t1", ("a.txt", "1\n2\n"));
        void Undo(string turnId, string name)
        {
            var recorder = new TurnRecorder(_store, "chat-1", TurnCheckpoint.RewindPrefix + name, _root.Path, name, _at);
            CheckpointRewind.Apply(_store, CheckpointRewind.Plan(_store, _store.Load("chat-1", turnId)!), includeConflicts: false, recorder, _at);
            recorder.Finish(_at);
        }
        Undo("t1", first);
        Assert.Empty(Rows());
        Undo(TurnCheckpoint.RewindPrefix + first, second);
        Assert.Equal(["a.txt Modified +1 −0"], Rows());
        Assert.Equal(["a.txt Modified +1 −0"], Rows(since: "t1"));
    }

    [Fact]
    public void AFileARewindLeftAloneStaysListed()
    {
        _root.Write("a.txt", "1\n");
        _root.Write("b.txt", "1\n");
        Turn("t1", ("a.txt", "2\n"), ("b.txt", "2\n"));
        _root.Write("b.txt", "the person's own\n"); // changed since: the rewind leaves it
        Rewind("t1");
        Assert.Equal(["b.txt Modified +1 −1"], Rows());
    }

    [Fact]
    public void AFileThePersonHadPutBackAlreadyIsntListedOnceItsTurnIsRewound()
    {
        Turn("t1", ("new.txt", "x\n"), ("other.txt", "x\n"));
        File.Delete(PathOf("new.txt"));
        Rewind("t1"); // nothing to do for new.txt, so the rewind has no word about it
        Assert.Empty(Rows());
    }

    [Fact]
    public void RewindingAnOlderTurnIsNoChangeOfTheLatestPrompts()
    {
        _root.Write("a.txt", "1\n");
        Turn("t1", ("a.txt", "2\n"));
        Turn("t2", ("b.txt", "x\n"));
        Rewind("t1");
        Assert.Equal(["b.txt Created +1 −0"], Rows(since: "t2"));
    }

    [Fact]
    public void WhatTheChatDidByItselfAfterThePromptIsThePrompts()
    {
        Turn("t1", ("a.txt", "x\n"));
        Turn("t2", ("b.txt", "x\n"));
        Turn("auto-1", ("c.txt", "x\n"));
        Assert.Equal(["b.txt Created +1 −0", "c.txt Created +1 −0"], Rows(since: "t2"));
        // A prompt whose turn changed nothing has no record; only what began after it is its.
        Assert.Empty(Rows(since: "t3", sentAt: _at.AddMinutes(1)));
        Assert.Equal(["c.txt Created +1 −0"], Rows(since: "t2b", sentAt: _at.AddSeconds(-1)));
        // An earlier prompt's turn in the same second isn't (saved times are whole seconds).
        Turn("t4", ("d.txt", "x\n"));
        Assert.Empty(Rows(since: "t5"));
    }

    [Fact]
    public void AFileChangedAfterItsTurnEndedIsReadAsItIsNow()
    {
        var recorder = Begin("t1");
        Write(recorder, ("a.txt", "x\n"));
        recorder.Finish();
        _root.Write("late.txt", "1\n");
        Write(recorder, ("late.txt", "1\n2\n")); // a background agent of that turn
        Assert.Equal(["a.txt Created +1 −0", "late.txt Modified +1 −0"], Rows());
        File.Delete(PathOf("late.txt"));
        Assert.Equal(["a.txt Created +1 −0", "late.txt Deleted +0 −1"], Rows());
        _root.Write("late.txt", "1\n"); // back to what it was
        Assert.Equal(["a.txt Created +1 −0"], Rows());
    }

    [Fact]
    public void AFileAnEarlierTurnsAgentCameToLastStaysListed()
    {
        _root.Write("f.txt", "0\n");
        var first = Begin("t1");
        Write(first, ("a.txt", "x\n"));
        first.Finish();
        Turn("t2", ("f.txt", "0\n1\n"));
        Write(first, ("f.txt", "0\n1\n2\n")); // t1's background agent
        Assert.Equal(["a.txt Created +1 −0", "f.txt Modified +2 −0"], Rows());
        Assert.Equal(["f.txt Modified +1 −0"], Rows(since: "t2"));
        // A turn after that has the last word again: what the person does later isn't the chat's.
        _at = DateTimeOffset.Now.AddMinutes(1);
        var third = new TurnRecorder(_store, "chat-1", "t3", _root.Path, "t3", _at);
        Write(third, ("f.txt", "0\n1\n2\n3\n"));
        var turn = third.Finish(_at)!;
        turn.Files[0].KeptAt = _at;
        _store.Save(turn);
        _root.Write("f.txt", "the person's own\n");
        Assert.Equal(["a.txt Created +1 −0", "f.txt Modified +3 −0"], Rows());
    }

    [Fact]
    public void ARecordWithoutTimesStillCountsInTheOrderOfItsTurns()
    {
        // As Vision wrote them before it noted when a file was kept.
        _root.Write("f.txt", "0\n");
        foreach (var turn in new[] { Turn("t1", ("f.txt", "0\n1\n")), Turn("t2", ("f.txt", "0\n1\n2\n")) })
        {
            turn.Files[0].KeptAt = null;
            _store.Save(turn);
        }
        Assert.DoesNotContain("keptAt", string.Concat(Directory.GetFiles(_data["checkpoints/turns/chat-1"]).Select(File.ReadAllText)));
        Assert.Equal(["f.txt Modified +2 −0"], Rows());
    }
}
