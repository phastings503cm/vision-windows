namespace Vision.Core.Tests;

/// <summary>Unsent drafts kept on disk (Vision for macOS saveDraft / savedDraft): exactly as typed, deleted when empty, read
/// back before the write lands, the newest save winning, and the writer drained at quit.</summary>
public sealed class DraftStoreTests : IDisposable
{
    private readonly TempDirectory _dir = new("vision-drafts");

    public void Dispose() => _dir.Dispose();

    private DraftStore Store() => new(Path.Combine(_dir.Path, DraftStore.FolderName));

    [Fact]
    public void ADraftComesBackExactly()
    {
        var store = Store();
        const string text = "Half a thought\r\nwith a second line  \n";
        store.Save("chat-1", text);
        Assert.True(store.Flush());
        Assert.Equal(text, File.ReadAllText(store.PathFor("chat-1")));
        // A store made afresh (the next launch) reads the file.
        Assert.Equal(text, Store().Load("chat-1"));
        Assert.Equal("", Store().Load("another chat"));
    }

    [Fact]
    public void AnEmptyDraftDeletesTheFile()
    {
        var store = Store();
        store.Save("chat-1", "something");
        store.Flush();
        Assert.True(File.Exists(store.PathFor("chat-1")));
        store.Clear("chat-1");
        store.Flush();
        Assert.False(File.Exists(store.PathFor("chat-1")));
        Assert.Equal("", store.Load("chat-1"));
    }

    [Fact]
    public void LoadReturnsTextNotYetWritten()
    {
        var store = Store();
        using var hold = new ManualResetEventSlim();
        store.BeforeWriteForTesting = _ => hold.Wait(TimeSpan.FromSeconds(5));
        store.Save("chat-1", "typed just now");
        Assert.False(File.Exists(store.PathFor("chat-1")));
        Assert.Equal("typed just now", store.Load("chat-1"));
        hold.Set();
        Assert.True(store.Flush());
        Assert.Equal("typed just now", store.Load("chat-1"));
    }

    [Fact]
    public void TheNewestSaveWinsAndNeverReadsBackAnOlderOne()
    {
        var store = Store();
        using var hold = new ManualResetEventSlim();
        store.BeforeWriteForTesting = _ => hold.Wait(TimeSpan.FromSeconds(5));
        store.Save("chat-1", "a");
        store.Save("chat-1", "b");
        store.Save("chat-1", "a");
        Assert.Equal("a", store.Load("chat-1"));
        hold.Set();
        Assert.True(store.Flush());
        Assert.Equal("a", store.Load("chat-1"));
        Assert.Equal("a", File.ReadAllText(store.PathFor("chat-1")));
    }

    [Fact]
    public void TheLastOfManySavesWins()
    {
        var store = Store();
        for (var i = 0; i < 200; i++) store.Save("chat-1", $"draft {i}");
        Assert.True(store.Flush(TimeSpan.FromSeconds(10)));
        Assert.Equal("draft 199", File.ReadAllText(store.PathFor("chat-1")));
        Assert.Equal("draft 199", Store().Load("chat-1"));
    }

    [Fact]
    public void ADeletedChatLosesItsDraft()
    {
        var store = Store();
        store.Save("chat-1", "keep me");
        store.Save("chat-2", "and me");
        store.Clear("chat-1");
        store.Flush();
        Assert.False(File.Exists(store.PathFor("chat-1")));
        Assert.Equal("and me", Store().Load("chat-2"));
    }

    [Fact]
    public void PreloadedDraftsAnswerFromMemoryAndStayCurrent()
    {
        var first = Store();
        first.Save("chat-1", "from last time");
        first.Flush();
        // A steering copy in the same folder is not a draft.
        File.WriteAllText(Path.Combine(first.Folder, "chat-1.steer.txt"), "not a draft");
        var store = Store();
        store.Preload();
        Assert.True(store.Flush());
        File.Delete(store.PathFor("chat-1"));
        Assert.Equal("from last time", store.Load("chat-1"));
        Assert.Equal("", store.Load("chat-1.steer"));
        store.Save("chat-1", "newer");
        store.Flush();
        Assert.Equal("newer", store.Load("chat-1"));
        store.Clear("chat-1");
        store.Flush();
        Assert.Equal("", store.Load("chat-1"));
    }

    [Fact]
    public void AChatIdThatIsNoFileNameReadsBackAfterAPreload()
    {
        // An imported chat's id may hold characters a file name can't: its file is named for it, and it still reads back.
        const string id = "imported:chat/1";
        var first = Store();
        first.Save(id, "from an imported chat");
        first.Flush();
        Assert.True(File.Exists(Path.Combine(first.Folder, "imported_chat_1.txt")));
        var store = Store();
        store.Preload();
        Assert.True(store.Flush());
        Assert.Equal("from an imported chat", store.Load(id));
        store.Save(id, "edited");
        store.Flush();
        Assert.Equal("edited", store.Load(id));
        store.Clear(id);
        store.Flush();
        Assert.Equal("", store.Load(id));
    }

    [Fact]
    public void AFailedWriteIsReportedAndKeptInMemory()
    {
        // The folder's name is taken by a file: nothing can be written in it.
        var blocked = Path.Combine(_dir.Path, "blocked");
        File.WriteAllText(blocked, "a file, not a folder");
        var store = new DraftStore(blocked);
        var failures = new List<string>();
        store.SaveFailed += failures.Add;
        store.Save("chat-1", "not lost");
        store.Flush();
        Assert.Single(failures);
        Assert.Equal("not lost", store.Load("chat-1"));
    }

    [Fact]
    public void OtherWritesInTheFolderGoInOrderWithTheDrafts()
    {
        var store = Store();
        var order = new List<string>();
        store.Save("chat-1", "draft");
        store.Enqueue(() => order.Add(File.Exists(store.PathFor("chat-1")) ? "after the draft" : "before the draft"));
        store.Enqueue(() => throw new IOException("a steering copy that couldn't be written"));
        store.Enqueue(() => order.Add("still writing"));
        Assert.True(store.Flush());
        Assert.Equal(["after the draft", "still writing"], order);
        Assert.Equal("chat-1.txt", DraftStore.FileName("chat-1"));
        Assert.Equal("a_b.txt", DraftStore.FileName("a/b"));
    }
}
