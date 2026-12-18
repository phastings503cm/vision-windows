namespace Vision.Core.Tests;

/// <summary>A worktree chat's record, its Auto-merge switch and its bucket are stored with the chat, so it reopens as it was —
/// and a file written before any of them existed still loads.</summary>
public sealed class WorktreeLogTests : IDisposable
{
    private readonly TempDirectory _dir = new("vision-log-worktree");

    public void Dispose() => _dir.Dispose();

    private ConversationLog NewLog() => new(_dir.Path);

    private string FileOf(string id) => Path.Combine(_dir.Path, id + ".json");

    [Fact]
    public void AWorktreeIsStoredWithTheChat()
    {
        var log = NewLog();
        log.Upsert("s1", @"C:\code\app-worktrees\fix", "Fix", "workspaceWrite");
        // (Chats are written in the background a moment after they change: what is gathered is written now.)
        log.Flush(wait: true);
        Assert.DoesNotContain("\"worktree\"", File.ReadAllText(FileOf("s1")));

        var created = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        var reference = new WorktreeRef(@"C:\code\app", @"C:\code\app-worktrees\fix", "vision/fix", "main") { CreatedAt = created };
        log.SetWorktree("s1", reference);
        var stored = NewLog().Session("s1")!.Worktree;
        Assert.Equal(reference, stored);
        Assert.Equal(created, stored!.CreatedAt);
        Assert.Null(stored.AutoMerge);
        log.Flush(wait: true);
        var json = File.ReadAllText(FileOf("s1"));
        Assert.Contains("\"repoPath\"", json);
        Assert.Contains("\"baseBranch\"", json);
        Assert.DoesNotContain("autoMerge", json); // off is written as nothing, as on the Mac

        log.SetWorktree("s1", reference with { AutoMerge = true });
        Assert.True(NewLog().Session("s1")!.Worktree!.AutoMerge);

        log.SetWorktree("s1", null);
        Assert.Null(NewLog().Session("s1")!.Worktree);
        log.Flush(wait: true);
        Assert.DoesNotContain("\"worktree\"", File.ReadAllText(FileOf("s1")));
    }

    [Fact]
    public void AnOlderChatWithoutAutoMergeReadsAsOff()
    {
        File.WriteAllText(FileOf("old"),
            """
            {"session":{"id":"old","title":"Old","updatedAt":"2026-01-01T00:00:00Z","cwd":"C:\\w",
             "worktree":{"repoPath":"C:\\r","worktreePath":"C:\\w","branch":"dsh/x","baseBranch":"main","createdAt":"2026-01-01T00:00:00Z"}},
             "items":[]}
            """);
        var log = NewLog();
        var reference = log.Session("old")!.Worktree!;
        Assert.Null(reference.AutoMerge);
        Assert.Equal("dsh/x", reference.Branch);
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), reference.CreatedAt);
        log.SetWorktree("old", reference with { AutoMerge = true });
        Assert.True(NewLog().Session("old")!.Worktree!.AutoMerge);
    }

    [Fact]
    public void AWorktreeThisBuildCantReadLosesOnlyTheWorktree()
    {
        // The Mac's own encoding (createdAt as seconds since 2001) reads; a record missing its branch reads as none.
        File.WriteAllText(FileOf("mac"),
            """{"session":{"id":"mac","title":"Mac","updatedAt":"2026-01-01T00:00:00Z","worktree":{"repoPath":"/r","worktreePath":"/w","branch":"vision/x","baseBranch":"main","createdAt":0}},"items":[]}""");
        File.WriteAllText(FileOf("odd"),
            """{"session":{"id":"odd","title":"Odd","updatedAt":"2026-01-01T00:00:00Z","worktree":{"repoPath":"/r"}},"items":[]}""");
        var log = NewLog();
        Assert.Equal(new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero), log.Session("mac")!.Worktree!.CreatedAt);
        Assert.NotNull(log.Session("odd"));
        Assert.Null(log.Session("odd")!.Worktree);
    }

    [Fact]
    public void TheBucketIsKept()
    {
        var log = NewLog();
        log.Upsert("s1", @"C:\code\app", "Code", null);
        Assert.Null(NewLog().Session("s1")!.Bucket); // an older chat: the app decides by its folder
        log.SetBucket("s1", ConversationLog.CodeBucket);
        Assert.Equal("code", NewLog().Session("s1")!.Bucket);
        log.SetBucket("s1", ConversationLog.ChatBucket);
        Assert.Equal("chat", NewLog().Session("s1")!.Bucket);
    }

    [Fact]
    public void MovingAChatToItsWorktreeIsNotActivity()
    {
        var log = NewLog();
        log.Upsert("s1", @"C:\code\app", "Code", null);
        var updated = log.Session("s1")!.UpdatedAt;
        log.SetCwd("s1", @"C:\code\app-worktrees\fix");
        Assert.Equal(@"C:\code\app-worktrees\fix", NewLog().Session("s1")!.Cwd);
        Assert.Equal(updated, log.Session("s1")!.UpdatedAt);
    }
}
