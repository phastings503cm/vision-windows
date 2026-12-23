namespace Vision.Core.Tests;

/// <summary>Vision for macOS 0.26 (NewChatTests, "What was typed" and "Text from before this version"): each chat keeps its own
/// unsent text; a new chat nobody used keeps it in the box the new chats of its mode and project share, so it waits in the next
/// new chat there — after a relaunch too, never in another project or mode — and the first thing done in the chat makes it the
/// chat's. A small stand-in for the app chooses, selects and lets chats go the way AgentHost does; the composer does with the box
/// what ChatView does, in the order it does it.</summary>
public sealed class PromptBoxStoreTests : IDisposable
{
    private readonly TempDirectory _dir = new("vision-prompt-boxes");
    private App _app;

    public PromptBoxStoreTests() => _app = new App(_dir.Path);

    public void Dispose()
    {
        _app.Drafts.Flush();
        _dir.Dispose();
    }

    /// <summary>The chats as the host knows them: each new one nobody used has its shared box's key; a used one has none.</summary>
    private sealed class App : IPromptBoxChats
    {
        public readonly string Root;
        public readonly DraftStore Drafts;
        public readonly PromptBoxStore Boxes;
        public readonly Composer Composer;
        /// <summary>Chat id → the key it shares while nobody used it (null once used).</summary>
        public readonly Dictionary<string, string?> Chats = new(StringComparer.Ordinal);
        /// <summary>Mode and project of each chat, for New Chat.</summary>
        public readonly Dictionary<string, (bool Code, string? Project)> Places = new(StringComparer.Ordinal);
        /// <summary>Files being kept, to land when the test lets them (the UI thread's next turn).</summary>
        public readonly List<Action> Landing = [];
        public string? Selected;

        public App(string root)
        {
            Root = root;
            Drafts = new DraftStore(Path.Combine(root, DraftStore.FolderName));
            Drafts.Preload();
            Drafts.Flush();
            Boxes = new PromptBoxStore(Drafts, this);
            Composer = new Composer(this);
        }

        public bool Exists(string chatId) => Chats.ContainsKey(chatId);
        public string? NewChatKey(string chatId) => Chats.GetValueOrDefault(chatId);
        public string FilesFolder(string key) => Path.Combine(Root, "attachments", key);

        public void KeepFiles(string key, IReadOnlyList<MessageAttachment> attachments, Action<IReadOnlyList<string?>> done)
        {
            var store = new AttachmentStore(FilesFolder(key));
            var paths = attachments.Select(a => a.Kind == AttachmentKind.Image
                ? store.ImagePathUnchecked(store.SaveImage(a))
                : store.KeptPathUnchecked(store.SaveFile(a))).ToList();
            Landing.Add(() => done(paths));
        }

        public void Land()
        {
            var landing = Landing.ToList();
            Landing.Clear();
            foreach (var land in landing) land();
        }

        /// <summary>A chat made in the background (or left by an earlier run), not selected.</summary>
        public string Chat(string? project = null, bool code = false, bool used = false)
        {
            var id = Guid.NewGuid().ToString();
            Chats[id] = used ? null : NewChatBox.Key(isAgent: false, code, project);
            Places[id] = (code, project);
            return id;
        }

        public void Use(string chatId) => Chats[chatId] = null;

        /// <summary>Another chat on screen: the one left goes when nobody used it (before the composer moves on, as the host's
        /// selection does it), then the composer follows.</summary>
        public void GoTo(string? chatId)
        {
            var left = Selected;
            Selected = chatId;
            if (left is not null && left != chatId && Chats.GetValueOrDefault(left) is { } key)
            {
                Boxes.TakeIn([(left, key)], Selected);
                Chats.Remove(left);
                Boxes.ChatDeleted(left);
            }
            Composer.Follow(chatId);
        }

        /// <summary>New Chat: the one on screen when it is a new one here already, otherwise a fresh one.</summary>
        public string NewChat(string? project = null, bool code = false, bool emptyBox = false)
        {
            if (!emptyBox && Selected is { } open && Chats.GetValueOrDefault(open) is not null && Places[open] == (code, project)) return open;
            var id = Chat(project, code);
            if (emptyBox) Boxes.StartEmpty(id);
            GoTo(id);
            return id;
        }

        /// <summary>At launch: the leftover new chats go, all but the one on screen.</summary>
        public void RemoveLeftovers()
        {
            // The chat on screen opens its box first, if its composer hasn't come up yet: then what these held is set beside it.
            if (Selected is { } open && Exists(open)) Boxes.KeyFor(open);
            var going = Chats.Where(c => c.Key != Selected && c.Value is not null).Select(c => (c.Key, c.Value!)).ToList();
            Boxes.TakeIn(going, Selected);
            foreach (var (id, _) in going)
            {
                Chats.Remove(id);
                Boxes.ChatDeleted(id);
            }
        }

        public void Delete(string chatId)
        {
            Boxes.ChatDeleted(chatId);
            Chats.Remove(chatId);
            if (Selected == chatId) Selected = null;
        }
    }

    /// <summary>Does with the box what the composer on screen does.</summary>
    private sealed class Composer(App app)
    {
        public string? Owner;
        public PromptBox Shown = PromptBox.Empty;

        public void Follow(string? chatId)
        {
            Close();
            if (chatId is null) return;
            Shown = app.Boxes.Open(chatId);
            Owner = chatId;
        }

        public void Type(string text)
        {
            Shown = Shown with { Text = text };
            Keep();
        }

        public void Keep() => app.Boxes.Keep(Shown, Owner ?? throw new InvalidOperationException("no chat on screen"));

        public void Send()
        {
            app.Use(Owner!);
            Empty();
        }

        public void Empty()
        {
            Shown = PromptBox.Empty;
            app.Boxes.Clear(Owner!);
            // The field is empty now, which is kept like any change.
            Keep();
        }

        public void Close()
        {
            if (Owner is null) return;
            app.Boxes.Keep(Shown, Owner);
            app.Boxes.Close(Owner);
            Owner = null;
        }
    }

    private Composer Box => _app.Composer;

    /// <summary>Quit and open the app again: every box saved, a fresh store over the same folder, the same chats.</summary>
    private void Relaunch()
    {
        _app.Boxes.SaveAll();
        Assert.True(_app.Drafts.Flush());
        var chats = _app.Chats;
        var places = _app.Places;
        _app = new App(_dir.Path);
        foreach (var (id, key) in chats) _app.Chats[id] = key;
        foreach (var (id, place) in places) _app.Places[id] = place;
    }

    private string Project(string name) => Path.Combine(_dir.Path, name);

    /// <summary>An unsent text as an earlier version left it: a file named after the chat.</summary>
    private void LeaveDraft(string text, string key, TimeSpan age)
    {
        var file = Path.Combine(_dir.Path, DraftStore.FolderName, DraftStore.FileName(key));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow - age);
    }

    // MARK: What was typed

    [Fact]
    public void HalfAnIdeaWaitsInTheNextNewChatOfThatProjectAndMode()
    {
        string a = Project("a"), b = Project("b");
        var used = _app.Chat(a, code: true, used: true);
        _app.NewChat(a, code: true);
        Box.Type("half an idea");
        _app.GoTo(used);
        Assert.Equal([used], _app.Chats.Keys); // the chat goes
        Assert.Equal("", Box.Shown.Text); // and its text isn't put in another chat

        _app.NewChat(b, code: true);
        Assert.Equal("", Box.Shown.Text); // nor in another project
        Box.Type("for b");
        _app.NewChat(a, code: false);
        Assert.Equal("", Box.Shown.Text); // nor in another mode
        _app.NewChat(null, code: false);
        Assert.Equal("", Box.Shown.Text); // nor without a project

        _app.NewChat(a, code: true);
        Assert.Equal("half an idea", Box.Shown.Text);
        _app.NewChat(b, code: true);
        Assert.Equal("for b", Box.Shown.Text);
    }

    [Fact]
    public void NewChatTwiceIsOneChatAndKeepsWhatWasTyped()
    {
        var first = _app.NewChat();
        Box.Type("typing");
        Assert.Equal(first, _app.NewChat());
        Assert.Equal("typing", Box.Shown.Text);
        Assert.Single(_app.Chats);
    }

    [Fact]
    public void ItSurvivesARelaunch()
    {
        var a = Project("a");
        var used = _app.Chat(a, code: true, used: true);
        var front = _app.NewChat(a, code: true);
        Box.Type("half an idea\n");
        Relaunch();
        // On the new chat it was typed in, or on another one there: the same text.
        _app.Selected = front;
        Box.Follow(front);
        Assert.Equal("half an idea\n", Box.Shown.Text);
        _app.GoTo(used);
        Relaunch();
        _app.Selected = used;
        Box.Follow(used);
        _app.NewChat(a, code: true);
        Assert.Equal("half an idea\n", Box.Shown.Text);
    }

    [Fact]
    public void SendingEmptiesIt()
    {
        var first = _app.NewChat();
        Box.Type("hello");
        Box.Send();
        // Typed before anything noticed the chat is a used one now: it is this chat's.
        Box.Type("and then");
        var second = _app.NewChat();
        Assert.NotEqual(first, second);
        Assert.Equal("", Box.Shown.Text); // neither what was sent nor what came after
        _app.GoTo(first);
        Assert.Equal("and then", Box.Shown.Text);
        Relaunch();
        _app.NewChat();
        Assert.Equal("", Box.Shown.Text);
    }

    /// <summary>A second view of the same chat (the Mac's code mode draws it twice for a moment): Send there empties the box the
    /// first one kept.</summary>
    [Fact]
    public void SendingEmptiesItInASecondViewOfTheChatToo()
    {
        var vm = _app.NewChat();
        Box.Type("hello");
        var second = new Composer(_app);
        second.Follow(vm);
        Assert.Equal("hello", second.Shown.Text);
        Box.Close();
        second.Send();
        second.Close();
        _app.NewChat();
        Assert.Equal("", Box.Shown.Text);
    }

    /// <summary>The turn can begin — and the chat be a used one — before the box is emptied by the send (Windows raises it at
    /// once): what was sent isn't left behind on disk for the next new chat.</summary>
    [Fact]
    public void SendingEmptiesItWhenTheChatIsUsedBeforeTheBoxIs()
    {
        var first = _app.NewChat();
        Box.Type("hello");
        _app.Boxes.Save(first);
        // The send: the field empties (kept like any change), the turn begins and the box is saved, then the box is cleared.
        Box.Shown = PromptBox.Empty;
        Box.Keep();
        _app.Use(first);
        _app.Boxes.Save(first);
        _app.Boxes.Clear(first);
        Assert.True(_app.Drafts.Flush());
        // The app crashes: nothing else is saved.
        var chats = _app.Chats;
        _app = new App(_dir.Path);
        foreach (var (id, key) in chats) _app.Chats[id] = key;
        _app.Places[first] = (false, null);
        _app.NewChat();
        Assert.Equal("", Box.Shown.Text);
    }

    [Fact]
    public void AChatWithSomethingInItKeepsItsOwnText()
    {
        var used = _app.Chat(used: true);
        _app.GoTo(used);
        Box.Type("for this chat");
        _app.NewChat();
        Assert.Equal("", Box.Shown.Text);
        _app.GoTo(used);
        Assert.Equal("for this chat", Box.Shown.Text);
        _app.Delete(used);
        Box.Follow(null);
        _app.Drafts.Flush();
        Assert.Equal("", _app.Drafts.Load(used)); // gone with the chat
        Assert.False(File.Exists(_app.Drafts.PathFor(used)));
    }

    /// <summary>A prompt whose chat was left before what it names had been read is said to be in the box only while it is.</summary>
    [Fact]
    public void WhetherAPromptIsStillInTheBoxOfAChatThatWasLeft()
    {
        var used = _app.Chat(used: true);
        var other = _app.Chat(used: true);
        _app.GoTo(used);
        Box.Type("Look at this\r\nagain \n");
        _app.GoTo(other);
        Assert.True(_app.Boxes.StillHolds(used, "Look at this\r\nagain"));
        Assert.False(_app.Boxes.StillHolds(other, "Look at this\r\nagain"));

        // With a file linked to it, as it is sent.
        _app.GoTo(used);
        var link = new LinkedPath(@"C:\src\app\Program.cs");
        Box.Shown = Box.Shown with { Links = [link] };
        Box.Keep();
        _app.GoTo(other);
        Assert.False(_app.Boxes.StillHolds(used, "Look at this\r\nagain"));
        Assert.True(_app.Boxes.StillHolds(used, PromptPaths.ComposeLinks("Look at this\r\nagain", [link])));

        // Sent, or changed, after all.
        _app.GoTo(used);
        Box.Send();
        _app.GoTo(other);
        Assert.False(_app.Boxes.StillHolds(used, PromptPaths.ComposeLinks("Look at this\r\nagain", [link])));
    }

    [Fact]
    public void AChatUsedAfterTypingTakesTheTextWithIt()
    {
        var vm = _app.NewChat();
        Box.Type("half an idea");
        _app.Use(vm); // renamed, say
        _app.NewChat();
        Assert.Equal("", Box.Shown.Text);
        _app.GoTo(vm);
        Assert.Equal("half an idea", Box.Shown.Text);
    }

    [Fact]
    public void ClearingWipesWhatWasSaved()
    {
        _app.NewChat();
        Box.Type("never mind");
        _app.Boxes.SaveAll();
        Box.Empty();
        Relaunch();
        _app.NewChat();
        Assert.True(Box.Shown.IsEmpty);
    }

    [Fact]
    public void VoiceInputStartsWithAnEmptyBoxAndLosesNothing()
    {
        var first = _app.NewChat();
        Box.Type("typed before");
        var spoken = _app.NewChat(emptyBox: true);
        Assert.NotEqual(first, spoken);
        Assert.Equal("", Box.Shown.Text);
        Box.Type("said");
        Box.Send();
        _app.NewChat();
        Assert.Equal("typed before", Box.Shown.Text);
    }

    [Fact]
    public void AVoiceChatNobodyUsedLeavesWhatWasSaidForTheNextOne()
    {
        _app.NewChat(emptyBox: true);
        Box.Type("said, not sent");
        _app.GoTo(_app.Chat(used: true));
        _app.NewChat();
        Assert.Equal("said, not sent", Box.Shown.Text);
    }

    [Fact]
    public void PicturesAndFoldersFollowTheText()
    {
        var key = NewChatBox.Key(isAgent: false, inCode: false, project: null);
        var picture = new MessageAttachment(AttachmentKind.Image, "shot.png", [1, 2, 3]);
        var folder = Project("docs") + Path.DirectorySeparatorChar;
        var spec = Path.Combine(_dir.Path, "spec.md");
        _app.NewChat();
        Box.Shown = new PromptBox { Text = "like this", Attachments = [picture], Links = [new LinkedPath(folder), new LinkedPath(spec)] };
        Box.Keep();
        _app.Land();
        var kept = Assert.Single(_app.Boxes.KeptPaths(key));
        Assert.StartsWith(_app.FilesFolder(key), kept, StringComparison.Ordinal); // with the box, not with a chat that may go

        _app.GoTo(_app.Chat(used: true));
        Assert.True(Box.Shown.IsEmpty);
        _app.NewChat();
        Assert.Equal("like this", Box.Shown.Text); // still cards, so no lines for them in the text
        Assert.Equal(["shot.png"], Box.Shown.Attachments.Select(a => a.Name));
        Assert.Equal([folder, spec], Box.Shown.Links.Select(l => l.Path));

        // The cards are gone with the app; their lines are in the text.
        Relaunch();
        _app.NewChat();
        var text = Box.Shown.Text;
        Assert.StartsWith("like this\n", text, StringComparison.Ordinal);
        Assert.Contains(PromptPaths.Mention(folder), text, StringComparison.Ordinal);
        Assert.Contains(PromptPaths.Mention(spec), text, StringComparison.Ordinal);
        var line = Assert.Single(PromptPaths.Referenced(text), l => l.IsImage);
        Assert.Equal(kept, line.Path);
        Assert.True(File.Exists(line.Path));
    }

    /// <summary>A picture kept with a chat's own box (one given a box of its own) goes with its text when the chat goes unused,
    /// and is still there after the chat's attachments went with it.</summary>
    [Fact]
    public void APictureKeptWithAChatThatGoesIsKeptWithTheBoxItGoesTo()
    {
        var picture = new MessageAttachment(AttachmentKind.Image, "shot.png", [4, 5, 6]);
        var spoken = _app.NewChat(emptyBox: true);
        Box.Shown = new PromptBox { Text = "this", Attachments = [picture] };
        Box.Keep();
        _app.Land();
        Assert.StartsWith(_app.FilesFolder(spoken), Assert.Single(_app.Boxes.KeptPaths(spoken)), StringComparison.Ordinal);
        Relaunch(); // the cards are lines now, naming the chat's own folder

        // At the next launch it is a new chat nobody used, and goes; its folder goes with it.
        _app.Selected = _app.Chat(used: true);
        _app.RemoveLeftovers();
        Directory.Delete(_app.FilesFolder(spoken), recursive: true);
        _app.NewChat();
        var line = Assert.Single(PromptPaths.Referenced(Box.Shown.Text), l => l.IsImage);
        Assert.StartsWith(_app.FilesFolder(NewChatBox.Key(isAgent: false, inCode: false, project: null)), line.Path, StringComparison.Ordinal);
        Assert.Equal([4, 5, 6], File.ReadAllBytes(line.Path));
    }

    // MARK: Text from before this version

    [Fact]
    public void OldDraftsOfEmptyChatsAreKeptNewestFirst()
    {
        var a = Project("a");
        var one = _app.Chat(a, code: true);
        var two = _app.Chat(a, code: true);
        var three = _app.Chat(a, code: true);
        LeaveDraft("the first idea", one, TimeSpan.FromHours(2));
        LeaveDraft("the second idea", two, TimeSpan.FromHours(1));
        LeaveDraft("the first idea", three, TimeSpan.FromHours(2.5));
        LeaveDraft("the latest", NewChatBox.Key(isAgent: false, inCode: true, project: a), TimeSpan.FromMinutes(1));
        Relaunch();
        _app.GoTo(_app.Chat(a, code: true, used: true));

        _app.RemoveLeftovers();
        _app.NewChat(a, code: true);
        Assert.Equal("the latest\n\nthe second idea\n\nthe first idea", Box.Shown.Text);
        Assert.Equal("", _app.Drafts.Load(one)); // moved, not copied
    }

    /// <summary>What is on screen is written over the box with every key: the clean-up must not put anything there meanwhile.</summary>
    [Fact]
    public void OldDraftsDontGetLostBehindAnOpenBox()
    {
        var old = _app.Chat();
        LeaveDraft("from before", old, TimeSpan.FromHours(1));
        Relaunch();
        var front = _app.NewChat();
        Box.Type("typing");
        _app.RemoveLeftovers();
        Assert.Equal([front], _app.Chats.Keys);
        Box.Type("typing on");
        _app.GoTo(_app.Chat(used: true));
        _app.NewChat();
        Assert.Equal("typing on\n\nfrom before", Box.Shown.Text);
    }

    /// <summary>The same when the clean-up is through before the box on screen has opened.</summary>
    [Fact]
    public void OldDraftsWaitBesideABoxThatHasntOpenedYet()
    {
        var front = _app.NewChat();
        Box.Type("typing");
        var old = _app.Chat();
        Relaunch();
        LeaveDraft("from before", old, TimeSpan.FromHours(1));
        Relaunch();
        _app.Selected = front;
        _app.RemoveLeftovers();
        Assert.Equal([front], _app.Chats.Keys);
        Box.Follow(front);
        Assert.Equal("typing", Box.Shown.Text);
        _app.GoTo(_app.Chat(used: true));
        _app.NewChat();
        Assert.Equal("typing\n\nfrom before", Box.Shown.Text);
    }

    [Fact]
    public void AnEmptyChatsOwnDraftIsThereWhenItIsOpened()
    {
        var old = _app.Chat();
        LeaveDraft("from before", old, TimeSpan.FromHours(1));
        Relaunch();
        _app.GoTo(old);
        Assert.Equal("from before", Box.Shown.Text);
        Box.Empty();
        _app.GoTo(_app.Chat(used: true));
        _app.NewChat();
        Assert.Equal("", Box.Shown.Text);
    }

    [Fact]
    public void ABoxThatWentIsNotWrittenBackByTheComposerLeavingIt()
    {
        var used = _app.Chat(used: true);
        _app.GoTo(used);
        Box.Type("for this chat");
        // Deleted while on screen: the composer leaves it afterwards.
        _app.Delete(used);
        Box.Follow(null);
        _app.Boxes.SaveAll();
        _app.Drafts.Flush();
        Assert.False(File.Exists(_app.Drafts.PathFor(used)));
    }
}
