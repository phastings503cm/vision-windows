using System.Text;

namespace Vision.Core.Tests;

/// <summary>Ported from ConversationLogDiskTests.swift and ShellResponsivenessTests.swift: what the conversation log costs the disk
/// while many chats run for hours — how much is written, what is gathered, what is kept beside a chat's file — and what still
/// reads back (older files, missing pieces, files that can't be read).</summary>
public sealed class ConversationLogDiskTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-log-disk");
    private readonly List<ConversationLog> _logs = [];

    public void Dispose()
    {
        foreach (var log in _logs) log.Flush(wait: true);
        _root.Dispose();
    }

    private string Folder(string name = "conversations") => _root[name];

    /// <summary>Long enough that nothing is written until a test flushes (the delay itself is tested on its own): the log's
    /// timer runs on the thread pool, so a zero delay could write a turn's rows one by one while the test records them.</summary>
    private static readonly TimeSpan UntilFlushed = TimeSpan.FromMinutes(10);

    private ConversationLog MakeLog(string name = "conversations") => Open(Folder(name), UntilFlushed);

    private ConversationLog Open(string folder, TimeSpan? writeDelay = null)
    {
        var log = new ConversationLog(folder);
        if (writeDelay is { } delay) log.WriteDelay = delay;
        _logs.Add(log);
        return log;
    }

    /// <summary>Tool output that differs per call (so each is its own blob).</summary>
    private static string Output(int index, int bytes = 20_000)
    {
        var line = $"line {index}: " + new string('x', 70) + "\n";
        return string.Concat(Enumerable.Repeat(line, bytes / Encoding.UTF8.GetByteCount(line) + 1));
    }

    private static void RecordTurn(ConversationLog log, string id, int index)
    {
        log.RecordItem(id, "user", $"do step {index}");
        log.RecordItem(id, "tool", "ran it", toolName: "run_shell_command", argSummary: $"make {index}", output: Output(index));
        log.RecordItem(id, "assistant", string.Concat(Enumerable.Repeat("done. ", 50)));
    }

    private static void RecordShortTurns(ConversationLog log, string id, int from, int to)
    {
        for (var index = from; index < to; index++)
        {
            log.RecordItem(id, "user", $"prompt {index}");
            log.RecordItem(id, "assistant", string.Concat(Enumerable.Repeat($"answer {index}. ", 60)));
        }
    }

    private static long Size(string path) => new FileInfo(path).Length;

    private static string[] Names(string folder) =>
        Directory.Exists(folder) ? Directory.EnumerateFileSystemEntries(folder).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal).ToArray() : [];

    // MARK: Bytes written

    [Fact]
    public void BytesWrittenPerTurnStayRoughlyConstantAsTheChatGrows()
    {
        var log = MakeLog();
        log.Upsert("c", null, "Long", null);
        var perTurn = new List<long>();
        for (var index = 0; index < 60; index++)
        {
            var before = log.BytesWritten;
            RecordTurn(log, "c", index);
            log.Flush(wait: true);
            perTurn.Add(log.BytesWritten - before);
        }
        var early = perTurn.Skip(5).Take(5).Sum() / 5;
        var late = perTurn.Skip(55).Take(5).Sum() / 5;
        // 60 turns hold 1.2 MB of output; a whole-file rewrite would write all of it every turn by the end.
        Assert.True(late < 80_000, $"a turn writes its own output and a small file, not every earlier output ({late} bytes)");
        Assert.True(late < early * 3, $"early {early} bytes a turn, late {late}");
        Assert.True(Size(log.StoredPath("c")) < 100_000, "the chat file itself stays small");
        Assert.Equal(Enumerable.Range(0, 60).Select(i => Output(i)),
                     Open(log.StorageDirectory).LoadItems("c").Where(r => r.Kind == "tool").Select(r => r.Output));
    }

    /// <summary>Output already written is not hashed again on every later write of the chat: a multi-hour chat holds tens of
    /// megabytes of it, and each write would otherwise run SHA-256 over all of it.</summary>
    [Fact]
    public void OutputAlreadyWrittenIsNotHashedAgain()
    {
        var log = MakeLog();
        log.Upsert("h", null, "H", null);
        for (var index = 0; index < 20; index++) RecordTurn(log, "h", index);
        log.Flush(wait: true);
        var before = log.HashedBytes;
        log.RecordItem("h", "notice", "one more");
        log.Flush(wait: true);
        Assert.Equal(0, log.HashedBytes - before);
        log.RecordItem("h", "tool", null, toolName: "run", output: Output(99));
        log.Flush(wait: true);
        Assert.Equal(Encoding.UTF8.GetByteCount(Output(99)), log.HashedBytes - before);
        // Released and read back: the strings are new, so they are hashed once more (and the cache let go of).
        log.Release("h");
        log.RecordItem("h", "notice", "after release");
        log.Flush(wait: true);
        Assert.Equal(21, Open(log.StorageDirectory).LoadItems("h").Count(r => r.Kind == "tool"));
    }

    [Fact]
    public void ShortOutputStaysInTheRow()
    {
        var log = MakeLog();
        log.Upsert("s", null, "Short", null);
        log.RecordItem("s", "tool", null, toolName: "read_file", argSummary: "a", output: "small");
        log.Flush(wait: true);
        Assert.Contains("\"small\"", File.ReadAllText(Path.Combine(log.StorageDirectory, "s.json")));
        Assert.False(Directory.Exists(Path.Combine(log.StorageDirectory, "s.blobs")));
    }

    /// <summary>SOAK-8: the running count of bytes the log has written, what the soak test samples.</summary>
    [Fact]
    public void BytesWrittenCountsEveryWrite()
    {
        var log = MakeLog();
        Assert.Equal(0, log.BytesWritten);
        log.Upsert("b", null, "Counted", null);
        log.RecordItem("b", "user", "hello");
        log.Flush(wait: true);
        var first = log.BytesWritten;
        var file = Size(log.StoredPath("b"));
        var sidecar = Size(Path.Combine(log.StorageDirectory, "b.meta"));
        Assert.Equal(file + sidecar, first);
        log.RecordItem("b", "tool", "read", toolName: "read_file", output: Output(1));
        log.Flush(wait: true);
        var blob = Directory.EnumerateFiles(Path.Combine(log.StorageDirectory, "b.blobs")).Sum(Size);
        Assert.Equal(first + Size(log.StoredPath("b")) + Size(Path.Combine(log.StorageDirectory, "b.meta")) + blob, log.BytesWritten);
        // A log opened again starts counting from nothing.
        Assert.Equal(0, Open(log.StorageDirectory, UntilFlushed).BytesWritten);
    }

    // MARK: Older files, missing pieces

    [Fact]
    public void AnOldLogWithInlineOutputStillLoadsAndMovesItsOutputOutOnTheNextWrite()
    {
        var dir = Folder("old");
        Directory.CreateDirectory(dir);
        var big = Output(1);
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            session = new { id = "o", title = "Old", updatedAt = "2026-01-01T00:00:00Z" },
            items = new object[]
            {
                new { seq = 0, kind = "user", text = "hi", isError = false },
                new { seq = 1, kind = "tool", toolName = "run", output = big, isError = false },
            },
        });
        File.WriteAllText(Path.Combine(dir, "o.json"), json);

        var log = Open(dir, UntilFlushed);
        Assert.Equal("Old", log.Session("o")!.Title);
        Assert.Equal(big, log.LoadItems("o")[^1].Output);
        log.RecordItem("o", "notice", "later");
        log.Flush(wait: true);
        Assert.DoesNotContain(big[..200], File.ReadAllText(Path.Combine(dir, "o.json")));
        Assert.Equal([null, big, null], Open(dir).LoadItems("o").Select(r => r.Output));
    }

    [Fact]
    public void AMissingBlobLeavesANoteNotAFailure()
    {
        var log = MakeLog();
        log.Upsert("m", null, "M", null);
        log.RecordItem("m", "tool", null, toolName: "run", output: Output(2));
        log.RecordItem("m", "assistant", "ok");
        log.Flush(wait: true);
        Directory.Delete(Path.Combine(log.StorageDirectory, "m.blobs"), recursive: true);
        var rows = ConversationLog.ReadRows(log.StoredPath("m"), "m");
        Assert.NotNull(rows);
        Assert.StartsWith(ChatBlobs.UnavailableNote, rows[0].Output);
        Assert.Null(rows[^1].Output);
        Assert.Equal("ok", rows[^1].Text);
    }

    /// <summary>A blob that couldn't be read for a moment (a virus scanner or indexer holding it) shows the note, but the chat
    /// keeps pointing at it: rewriting the chat, even after a compaction's resync, neither stores the note in its place nor
    /// sweeps the blob away, so the output is back at the next load.</summary>
    [Fact]
    public void ABlobThatCouldNotBeReadForAMomentIsNotLost()
    {
        var log = MakeLog();
        log.Upsert("t", null, "T", null);
        log.RecordItem("t", "tool", null, toolName: "run", output: Output(5));
        log.Flush(wait: true);
        var blob = Assert.Single(Directory.EnumerateFiles(Path.Combine(log.StorageDirectory, "t.blobs")));

        using (new FileStream(blob, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            // Read back while the blob can't be opened, then rewritten the way a finished turn does it.
            var reopened = Open(log.StorageDirectory, UntilFlushed);
            var rows = reopened.LoadItems("t");
            Assert.StartsWith(ChatBlobs.UnavailableNote, rows[0].Output);
            // A resync rebuilds the rows from the timeline: only the text survives, not the row itself.
            var replayed = rows.Select(r => new LogItemRow("t", r.Seq, r.Kind, r.Text, r.ToolName, r.ArgSummary,
                r.Output is { } text ? new string(text.AsSpan()) : null, r.IsError, r.At)).ToList();
            reopened.Resync("t", replayed);
            reopened.RecordItem("t", "notice", "later");
            reopened.Flush(wait: true);
        }

        Assert.True(File.Exists(blob), "not swept");
        Assert.Equal(Output(5), Open(log.StorageDirectory).LoadItems("t")[0].Output);
    }

    [Fact]
    public void AnUnreadableFileIsSetAsideNotWrittenOver()
    {
        var log = MakeLog();
        log.Upsert("u", null, "U", null);
        log.RecordItem("u", "user", "first");
        log.Flush(wait: true);
        log.Release("u");
        log.WaitForQueuedWrites();
        File.WriteAllText(log.StoredPath("u"), "not json");
        log.RecordItem("u", "user", "second");
        log.Flush(wait: true);
        var aside = Names(log.StorageDirectory).Where(n => n.StartsWith("u.json.unreadable-", StringComparison.Ordinal)).ToList();
        Assert.Equal("not json", File.ReadAllText(Path.Combine(log.StorageDirectory, Assert.Single(aside))));
        Assert.Equal(["second"], Open(log.StorageDirectory).LoadItems("u").Select(r => r.Text));
    }

    /// <summary>Set aside twice within the same second: the second copy gets a name of its own rather than failing the move
    /// (which would have let the write after it go over the file).</summary>
    [Fact]
    public void ASecondUnreadableFileInTheSameSecondIsSetAsideToo()
    {
        var log = MakeLog();
        log.Upsert("v", null, "V", null);
        var path = log.StoredPath("v");
        for (var round = 0; round < 2; round++)
        {
            log.RecordItem("v", "user", $"round {round}");
            log.Flush(wait: true);
            log.Release("v");
            log.WaitForQueuedWrites();
            File.WriteAllText(path, $"broken {round}");
            _ = log.LoadItems("v");
        }
        log.RecordItem("v", "user", "last");
        log.Flush(wait: true);
        var kept = Names(log.StorageDirectory).Where(n => n.StartsWith("v.json.unreadable-", StringComparison.Ordinal))
            .Select(n => File.ReadAllText(Path.Combine(log.StorageDirectory, n)));
        Assert.Equal(["broken 0", "broken 1"], kept.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ADetailsOnlyWriteNeverGoesOverAFileItCannotRead()
    {
        var log = MakeLog();
        log.Upsert("w", null, "W", null);
        log.RecordItem("w", "user", "kept");
        log.Flush(wait: true);
        log.Release("w");
        log.WaitForQueuedWrites();
        File.WriteAllText(log.StoredPath("w"), "{ damaged");
        var failed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        log.WriteFailed += reason => failed.TrySetResult(reason);
        log.Touch("w", "Renamed");   // its timeline isn't loaded: only the details change
        log.Flush(wait: true);
        Assert.Equal("{ damaged", File.ReadAllText(log.StoredPath("w")));
        // Said, rather than found out at the next launch.
        Assert.False(string.IsNullOrEmpty(await failed.Task.WaitAsync(TimeSpan.FromSeconds(10))));
    }

    /// <summary>Every later write usually fails the same way: the failure is said once, not once per write (Vision for macOS:
    /// at most every two minutes).</summary>
    [Fact]
    public async Task AWriteThatKeepsFailingIsReportedOnce()
    {
        var log = MakeLog();
        log.Upsert("f", null, "F", null);
        log.RecordItem("f", "user", "kept");
        log.Flush(wait: true);
        log.Release("f");
        log.WaitForQueuedWrites();
        File.WriteAllText(log.StoredPath("f"), "{ damaged");
        var reports = 0;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        log.WriteFailed += _ =>
        {
            Interlocked.Increment(ref reports);
            first.TrySetResult();
        };
        for (var attempt = 0; attempt < 3; attempt++)
        {
            log.Touch("f", $"Renamed {attempt}");
            log.Flush(wait: true);
        }
        await first.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(200);
        Assert.Equal(1, Volatile.Read(ref reports));
        Assert.Equal("{ damaged", File.ReadAllText(log.StoredPath("f")));
    }

    /// <summary>A write that lands after one failed says so, so a banner about the failure can come down (the health package's
    /// save-failure banner listens).</summary>
    [Fact]
    public async Task AWriteThatLandsAfterAFailureSaysSo()
    {
        var log = MakeLog();
        log.Upsert("r", null, "R", null);
        log.RecordItem("r", "user", "kept");
        log.Flush(wait: true);
        log.Release("r");
        log.WaitForQueuedWrites();
        File.WriteAllText(log.StoredPath("r"), "{ damaged");
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        log.WriteFailed += _ => failed.TrySetResult();
        log.WriteRecovered += () => recovered.TrySetResult();
        log.Touch("r", "Renamed");
        log.Flush(wait: true);
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(recovered.Task.IsCompleted);
        log.Upsert("s", null, "S", null);
        log.Flush(wait: true);
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // MARK: Gathering

    [Fact]
    public void WritesWaitingForTheDiskKeepOnlyTheNewestSnapshot()
    {
        var log = MakeLog();
        log.Upsert("a", null, "A", null);
        log.Flush(wait: true);
        var before = log.EncodeCount;
        var release = log.HoldWrites();
        for (var index = 0; index < 25; index++)
        {
            log.RecordItem("a", "user", $"message {index}");
            log.Flush();
        }
        Assert.Equal(25, log.ItemsInMemory("a")!.Count);
        release();
        log.Flush(wait: true);
        Assert.Equal(1, log.EncodeCount - before);
        Assert.Equal("message 24", Open(log.StorageDirectory).LoadItems("a")[^1].Text);
    }

    [Fact]
    public void DetailsChangedWhileRowsWaitKeepTheRows()
    {
        var log = MakeLog();
        log.Upsert("d", null, "D", null);
        log.Flush(wait: true);
        var release = log.HoldWrites();
        log.RecordItem("d", "user", "kept");
        log.Release("d");   // rows handed to the writer, dropped from memory
        log.Touch("d", "Renamed");
        log.Flush();
        release();
        log.Flush(wait: true);
        var again = Open(log.StorageDirectory);
        Assert.Equal("Renamed", again.Session("d")!.Title);
        Assert.Equal(["kept"], again.LoadItems("d").Select(r => r.Text));
    }

    [Fact]
    public async Task ARunningTurnGathersChangesLongerAndItsEndWritesThem()
    {
        var log = MakeLog();
        log.WriteDelay = TimeSpan.FromMilliseconds(50);
        log.Upsert("r", null, "R", null);
        // About 600 KB of rows in the file itself (text stays in the rows, and 60 rows are too few to seal any): the turn's
        // writes wait over a second.
        for (var index = 0; index < 60; index++) log.RecordItem("r", "assistant", $"{index} " + new string('y', 10_000));
        log.Flush(wait: true);
        log.BeginTurn("r");
        var before = log.EncodeCount;
        log.RecordItem("r", "user", "during");
        await Task.Delay(400);
        log.WaitForQueuedWrites();
        Assert.Equal(0, log.EncodeCount - before);
        log.EndTurn("r");
        log.WaitForQueuedWrites();
        Assert.Equal(1, log.EncodeCount - before);
        Assert.Equal("during", Open(log.StorageDirectory).LoadItems("r")[^1].Text);
    }

    [Fact]
    public async Task AChatNotRunningKeepsTheShortDelay()
    {
        var log = MakeLog();
        log.WriteDelay = TimeSpan.FromMilliseconds(50);
        log.Upsert("n", null, "N", null);
        for (var index = 0; index < 60; index++) log.RecordItem("n", "assistant", $"{index} " + new string('y', 10_000));
        log.Flush(wait: true);
        var before = log.EncodeCount;
        log.RecordItem("n", "user", "idle");
        await Task.Delay(400);
        log.WaitForQueuedWrites();
        Assert.Equal(1, log.EncodeCount - before);
    }

    [Fact]
    public void ChangesWaitForTheDelayBeforeTheyAreWritten()
    {
        var log = Open(Folder(), TimeSpan.FromSeconds(600));
        log.Upsert("g", null, "G", null);
        log.RecordItem("g", "user", "one");
        log.RecordItem("g", "user", "two");
        log.RecordItem("g", "user", "three");
        log.WaitForQueuedWrites();
        Assert.False(File.Exists(Path.Combine(log.StorageDirectory, "g.json")), "nothing written on the spot");
        log.Flush(wait: true);
        Assert.Equal(["one", "two", "three"], new ConversationLog(log.StorageDirectory).LoadItems("g").Select(r => r.Text));
    }

    // MARK: Quitting

    [Fact]
    public void TheQuitFlushWritesEveryChat()
    {
        var log = Open(Folder(), TimeSpan.FromSeconds(600));
        foreach (var id in new[] { "q1", "q2", "q3" })
        {
            log.Upsert(id, null, id, null);
            RecordTurn(log, id, 7);
        }
        Assert.False(File.Exists(Path.Combine(log.StorageDirectory, "q1.json")));

        log.Flush(wait: true);

        var again = Open(log.StorageDirectory);
        foreach (var id in new[] { "q1", "q2", "q3" })
        {
            Assert.Equal(["user", "tool", "assistant"], again.LoadItems(id).Select(r => r.Kind));
            Assert.Equal(Output(7), again.LoadItems(id)[1].Output);
        }
    }

    // MARK: Reading back

    [Fact]
    public void RowsOnTheirWayToDiskReadBackWithoutTheFile()
    {
        var log = MakeLog();
        var release = log.HoldWrites();
        log.Upsert("a", null, "A", null);
        log.RecordItem("a", "user", "one");
        log.Release("a");   // handed to the writer, dropped from memory
        Assert.Equal(["one"], log.LoadItems("a").Select(r => r.Text));
        release();
        log.Flush(wait: true);
        Assert.Equal(["one"], Open(log.StorageDirectory).LoadItems("a").Select(r => r.Text));
    }

    [Fact]
    public void ChangingAnUnloadedChatsDetailsKeepsItsRows()
    {
        var dir = Folder("d");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "s.json"), """
            {"session":{"id":"s","title":"T","updatedAt":"2026-01-01T00:00:00Z"},"items":[
              {"seq":0,"kind":"user","text":"hi","isError":false,"at":"2026-01-01T00:00:00Z","futureField":{"kept":true}},
              {"seq":1,"kind":"assistant","text":"hello","isError":false,"at":"2026-01-01T00:00:01Z"}]}
            """);
        var log = Open(dir, UntilFlushed);
        log.Touch("s", "Renamed");   // timeline never loaded
        log.Flush(wait: true);
        Assert.Null(log.ItemsInMemory("s"));
        var again = Open(dir);
        Assert.Equal("Renamed", again.Session("s")!.Title);
        Assert.Equal(["hi", "hello"], again.LoadItems("s").Select(r => r.Text));
        // The rows are written back exactly as they were, including what a newer build put in them.
        Assert.Contains("\"futureField\":{\"kept\":true}", File.ReadAllText(Path.Combine(dir, "s.json")));
    }

    [Fact]
    public void LaunchReadsNoTimelineAndAReleasedChatReadsBackOnDemand()
    {
        var log = MakeLog();
        log.Upsert("l", null, "Lazy", null);
        RecordTurn(log, "l", 1);
        log.Flush(wait: true);

        var reopened = Open(log.StorageDirectory, UntilFlushed);
        Assert.Equal("Lazy", reopened.Session("l")!.Title);
        Assert.Null(reopened.ItemsInMemory("l"));
        Assert.Equal(3, reopened.LoadItems("l").Count);
        Assert.Equal(3, reopened.ItemsInMemory("l")!.Count);

        reopened.RecordItem("l", "notice", "more");
        reopened.Release("l");
        reopened.Flush(wait: true);
        Assert.Null(reopened.ItemsInMemory("l"));
        Assert.Equal(["user", "tool", "assistant", "notice"], reopened.LoadItems("l").Select(r => r.Kind));
        Assert.Equal(Output(1), reopened.LoadItems("l")[1].Output);
        // A read that doesn't keep: a search through every chat.
        reopened.Release("l");
        Assert.Equal(4, reopened.ReadRows("l")!.Count);
        Assert.Null(reopened.ItemsInMemory("l"));
    }

    [Fact]
    public void SearchAllChatsKeepsNoTimelineInMemory()
    {
        var log = MakeLog();
        log.Upsert("x", null, "X", null);
        log.RecordItem("x", "tool", null, toolName: "run", output: "nebula-kumquat " + Output(3));
        log.Upsert("y", null, "Y", null);
        log.RecordItem("y", "user", "nothing to see");
        log.Flush(wait: true);
        var reopened = Open(log.StorageDirectory);
        var results = ChatSearch.Run(reopened, "nebula-kumquat");
        Assert.Equal("x", Assert.Single(results).Session.Id);
        Assert.Null(reopened.ItemsInMemory("x"));
        Assert.Null(reopened.ItemsInMemory("y"));
    }

    [Fact]
    public void AnAdoptedReadStepsAsideForRowsRecordedMeanwhile()
    {
        var log = MakeLog();
        log.Upsert("p", null, "P", null);
        log.RecordItem("p", "user", "hi");
        log.Flush(wait: true);
        log.Release("p");
        var read = ConversationLog.ReadRows(log.StoredPath("p"), "p")!;
        log.RecordItem("p", "notice", "while it was read");
        Assert.Equal(2, log.AdoptRead("p", read).Count);

        log.Release("p");
        log.Flush(wait: true);
        var again = ConversationLog.ReadRows(log.StoredPath("p"), "p")!;
        Assert.Equal(2, log.AdoptRead("p", again).Count);
        Assert.Same(log.ItemsInMemory("p"), log.LoadItems("p"));
    }

    // MARK: Deleting, archiving

    [Fact]
    public void DeletingAChatTakesItsBlobsAndSidecar()
    {
        var log = MakeLog();
        log.Upsert("x", null, "X", null);
        RecordTurn(log, "x", 1);
        log.Flush(wait: true);
        Assert.True(Directory.Exists(Path.Combine(log.StorageDirectory, "x.blobs")));
        log.Delete("x");
        log.Flush(wait: true);
        Assert.Empty(Names(log.StorageDirectory));
    }

    [Fact]
    public void ARowRecordedAfterDeleteKeepsNothing()
    {
        var log = MakeLog();
        log.Upsert("g", null, "G", null);
        log.Delete("g");
        log.RecordItem("g", "notice", "Stopped.");
        log.UpdateLast("g", "notice", r => r with { Text = "x" });
        Assert.Null(log.ItemsInMemory("g"));
    }

    [Fact]
    public async Task AChatHandedToAnArchiveTakesItsOutputAndComesBack()
    {
        var log = MakeLog();
        var archive = _root["archive"];
        log.Upsert("z", null, "Z", null);
        RecordTurn(log, "z", 3);   // not written yet: the hand-over writes it first
        var moved = log.ReleaseForArchive("z", archive);
        Assert.NotNull(moved);
        Assert.Null(log.Session("z"));
        Assert.True(await moved);
        Assert.True(Directory.Exists(Path.Combine(archive, "z.blobs")));
        Assert.False(Directory.Exists(Path.Combine(log.StorageDirectory, "z.blobs")));
        Assert.False(File.Exists(Path.Combine(log.StorageDirectory, "z.meta")));
        Assert.Equal(Output(3), ConversationLog.ReadRows(Path.Combine(archive, "z.json"), "z")![1].Output);

        // Restored: moved back, then taken in.
        Assert.True(ConversationLog.MoveChat(Path.Combine(archive, "z.json"), log.StoredPath("z")));
        Assert.Equal("Z", log.Adopt(log.StoredPath("z"))!.Title);
        Assert.Equal(Output(3), log.LoadItems("z")[1].Output);
    }

    [Fact]
    public void CompactionSweepsOutputNoRowNamesAnyMore()
    {
        var log = MakeLog();
        log.Upsert("w", null, "W", null);
        RecordTurn(log, "w", 1);
        RecordTurn(log, "w", 2);
        log.Flush(wait: true);
        var blobs = Path.Combine(log.StorageDirectory, "w.blobs");
        Assert.Equal(2, Names(blobs).Length);
        var kept = log.LoadItems("w").TakeLast(3).Select((r, i) => r with { Seq = i }).ToList();
        log.Resync("w", kept);
        log.Flush(wait: true);
        Assert.Single(Names(blobs));
        Assert.Equal(Output(2), Open(log.StorageDirectory).LoadItems("w")[1].Output);
    }

    // MARK: Sealed runs

    [Fact]
    public void OlderRowsAreSealedSoAWriteStaysSmallHoweverLongTheChat()
    {
        var log = MakeLog();
        log.Upsert("s", null, "Sealed", null);
        RecordShortTurns(log, "s", 0, 1_000);   // 2,000 rows, ~1.7 MB of text
        log.Flush(wait: true);
        Assert.True(Size(log.StoredPath("s")) < 300_000, "only the newest rows are in the file itself");
        var before = log.BytesWritten;
        var encodesBefore = log.EncodeCount;
        log.RecordItem("s", "notice", "one more");
        log.Flush(wait: true);
        Assert.True(log.BytesWritten - before < 300_000, "one more row doesn't rewrite the chat's history");
        Assert.Equal(1, log.EncodeCount - encodesBefore);
        var reread = Open(log.StorageDirectory).LoadItems("s");
        Assert.Equal(2_001, reread.Count);
        Assert.Equal(Enumerable.Range(0, 2_001), reread.Select(r => r.Seq));
        Assert.Equal("prompt 0", reread[0].Text);
        Assert.Equal(string.Concat(Enumerable.Repeat("answer 999. ", 60)), reread[1_999].Text);
        Assert.Equal("one more", reread[^1].Text);
    }

    [Fact]
    public void ASealedRunIsWrittenOnceAndTheNewestRowsStillChange()
    {
        var log = MakeLog();
        log.Upsert("u", null, "U", null);
        RecordShortTurns(log, "u", 0, 200);
        log.Flush(wait: true);
        var blobs = Path.Combine(log.StorageDirectory, "u.blobs");
        var runs = Names(blobs).Length;
        Assert.Equal(ConversationLog.SealableRuns(400), runs);
        // The answer getting its footer is in the newest rows, never in a run.
        log.UpdateLast("u", "assistant", r => r with { Text = "edited" });
        log.Flush(wait: true);
        Assert.Equal(runs, Names(blobs).Length);
        Assert.Equal("edited", Open(log.StorageDirectory).LoadItems("u")[^1].Text);
        // The newest user row's attachments are in the newest rows too.
        log.SetAttachments("u", [new AttachmentBadge("a.txt", "Text")]);
        log.Flush(wait: true);
        Assert.Equal(runs, Names(blobs).Length);
        // Details only (the timeline released): the runs stay named.
        log.Release("u");
        log.Touch("u", "Renamed");
        log.Flush(wait: true);
        Assert.Equal(400, Open(log.StorageDirectory).LoadItems("u").Count);
    }

    [Fact]
    public void CompactionReplacesTheRunsAndSweepsTheOldOnes()
    {
        var log = MakeLog();
        log.Upsert("r", null, "R", null);
        RecordShortTurns(log, "r", 0, 400);
        log.Flush(wait: true);
        var kept = log.LoadItems("r").TakeLast(500).Select((r, i) => r with { Seq = i }).ToList();
        log.Resync("r", kept);
        log.Flush(wait: true);
        Assert.Equal(ConversationLog.SealableRuns(500), Names(Path.Combine(log.StorageDirectory, "r.blobs")).Length);
        Assert.Equal(kept.Select(r => r.Text), Open(log.StorageDirectory).LoadItems("r").Select(r => r.Text));
    }

    [Fact]
    public void AMissingSealedRunMakesTheChatUnreadableNotShorter()
    {
        var log = MakeLog();
        log.Upsert("m", null, "M", null);
        RecordShortTurns(log, "m", 0, 300);
        log.Flush(wait: true);
        var blobs = Path.Combine(log.StorageDirectory, "m.blobs");
        File.Delete(Directory.EnumerateFiles(blobs).First());
        Assert.Null(ConversationLog.ReadRows(log.StoredPath("m"), "m"));
    }

    [Fact]
    public async Task ChatSearchReadsSealedRowsAndBlobs()
    {
        var log = MakeLog();
        log.Upsert("q", null, "Q", null);
        log.RecordItem("q", "user", "remember the wombat-quasar");
        RecordShortTurns(log, "q", 0, 300);
        log.RecordItem("q", "tool", null, toolName: "run", output: Output(4) + "the zebra-nimbus is here\n");
        log.Flush(wait: true);
        using var context = new ToolTestContext();
        // Through the app's log, and straight from the folder (no log handed in).
        foreach (var tool in new[] { new ChatSearchTool(Open(log.StorageDirectory)), new ChatSearchTool(directory: log.StorageDirectory) })
        {
            Assert.Contains("wombat-quasar", (await context.Run(tool, new { query = "wombat-quasar" })).Output);
            Assert.Contains("zebra-nimbus", (await context.Run(tool, new { query = "zebra-nimbus" })).Output);
        }
    }

    // MARK: Launch

    [Fact]
    public void LaunchListsChatsFromTheirSidecarUntilTheFileChanges()
    {
        var log = MakeLog();
        log.Upsert("l", null, "Listed", null);
        log.Flush(wait: true);
        var meta = Path.Combine(log.StorageDirectory, "l.meta");
        Assert.True(File.Exists(meta));
        // The sidecar is what's read: a title changed only there shows.
        File.WriteAllText(meta, File.ReadAllText(meta).Replace("Listed", "Sidecar", StringComparison.Ordinal));
        Assert.Equal("Sidecar", Open(log.StorageDirectory).Session("l")!.Title);
        // The chat file changed since (another build, a crash between the two writes): the file wins.
        File.WriteAllText(Path.Combine(log.StorageDirectory, "l.json"),
            """{"session":{"id":"l","title":"From the file","updatedAt":"2026-01-01T00:00:00Z"},"items":[]}""");
        var reopened = Open(log.StorageDirectory);
        Assert.Equal("From the file", reopened.Session("l")!.Title);
        Assert.Empty(reopened.UnreadableFiles);
        reopened.Flush(wait: true);   // (its sidecar is written again on the writer)
        Assert.Contains("From the file", File.ReadAllText(meta));
        Assert.Equal("From the file", Open(log.StorageDirectory).Session("l")!.Title);
    }

    [Fact]
    public void AFileNamedOtherThanItsChatIsReadAndWrittenWhereItIs()
    {
        var dir = Folder("renamed");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "copy of chat.json"),
            """{"session":{"id":"c1","title":"Renamed by hand","updatedAt":"2026-01-01T00:00:00Z"},"items":[{"seq":0,"kind":"user","text":"hi","isError":false}]}""");
        var log = Open(dir, UntilFlushed);
        Assert.Equal(["hi"], log.LoadItems("c1").Select(r => r.Text));
        log.RecordItem("c1", "assistant", "hello");
        log.Flush(wait: true);
        Assert.Equal(["copy of chat.json", "copy of chat.meta"], Names(dir));
        Assert.Equal(["hi", "hello"], Open(dir).LoadItems("c1").Select(r => r.Text));
    }

    [Fact]
    public void ImportedChatsAreWrittenAndNotKeptInMemory()
    {
        var log = MakeLog();
        var at = DateTimeOffset.Parse("2026-02-01T08:00:00Z");
        log.Import(new LogSession { Id = "imp", Title = "Imported", UpdatedAt = at }, [new LogItemRow("", 0, "user", "hi", null, null, null, false, at)]);
        Assert.Equal(["hi"], log.LoadItems("imp").Select(r => r.Text));
        log.Release("imp");
        log.Flush(wait: true);
        Assert.Null(log.ItemsInMemory("imp"));
        Assert.Equal(["hi"], Open(log.StorageDirectory).LoadItems("imp").Select(r => r.Text));
    }
}
