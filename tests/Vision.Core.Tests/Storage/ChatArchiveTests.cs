namespace Vision.Core.Tests;

/// <summary>The chat archive: a chat moves out of the log with a readable copy, comes back whole, is found by its words, and
/// goes for good on Delete Forever (Vision for macOS's ChatArchiveTests).</summary>
public sealed class ChatArchiveTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-archive");
    private readonly ConversationLog _log;
    private readonly ChatArchive _archive;

    public ChatArchiveTests()
    {
        _log = new ConversationLog(Path.Combine(_root.Path, "conversations"));
        _archive = new ChatArchive(Path.Combine(_root.Path, "archive"));
    }

    public void Dispose()
    {
        // Let a readable copy still being written land first.
        _archive.PendingWrite.Wait(TimeSpan.FromSeconds(5));
        _root.Dispose();
    }

    private void Seed(string id, string title = "Fix login", string text = "the zebra word")
    {
        _log.Upsert(id, Path.Combine(_root.Path, "code", "app"), title, null);
        _log.RecordItem(id, "user", text);
        _log.RecordItem(id, "tool", "ok", toolName: "read_file", argSummary: "a.txt", output: "contents");
    }

    private string Archived(string name) => Path.Combine(_archive.Directory, name);

    [Fact]
    public async Task ArchivingMovesTheChatAndKeepsAReadableCopy()
    {
        Seed("c1");
        var row = _archive.Archive("c1", _log, "Merged");
        await _archive.PendingWrite;
        Assert.NotNull(row);
        Assert.Null(_log.Session("c1"));
        Assert.False(File.Exists(Path.Combine(_log.StorageDirectory, "c1.json")));
        Assert.Equal(["Fix login"], _archive.Chats.Select(c => c.Title));
        Assert.Equal("Merged", _archive.Chats[0].Reason);
        Assert.Equal("app", _archive.Chats[0].Project);
        var markdown = File.ReadAllText(Archived("c1.md"));
        Assert.Contains("the zebra word", markdown);
        Assert.Contains("read_file", markdown);
        // The archived file says when and why.
        var stored = ConversationLog.ReadFile(Archived("c1.json"))!.Value.Session;
        Assert.Equal("Merged", stored.ArchiveReason);
        Assert.NotNull(stored.ArchivedAt);
    }

    [Fact]
    public void AMissingKeyInAnOldChatFileStillLoads()
    {
        var file = Path.Combine(_log.StorageDirectory, "old.json");
        File.WriteAllText(file, """{"session":{"id":"old","title":"Old","updatedAt":"2026-01-01T00:00:00Z"},"items":[]}""");
        Assert.Equal("Old", _log.Adopt(file)?.Title);
        Assert.Null(_log.Session("old")!.ArchivedAt);
    }

    [Fact]
    public void AChatWhoseFileCouldNotBeMovedStaysInTheLog()
    {
        Seed("c11");
        // Something in the archive folder's place: the move fails.
        Directory.Delete(_archive.Directory, recursive: true);
        File.WriteAllText(_archive.Directory, "in the way");
        Assert.Null(_archive.Archive("c11", _log, "x"));
        Assert.Empty(_archive.Chats);
        var row = _log.Session("c11");
        Assert.NotNull(row);
        Assert.Null(row!.ArchivedAt); // the archive's stamp is taken off again
        Assert.Equal("the zebra word", _log.LoadItems("c11")[0].Text);
        Assert.True(File.Exists(Path.Combine(_log.StorageDirectory, "c11.json")));
        File.Delete(_archive.Directory);
    }

    [Fact]
    public void RestoreBringsItBackWithItsTimeline()
    {
        Seed("c2");
        _archive.Archive("c2", _log, "x");
        var row = _archive.Restore("c2", _log);
        Assert.NotNull(row);
        Assert.Null(row!.ArchivedAt);
        Assert.Null(row.ArchiveReason);
        Assert.Empty(_archive.Chats);
        Assert.Equal("the zebra word", _log.LoadItems("c2")[0].Text);
        Assert.Equal("contents", _log.LoadItems("c2")[^1].Output); // nothing in the row was lost
        Assert.False(File.Exists(Archived("c2.json")));
        Assert.False(File.Exists(Archived("c2.md")));
        // And it stays back: a new log over the folder reads it.
        Assert.NotNull(new ConversationLog(_log.StorageDirectory).Session("c2"));
    }

    [Fact]
    public void RestoringAFinishedWorktreeChatPointsAtItsProject()
    {
        Seed("c3");
        var repo = Path.Combine(_root.Path, "code", "app");
        var gone = Path.Combine(_root.Path, "nowhere", "gone");
        _log.SetWorktree("c3", new WorktreeRef(repo, gone, "dsh/x", "main"));
        _log.SetCwd("c3", gone);
        _archive.Archive("c3", _log, "x");
        Assert.Equal("app", _archive.Chats[0].Project); // filed under the repository, not the worktree
        Assert.Equal("dsh/x", _archive.Chats[0].Branch);
        var row = _archive.Restore("c3", _log)!;
        Assert.Equal(repo, row.Cwd);
        Assert.Null(row.Worktree);
    }

    [Fact]
    public void RestoringAWorktreeChatWhoseWorktreeIsStillThereKeepsIt()
    {
        Seed("c3b");
        var repo = Path.Combine(_root.Path, "code", "app");
        var tree = Path.Combine(_root.Path, "code", "app-worktrees", "fix");
        Directory.CreateDirectory(tree);
        _log.SetWorktree("c3b", new WorktreeRef(repo, tree, "vision/fix", "main"));
        _log.SetCwd("c3b", tree);
        _archive.Archive("c3b", _log, "x");
        var row = _archive.Restore("c3b", _log)!;
        Assert.Equal(tree, row.Cwd);
        Assert.Equal("vision/fix", row.Worktree?.Branch);
    }

    [Fact]
    public async Task SearchReadsTitlesAndMessages()
    {
        Seed("c4", title: "Fix login", text: "the zebra word");
        Seed("c5", title: "Other", text: "nothing here");
        _archive.Archive("c4", _log, "x");
        _archive.Archive("c5", _log, "x");
        await _archive.PendingWrite;
        var chats = _archive.Chats;
        Assert.Equal(["c4"], ChatArchive.Search("zebra", chats).Select(c => c.Id));
        Assert.Equal(["c5"], ChatArchive.Search("other", chats).Select(c => c.Id));
        Assert.Equal(["c4"], ChatArchive.Search("contents ZEBRA", chats).Select(c => c.Id)); // tool output too, every word
        Assert.Empty(ChatArchive.Search("absent", chats));
        Assert.Equal(2, ChatArchive.Search("", chats).Count);
    }

    [Fact]
    public void ArchiveSearchUsesItsCacheAndStopsWhenCancelled()
    {
        Seed("c8", title: "Cached", text: "a giraffe");
        var row = _archive.Archive("c8", _log, "x")!;
        Assert.False(ChatArchive.IsCached(row.File));
        Assert.Equal(["c8"], ChatArchive.Search("giraffe", _archive.Chats).Select(c => c.Id));
        Assert.True(ChatArchive.IsCached(row.File));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Empty(ChatArchive.Search("giraffe", _archive.Chats, cancelled.Token));
        // Restored: its old text is forgotten.
        _archive.Restore("c8", _log);
        Assert.False(ChatArchive.IsCached(row.File));
    }

    [Fact]
    public void DeleteForever()
    {
        Seed("c6");
        _archive.Archive("c6", _log, "x");
        _archive.DeleteForever("c6");
        Assert.Empty(_archive.Chats);
        Assert.False(File.Exists(Archived("c6.json")));
        Assert.False(File.Exists(Archived("c6.md")));
    }

    [Fact]
    public async Task ArchiveThenDeleteForeverAtOnceLeavesNothing()
    {
        Seed("c9");
        _archive.Archive("c9", _log, "x");
        _archive.DeleteForever("c9");
        await _archive.PendingWrite;
        Assert.Empty(Directory.GetFiles(_archive.Directory));
    }

    [Fact]
    public async Task TheIndexIsReadBackAtLaunchWithWhenEachChatStarted()
    {
        Seed("c7", title: "Kept");
        _archive.Archive("c7", _log, "Archived from the sidebar");
        await _archive.PendingWrite;
        var again = new ChatArchive(_archive.Directory);
        Assert.Empty(again.Chats);
        await again.LoadAsync();
        var chat = Assert.Single(again.Chats);
        Assert.Equal("Kept", chat.Title);
        Assert.Equal("Archived from the sidebar", chat.Reason);
        Assert.NotNull(chat.StartedAt);
        Assert.Contains("the zebra word", ChatArchive.Transcript(chat));
    }

    [Fact]
    public async Task AnArchivedFileWithoutAStartTimeTakesItsFirstRowsTime()
    {
        var first = new DateTimeOffset(2026, 12, 15, 14, 41, 0, TimeSpan.Zero);
        File.WriteAllText(Archived("old.json"),
            """{"session":{"id":"old","title":"Old","updatedAt":"2026-12-16T00:00:00Z","archivedAt":"2026-12-16T10:00:00Z"},"items":[{"seq":0,"kind":"user","text":"hi","isError":false,"at":"2026-12-15T14:41:00Z"}]}""");
        File.WriteAllText(Archived("notachat.json"), "{ not json");
        await _archive.LoadAsync();
        var chat = Assert.Single(_archive.Chats);
        Assert.Equal(first, chat.StartedAt);
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero), chat.ArchivedAt);
    }

    [Fact]
    public async Task AScanThatFinishesAfterAnArchiveDoesNotLoseIt()
    {
        Seed("c10");
        var scan = _archive.LoadAsync();
        _archive.Archive("c10", _log, "x");
        await scan;
        Assert.Contains(_archive.Chats, c => c.Id == "c10");
    }
}
