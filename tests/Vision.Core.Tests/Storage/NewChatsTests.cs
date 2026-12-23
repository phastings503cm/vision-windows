namespace Vision.Core.Tests;

/// <summary>Vision for macOS 0.26 (NewChatTests, GitWorktreesTests, PromptRecallTests): the parts of "new chats nobody used go"
/// and "the prompt box keeps unsent text per chat, and per mode and project for new ones" that need no app — whose box a new chat
/// shares, joining boxes, what counts as a title nobody chose, a chat's own folder, a timeline on disk, and a worktree's
/// repository from its path.</summary>
public sealed class NewChatsTests : IDisposable
{
    private readonly TempDirectory _dir = new("vision-new-chats");

    public void Dispose() => _dir.Dispose();

    private string Folder(string relative)
    {
        var path = _dir[relative];
        Directory.CreateDirectory(path);
        return path;
    }

    // MARK: The box new chats share

    [Fact]
    public void TheBoxOfNewChatsIsPerModeAndProject()
    {
        var app = Path.Combine(_dir.Path, "a", "app");
        var a = NewChatBox.Key(isAgent: false, inCode: true, project: app);
        Assert.Equal(a, NewChatBox.Key(isAgent: false, inCode: true, project: app + Path.DirectorySeparatorChar));
        Assert.Equal(a, NewChatBox.Key(isAgent: false, inCode: true, project: app.ToUpperInvariant()));
        Assert.NotEqual(a, NewChatBox.Key(isAgent: false, inCode: false, project: app));
        Assert.NotEqual(a, NewChatBox.Key(isAgent: false, inCode: true, project: Path.Combine(_dir.Path, "b", "app"))); // same name, other place
        Assert.NotEqual(a, NewChatBox.Key(isAgent: false, inCode: true, project: null));
        Assert.Equal(NewChatBox.Key(isAgent: false, inCode: false, project: null), NewChatBox.Key(isAgent: false, inCode: false, project: ""));
        Assert.Equal(NewChatBox.Key(isAgent: true, inCode: false, project: app), NewChatBox.Key(isAgent: true, inCode: true, project: null)); // agent threads share one
        Assert.DoesNotContain('/', a); // it names a file
        Assert.DoesNotContain('\\', a);
        Assert.DoesNotContain('.', a); // and isn't one of the drafts folder's other files
        Assert.True(NewChatBox.IsKey(a));
        Assert.True(NewChatBox.IsKey(NewChatBox.Beside(a)));
        Assert.False(NewChatBox.IsKey(Guid.NewGuid().ToString()));
        Assert.Equal(DraftStore.FileName(a), a + ".txt"); // kept as it is
    }

    /// <summary>The worktree is removed when its chat is finished: what was typed in a new chat there waits in the repository.</summary>
    [Fact]
    public void AWorktreesNewChatsShareTheRepositorysBox()
    {
        var repo = Folder("app");
        var worktree = Folder(Path.Combine("app-worktrees", "fix-login"));
        string Key(string project) => NewChatBox.Key(isAgent: false, inCode: false, project: project);
        Assert.Equal(Key(worktree), Key(repo));
        Directory.Delete(worktree);
        Assert.Equal(Key(worktree), Key(repo)); // also at the launch after it went
        Assert.NotEqual(Key(Folder(Path.Combine("lone-worktrees", "x"))), Key(_dir["lone"])); // no repository there: a folder like any other
    }

    [Fact]
    public void TheRepositoryOfAWorktreeIsKnownByItsPath()
    {
        var code = Path.Combine(_dir.Path, "code");
        Assert.Equal(Path.Combine(code, "app"), GitWorktrees.RepositoryOfWorktree(Path.Combine(code, "app-worktrees", "x")));
        Assert.Equal(Path.Combine(code, "app"), GitWorktrees.RepositoryOfWorktree(Path.Combine(code, "app-worktrees", "x") + Path.DirectorySeparatorChar));
        // By name alone: neither folder has to be there, and it is the way back from Container.
        var repo = Path.Combine(code, "app");
        Assert.Equal(repo, GitWorktrees.RepositoryOfWorktree(Path.Combine(GitWorktrees.Container(repo), "fix-login")));
        Assert.Null(GitWorktrees.RepositoryOfWorktree(repo));
        Assert.Null(GitWorktrees.RepositoryOfWorktree(Path.Combine(code, "-worktrees", "x")));
    }

    [Fact]
    public void JoiningBoxesKeepsEveryWordAndCardOnce()
    {
        Assert.True(PromptBox.Joined([]).IsEmpty);
        Assert.Equal("as typed \n", PromptBox.Joined([new PromptBox { Text = "as typed \n" }, PromptBox.Empty]).Text);
        var picture = new MessageAttachment(AttachmentKind.Image, "a.png", [1]);
        var same = new MessageAttachment(AttachmentKind.Image, "a.png", [1]);
        var a = new LinkedPath(@"C:\a\");
        var both = PromptBox.Joined([
            new PromptBox { Text = "new", Attachments = [picture], Links = [a] },
            new PromptBox { Text = "old\n" },
            new PromptBox { Text = " new", Attachments = [same], Links = [new LinkedPath(@"c:\A"), new LinkedPath(@"C:\b\"), new LinkedPath(@"C:\c.txt")] },
        ]);
        Assert.Equal("new\n\nold", both.Text);
        Assert.Equal([picture], both.Attachments);
        Assert.Equal([@"C:\a\", @"C:\b\", @"C:\c.txt"], both.Links.Select(l => l.Path));
    }

    // MARK: What counts as used

    [Fact]
    public void ATitleIsAPlaceholderOnlyWhenNobodyChoseIt()
    {
        Assert.True(NewChats.IsPlaceholderTitle("New chat", TitleSource.Auto, isAgent: false));
        Assert.True(NewChats.IsPlaceholderTitle("New chat", null, isAgent: false)); // from before it was kept
        Assert.True(NewChats.IsPlaceholderTitle("Agent", TitleSource.Auto, isAgent: true));
        Assert.False(NewChats.IsPlaceholderTitle("Agent", TitleSource.Auto, isAgent: false));
        Assert.False(NewChats.IsPlaceholderTitle("New chat", TitleSource.User, isAgent: false));
        Assert.False(NewChats.IsPlaceholderTitle("New chat", TitleSource.Fixed, isAgent: false));
        Assert.False(NewChats.IsPlaceholderTitle("Fix the login", TitleSource.Auto, isAgent: false));
        Assert.False(NewChats.IsPlaceholderTitle("🚀 Ship", null, isAgent: false));
    }

    [Fact]
    public void AChatsOwnFolderHoldsFilesWhenTheUserPutOneThere()
    {
        var folder = _dir["scratch"];
        Assert.False(NewChats.HoldsFiles(folder)); // not made yet
        Directory.CreateDirectory(folder);
        Assert.False(NewChats.HoldsFiles(folder));
        File.WriteAllText(Path.Combine(folder, "desktop.ini"), "");
        Assert.False(NewChats.HoldsFiles(folder)); // Explorer's own
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "mine");
        Assert.True(NewChats.HoldsFiles(folder));
        File.Delete(Path.Combine(folder, "notes.txt"));
        Directory.CreateDirectory(Path.Combine(folder, "sub"));
        Assert.True(NewChats.HoldsFiles(folder)); // a folder too
    }

    [Fact]
    public void AFileThatCantBeReadCountsAsHistory()
    {
        var file = _dir["chat.json"];
        Assert.Equal(StoredRows.Empty, ConversationLog.StoredRowsAt(file)); // never written
        File.WriteAllText(file, "not a chat");
        Assert.Equal(StoredRows.Unknown, ConversationLog.StoredRowsAt(file));
        File.WriteAllBytes(file, Enumerable.Repeat((byte)0x20, 100_000).ToArray());
        Assert.Equal(StoredRows.Present, ConversationLog.StoredRowsAt(file)); // too big to be empty: not read to find out

        var other = _dir["other.json"];
        Directory.CreateDirectory(ChatBlobs.Directory(other));
        Assert.Equal(StoredRows.Present, ConversationLog.StoredRowsAt(other)); // output kept beside it

        var log = new ConversationLog(_dir["log"]);
        Assert.Equal(StoredRows.Unknown, log.StoredRows("nobody"));
    }

    /// <summary>A file damaged after the launch listed its chat reads as nothing: the chat isn't taken for a new one nobody used, also
    /// once the damaged file has been set aside and an empty one written in its place.</summary>
    [Fact]
    public void AChatWhoseFileCouldntBeReadStaysUnknown()
    {
        var folder = _dir["log"];
        var log = new ConversationLog(folder) { WriteDelay = TimeSpan.Zero };
        log.Upsert("chat", null, "New chat", null);
        log.RecordItem("chat", "user", "a year of work");
        log.Flush(wait: true);

        var next = new ConversationLog(folder) { WriteDelay = TimeSpan.Zero };
        File.WriteAllText(next.StoredPath("chat"), "{ not a chat");
        Assert.Empty(next.LoadItems("chat"));
        Assert.Equal(StoredRows.Unknown, next.StoredRows("chat"));
        next.SetTitleSource("chat", "user"); // its details change, so it is written: the damaged file goes aside first
        next.Flush(wait: true);
        Assert.Equal(StoredRows.Unknown, next.StoredRows("chat"));
    }

    [Fact]
    public void AStoredTimelineIsAskedWithoutLoadingIt()
    {
        var folder = _dir["log"];
        var log = new ConversationLog(folder) { WriteDelay = TimeSpan.Zero };
        log.Upsert("empty", null, "New chat", null);
        log.Upsert("used", null, "New chat", null);
        log.RecordItem("used", "user", "hello");
        log.Upsert("agent", null, "Agent", null);
        log.RecordItem("agent", "notice", "Agent mode: welcome");
        Assert.Equal(StoredRows.Empty, log.StoredRows("empty"));
        Assert.Equal(StoredRows.Present, log.StoredRows("used"));
        static bool Intro(string kind, string? text) => kind == "notice" && text == "Agent mode: welcome";
        Assert.Equal(StoredRows.Present, log.StoredRows("agent"));
        Assert.Equal(StoredRows.Empty, log.StoredRows("agent", Intro)); // the harness's own words aren't something done in it
        log.Flush(wait: true);

        // The next launch reads the files.
        var next = new ConversationLog(folder);
        Assert.Equal(StoredRows.Empty, next.StoredRows("empty"));
        Assert.Equal(StoredRows.Present, next.StoredRows("used"));
        Assert.Equal(StoredRows.Empty, next.StoredRows("agent", Intro));
        Assert.Equal(StoredRows.Empty, ConversationLog.StoredRowsAt(next.StoredPath("empty")));
        Assert.Equal(StoredRows.Present, ConversationLog.StoredRowsAt(next.StoredPath("used")));
    }

    [Fact]
    public void ADraftSaysWhenItLastChanged()
    {
        var drafts = new DraftStore(_dir["drafts"]);
        Assert.Equal(DateTime.MinValue, drafts.LastChanged("chat"));
        drafts.Save("chat", "typed");
        Assert.True(drafts.Flush());
        var written = drafts.LastChanged("chat");
        Assert.True(written > DateTime.UtcNow.AddMinutes(-5));
        File.SetLastWriteTimeUtc(drafts.PathFor("chat"), DateTime.UtcNow.AddHours(-2));
        Assert.True(drafts.LastChanged("chat") < DateTime.UtcNow.AddHours(-1));
    }

    [Fact]
    public void PicturesAChatKeptGoAlongWithItsText()
    {
        var chat = _dir["attachments/chat-1"];
        var box = _dir["attachments/newchats-chat-none"];
        var picture = Path.Combine(chat, "images", "abc", "shot.png");
        Directory.CreateDirectory(Path.GetDirectoryName(picture)!);
        File.WriteAllBytes(picture, [1, 2, 3]);
        var file = Path.Combine(chat, "files", "def", "spec.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "spec");
        var elsewhere = _dir.Write("desktop/other.png", "x");
        var text = $"like this\n\n{PromptPaths.ImagePrefix}{picture}\n{PromptPaths.Mention(file)}\n{PromptPaths.ImagePrefix}{elsewhere}";

        var moved = NewChats.MoveKeptFiles(text, chat, box);

        var newPicture = Path.Combine(box, "images", "abc", "shot.png");
        var newFile = Path.Combine(box, "files", "def", "spec.md");
        Assert.Equal($"like this\n\n{PromptPaths.ImagePrefix}{newPicture}\n{PromptPaths.Mention(newFile)}\n{PromptPaths.ImagePrefix}{elsewhere}", moved);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(newPicture));
        Assert.Equal("spec", File.ReadAllText(newFile));
        Assert.Equal("plain words", NewChats.MoveKeptFiles("plain words", chat, box));
    }
}
