namespace Vision.Core.Tests;

/// <summary>Vision for macOS 0.23's chat-log health: a chat file that can't be read is skipped, left as it is, and named (so the
/// app can say which chats aren't in the sidebar); a chat that was deleted keeps nothing, even when a turn that ends after the
/// delete records a row for it (ConversationLogDiskTests.testARowRecordedAfterDeleteKeepsNothing).</summary>
public sealed class ConversationLogHealthTests : IDisposable
{
    private readonly TempDirectory _dir = new("vision-log-health");

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void CorruptFilesAreSkippedLeftAsTheyAreAndNamed()
    {
        var log = new ConversationLog(_dir.Path);
        log.Upsert("good", null, "fine", null);
        log.RecordItem("good", "user", "hello");
        File.WriteAllText(_dir["bad.json"], "{ this is not json");
        File.WriteAllText(_dir["empty.json"], "{}");
        File.WriteAllText(_dir["notes.txt"], "ignored");

        var reloaded = new ConversationLog(_dir.Path);
        Assert.Equal("good", Assert.Single(reloaded.List()).Id);
        Assert.Equal(["bad.json", "empty.json"], reloaded.UnreadableFiles.Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.All(reloaded.UnreadableFiles, f => Assert.Equal(_dir.Path, Path.GetDirectoryName(f)));
        Assert.Equal("{ this is not json", File.ReadAllText(_dir["bad.json"])); // untouched
        Assert.Empty(log.UnreadableFiles);
    }

    [Fact]
    public void ARowRecordedAfterDeleteKeepsNothing()
    {
        var log = new ConversationLog(_dir.Path);
        log.Upsert("gone", null, "Deleted mid-turn", null);
        log.RecordItem("gone", "user", "do the thing");
        log.Delete("gone");
        Assert.True(log.WasDeleted("gone"));

        // What a turn that ends after the delete still records:
        log.RecordItem("gone", "assistant", "done");
        log.Resync("gone", [new LogItemRow("gone", 0, "user", "do the thing", null, null, null, false, DateTimeOffset.Now)]);
        log.SetAttachments("gone", [new AttachmentBadge { Name = "a.txt", Label = "a.txt" }]);
        Assert.Empty(log.LoadItems("gone"));
        Assert.False(File.Exists(_dir["gone.json"]));
        Assert.False(log.Contains("gone"));

        // A chat stored again under the same id (an undo, a restore) is a chat again.
        log.Upsert("gone", null, "Back", null);
        Assert.False(log.WasDeleted("gone"));
        log.RecordItem("gone", "user", "hello again");
        Assert.Single(log.LoadItems("gone"));
    }

    [Fact]
    public void ARowForAChatNotStoredYetIsStillKept()
    {
        // Only a deleted chat keeps nothing: rows that arrive before their chat's row still wait for it.
        var log = new ConversationLog(_dir.Path);
        log.RecordItem("early", "user", "no session row yet");
        Assert.Single(log.LoadItems("early"));
    }
}
