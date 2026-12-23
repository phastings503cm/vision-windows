using System.IO;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.App.Views;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>Vision for macOS 0.26 (NewChatTests, WorkspaceModeTests): new chats nobody used go when they are left — through the
/// normal delete path — and the leftovers of earlier runs at launch; every other chat stays; what was typed in a new chat waits in
/// the prompt box of the next new chat of the same mode and project. A composer stand-in does with the host's prompt boxes what
/// ChatView does, in the order it does it (the host lets the chat it leaves go before the view moves on, as the selection does).</summary>
public sealed class NewChatHostTests : RunControlHarness
{
    private void RunNew(Func<AgentHost, Task> body) => Run(host =>
    {
        host.LetsUnusedChatsGo = true;
        host.Config.ChatNamingMode = ChatNamingMode.Off;
        return body(host);
    });

    /// <summary>Does with the box what the composer on screen does.</summary>
    private sealed class Composer(AgentHost host)
    {
        public string? Owner;
        public PromptBox Shown = PromptBox.Empty;

        /// <summary>Another chat came up: what is shown is kept with the one before, then this one's box opens.</summary>
        public void Follow()
        {
            Close();
            if (host.Selected is not { } vm) return;
            Shown = host.PromptBoxes.Open(vm.Id);
            Owner = vm.Id;
        }

        public void Type(string text)
        {
            Shown = Shown with { Text = text };
            Keep();
        }

        public void Keep() => host.PromptBoxes.Keep(Shown, Owner ?? throw new InvalidOperationException("no chat on screen"));

        public void Send()
        {
            host.Send(Shown.Text, Owner!);
            Empty();
        }

        public void Empty()
        {
            Shown = PromptBox.Empty;
            host.PromptBoxes.Clear(Owner!);
            Keep();
        }

        public void Close()
        {
            if (Owner is null) return;
            host.PromptBoxes.Keep(Shown, Owner);
            host.PromptBoxes.Close(Owner);
            Owner = null;
        }
    }

    private string Folder(string name)
    {
        var path = Path.Combine(Dir, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static List<string> Ids(AgentHost host) => host.Sessions.Select(s => s.Id).ToList();

    /// <summary>A chat something was said in, not selected.</summary>
    private static SessionVM UsedChat(AgentHost host, string? project = null)
    {
        var vm = host.NewSession(project, select: false);
        vm.Note("Here.");
        host.Log.RecordItem(vm.Id, "notice", "Here.");
        return vm;
    }

    /// <summary>New Chat as the host makes it (selected), the composer following.</summary>
    private static SessionVM NewChat(AgentHost host, Composer composer, string? project = null, bool code = false)
    {
        var vm = host.NewSession(project, select: false);
        host.SetBucket(vm, code && project is not null);
        host.SelectedId = vm.Id;
        composer.Follow();
        return vm;
    }

    private static void GoTo(AgentHost host, Composer composer, SessionVM vm)
    {
        host.SelectedId = vm.Id;
        composer.Follow();
    }

    private static bool Replied(SessionVM vm) => !vm.Running && vm.Entries.OfType<MessageEntryVM>().Any(m => m.Role == MessageRole.Assistant);

    // MARK: Going

    [Fact]
    public void ANewChatLeftUnusedGoesWithEverythingOfIts() => RunNew(host =>
    {
        var composer = new Composer(host);
        var used = UsedChat(host);
        var fresh = NewChat(host, composer);
        var scratch = PlainChat.Folder(fresh.Id);
        Directory.CreateDirectory(scratch);
        host.Log.Flush(wait: true);
        var file = host.Log.StoredPath(fresh.Id);
        Assert.True(File.Exists(file));

        GoTo(host, composer, used);
        Assert.Equal([used.Id], Ids(host));
        Assert.Equal(used.Id, host.SelectedId); // what the user went to stays selected
        host.Log.Flush(wait: true);
        host.Log.WaitForQueuedWrites();
        Assert.Null(host.Log.Session(fresh.Id));
        Assert.False(File.Exists(file));
        Assert.False(Directory.Exists(scratch));
        return Task.CompletedTask;
    });

    [Fact]
    public void ItGoesWhenNothingIsOpenedInstead() => RunNew(host =>
    {
        host.NewSession(null);
        host.SelectedId = null;
        Assert.Empty(host.Sessions);
        return Task.CompletedTask;
    });

    [Fact]
    public void AChatMadeInTheBackgroundIsLeftAlone() => RunNew(host =>
    {
        var composer = new Composer(host);
        var quiet = host.NewSession(null, select: false);
        var used = UsedChat(host);
        NewChat(host, composer);
        GoTo(host, composer, used);
        Assert.Equal(new[] { quiet.Id, used.Id }.Order(), Ids(host).Order()); // only the chat being left is looked at
        return Task.CompletedTask;
    });

    [Fact]
    public void WithoutTheAppAskingForItNothingGoes() => Run(host =>
    {
        var composer = new Composer(host);
        var used = UsedChat(host);
        var fresh = NewChat(host, composer);
        GoTo(host, composer, used);
        Assert.Null(host.RemoveLeftoverNewChats());
        Assert.Equal(new[] { used.Id, fresh.Id }.Order(), Ids(host).Order());
        return Task.CompletedTask;
    });

    // MARK: Staying

    [Fact]
    public void AnythingDoneInAChatKeepsIt() => RunNew(host =>
    {
        var composer = new Composer(host);
        var used = UsedChat(host);
        foreach (var use in Enum.GetValues<ChatUse>().Where(u => u != ChatUse.Automation))
        {
            var vm = NewChat(host, composer, use == ChatUse.Files ? null : Project());
            Assert.Null(host.UseOf(vm));
            Give(host, use, vm);
            Assert.Equal(use, host.UseOf(vm));
            GoTo(host, composer, used);
            Assert.True(host.Session(vm.Id) is not null, $"{use} keeps it");
            vm.Running = false;
        }
        return Task.CompletedTask;
    });

    private void Give(AgentHost host, ChatUse use, SessionVM vm)
    {
        switch (use)
        {
            case ChatUse.Timeline: vm.Note("Something happened."); break;
            case ChatUse.Working: vm.Running = true; break;
            case ChatUse.Goal: vm.LastGoal = "Ship it"; break;
            case ChatUse.Message: host.ReturnToBoxForTesting(vm, "Not read"); break;
            case ChatUse.Task: host.Queue.Add("Later", chatId: vm.Id); break;
            case ChatUse.Agents: vm.Agents.Add(new AgentRunInfo("a", "Look", "explore", false, DateTimeOffset.Now)); break;
            case ChatUse.Worktree: vm.WorktreeOptOut = true; break;
            case ChatUse.Name: host.RenameSession(vm.Id, "New chat"); break; // typed by the user: theirs, whatever it says
            case ChatUse.Folders: vm.ExtraFolders = [Dir]; break;
            case ChatUse.Settings: host.SetGitSyncFor(vm.Id, off: true); break;
            case ChatUse.Files:
                Directory.CreateDirectory(vm.WorkingFolder);
                File.WriteAllText(Path.Combine(vm.WorkingFolder, "notes.txt"), "mine");
                break;
        }
    }

    /// <summary>`/swap` asks the servers before it answers, which takes seconds when one is off: the chat is there for it.</summary>
    [Fact]
    public void AChatWithAnAnswerOnItsWayStays() => RunNew(async host =>
    {
        var composer = new Composer(host);
        var answer = new TaskCompletionSource<string>();
        host.OnSwapCommand = (_, vm) => host.AwaitAnswer(vm, Answer(vm));

        async Task Answer(SessionVM vm)
        {
            var text = await answer.Task;
            if (text.Length > 0) vm.Note(text);
        }

        var used = UsedChat(host);
        var vm = NewChat(host, composer);
        composer.Type("/swap");
        composer.Send();
        GoTo(host, composer, used);
        Assert.NotNull(host.Session(vm.Id));
        answer.SetResult("The models.");
        await WaitUntil("the answer", () => vm.Entries.Count > 0);
        await Task.Delay(50);
        Assert.NotNull(host.Session(vm.Id));

        // One that came to nothing leaves a new chat nobody used, and the user has already left it.
        answer = new TaskCompletionSource<string>();
        var other = NewChat(host, composer);
        composer.Type("/swap");
        composer.Send();
        GoTo(host, composer, used);
        Assert.NotNull(host.Session(other.Id));
        answer.SetResult("");
        await WaitUntil("the chat to go", () => host.Session(other.Id) is null);
        Assert.Equal(used.Id, host.SelectedId);
    });

    [Fact]
    public void AnAutomationsChatStays() => RunNew(async host =>
    {
        var composer = new Composer(host);
        Server.Reset((_, _) => new FakeReply.Slow(TimeSpan.FromMilliseconds(300), "Done.\nGOAL_COMPLETE"));
        host.StartAutomations(Path.Combine(Dir, "automations.json"), tick: false);
        var automation = new Automation { Name = "Nightly", Prompt = "Check", Schedule = new AutomationSchedule.Cron("0 3 * * *", "UTC"), ProjectPath = Project() };
        host.PutAutomation(automation);
        Assert.True(host.RunAutomation(automation.Id, null));
        await WaitUntil("its chat", () => host.Sessions.Any(s => s.Title == "Nightly"));
        var run = host.Sessions.First(s => s.Title == "Nightly");
        var used = UsedChat(host);
        GoTo(host, composer, run);
        GoTo(host, composer, used);
        Assert.NotNull(host.Session(run.Id)); // while it runs
        await WaitUntil("the run to end", () => !run.Running);
        GoTo(host, composer, run);
        GoTo(host, composer, used);
        Assert.NotNull(host.Session(run.Id)); // and after
    });

    /// <summary>Timelines are read when a chat is opened: one that shows nothing yet may hold a year of work.</summary>
    [Fact]
    public void AChatWhoseHistoryIsOnlyOnDiskStays() => RunNew(async host =>
    {
        var composer = new Composer(host);
        var old = NewChat(host, composer);
        composer.Type("hello");
        composer.Send();
        await WaitUntil("a reply", () => Replied(old));
        // Nothing but its timeline tells it from a new one.
        host.RenameSession(old.Id, "New chat", TitleSource.Auto);
        var front = UsedChat(host);
        host.SelectedId = front.Id;
        host.WaitForSteerWrites();
        host.Log.Flush(wait: true);

        var next = MakeHost();
        next.LetsUnusedChatsGo = true;
        try
        {
            var stored = next.Session(old.Id)!;
            Assert.Empty(stored.Entries); // not read yet
            Assert.Equal(ChatUse.Timeline, next.UseOf(stored));
            if (next.RemoveLeftoverNewChats() is { } look) await look;
            Assert.NotNull(next.Session(old.Id));
            // Opened and left before its timeline arrived.
            next.SelectedId = old.Id;
            next.SelectedId = front.Id;
            Assert.NotNull(next.Session(old.Id));
        }
        finally
        {
            next.StopAll();
            next.WaitForSteerWrites();
        }
    });

    [Fact]
    public void AFirstMessageThatNeverWentOutKeepsItsChat() => UiThread.Run(async () =>
    {
        var host = MakeHost();
        var vm = host.NewSession(null, select: false);
        var other = UsedChat(host);
        host.SelectedId = other.Id;
        host.Log.Flush(wait: true);
        host.StopAll();
        // The app quit while the worktree for the first message was being made.
        var drafts = Path.Combine(Dir, DraftStore.FolderName);
        Directory.CreateDirectory(drafts);
        File.WriteAllText(Path.Combine(drafts, vm.Id + ".waiting.json"), """{"text":"Fix the login bug"}""");

        var next = MakeHost();
        next.LetsUnusedChatsGo = true;
        try
        {
            next.Log.Flush(wait: true);
            Assert.Contains(next.Log.LoadItems(vm.Id), r => r.Text == AgentHost.WaitingSendNotice);
            Assert.Equal("Fix the login bug", next.TakeReturnedDraft(vm.Id)?.Text);
            // The message taken into the box, the chat still says what happened.
            Assert.Equal(ChatUse.Timeline, next.UseOf(next.Session(vm.Id)!));
            if (next.RemoveLeftoverNewChats() is { } look) await look;
            Assert.NotNull(next.Session(vm.Id)); // it stays, with its message
        }
        finally
        {
            next.StopAll();
            next.WaitForSteerWrites();
            await Task.Delay(50);
        }
    });

    // MARK: Agent threads

    /// <summary>A new Agent thread says what it is first: that is the harness's, and a thread with nothing else in it is one nobody
    /// used.</summary>
    [Fact]
    public void ANewAgentThreadNobodyUsedGoesToo() => RunNew(host =>
    {
        var composer = new Composer(host);
        var used = UsedChat(host);
        var thread = host.NewAgentThread();
        composer.Follow();
        Assert.Contains(thread.Entries, e => e is MessageEntryVM { Text: AgentHost.AgentThreadIntro });
        Assert.Null(host.UseOf(thread));
        Assert.Same(thread, host.NewAgentThread()); // a new thread on screen already is that thread
        composer.Type("for the agent");
        GoTo(host, composer, used);
        Assert.Null(host.Session(thread.Id));

        // Back in Agent mode: a new thread again, with what was typed there.
        var again = host.EnterAgentMode();
        Assert.NotEqual(thread.Id, again.Id);
        composer.Follow();
        Assert.Equal("for the agent", composer.Shown.Text);
        Assert.Equal(NewChatBox.Key(isAgent: true, inCode: false, project: null), host.PromptBoxes.KeyFor(again.Id));
        return Task.CompletedTask;
    });

    [Fact]
    public void AnAgentThreadSomethingWasSaidInStays() => RunNew(host =>
    {
        var composer = new Composer(host);
        var used = UsedChat(host);
        var thread = host.NewAgentThread();
        composer.Follow();
        thread.Note("Remembered.");
        GoTo(host, composer, used);
        Assert.NotNull(host.Session(thread.Id));
        Assert.Same(thread, host.EnterAgentMode());
        return Task.CompletedTask;
    });

    /// <summary>Agent (Ctrl+3) with a thread already on screen stays on it, also when a new thread nobody used went last time.</summary>
    [Fact]
    public void AgentAgainStaysOnTheThreadOnScreen() => RunNew(host =>
    {
        var used = UsedChat(host);
        var fresh = host.NewAgentThread();
        host.SelectedId = used.Id; // left unused: it goes, and the next visit to Agent mode starts a new thread
        Assert.Null(host.Session(fresh.Id));
        var thread = host.NewAgentThread(select: false);
        thread.Note("Remembered.");
        host.NoteAgentThread(thread);
        host.SelectedId = thread.Id; // opened from the sidebar
        Assert.Same(thread, host.EnterAgentMode());
        Assert.Same(thread, host.Selected);
        Assert.Equal(new[] { used.Id, thread.Id }.Order(), Ids(host).Order());
        return Task.CompletedTask;
    });

    // MARK: At launch

    [Fact]
    public void TheLaunchClearsAwayThePileButNotTheOneOnScreen() => UiThread.Run(async () =>
    {
        var host = MakeHost();
        var a = Project();
        var pile = Enumerable.Range(0, 6).Select(_ => host.NewSession(a, select: false).Id).ToList();
        var withFile = host.NewSession(null, select: false);
        Directory.CreateDirectory(withFile.WorkingFolder);
        File.WriteAllText(Path.Combine(withFile.WorkingFolder, "notes.txt"), "mine");
        var named = host.NewSession(a, select: false);
        host.RenameSession(named.Id, "Plans");
        var used = UsedChat(host, a);
        var front = host.NewSession(a, select: false);
        host.Log.Flush(wait: true);
        host.StopAll();

        var next = MakeHost();
        next.LetsUnusedChatsGo = true;
        try
        {
            Assert.Equal(pile.Count + 4, next.Sessions.Count);
            next.SelectedId = front.Id;
            var look = next.RemoveLeftoverNewChats();
            Assert.NotNull(look);
            await look!;
            Assert.Equal(new[] { withFile.Id, named.Id, used.Id, front.Id }.Order(), Ids(next).Order());
            Assert.Equal(front.Id, next.SelectedId);
        }
        finally
        {
            next.StopAll();
            next.WaitForSteerWrites();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void AChatUsedWhileTheLaunchLooksStays() => RunNew(async host =>
    {
        var quiet = host.NewSession(null, select: false);
        var look = host.RemoveLeftoverNewChats();
        Assert.NotNull(look);
        quiet.Note("Just now.");
        host.Log.RecordItem(quiet.Id, "notice", "Just now.");
        await look!;
        Assert.Equal([quiet.Id], Ids(host));
    });

    // MARK: What was typed

    [Fact]
    public void HalfAnIdeaWaitsInTheNextNewChatOfThatProjectAndMode() => RunNew(host =>
    {
        var composer = new Composer(host);
        string a = Folder("a"), b = Folder("b");
        var used = UsedChat(host, a);
        NewChat(host, composer, a, code: true);
        composer.Type("half an idea");
        GoTo(host, composer, used);
        Assert.Equal([used.Id], Ids(host)); // the chat goes
        Assert.Equal("", composer.Shown.Text); // and its text isn't put in another chat

        NewChat(host, composer, b, code: true);
        Assert.Equal("", composer.Shown.Text); // nor in another project
        composer.Type("for b");
        NewChat(host, composer, a, code: false);
        Assert.Equal("", composer.Shown.Text); // nor in another mode
        NewChat(host, composer, null);
        Assert.Equal("", composer.Shown.Text); // nor without a project

        NewChat(host, composer, a, code: true);
        Assert.Equal("half an idea", composer.Shown.Text);
        NewChat(host, composer, b, code: true);
        Assert.Equal("for b", composer.Shown.Text);
        return Task.CompletedTask;
    });

    [Fact]
    public void SendingEmptiesIt() => RunNew(async host =>
    {
        var composer = new Composer(host);
        var first = NewChat(host, composer);
        composer.Type("hello");
        composer.Send();
        // Typed before anything noticed the chat is a used one now: it is this chat's.
        composer.Type("and then");
        var second = NewChat(host, composer);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal("", composer.Shown.Text); // neither what was sent nor what came after
        GoTo(host, composer, first);
        Assert.Equal("and then", composer.Shown.Text);
        await WaitUntil("a reply", () => Replied(first));
        Assert.Null(host.Session(second.Id));
    });

    [Fact]
    public void AChatWithSomethingInItKeepsItsOwnText() => RunNew(host =>
    {
        var composer = new Composer(host);
        var used = UsedChat(host);
        GoTo(host, composer, used);
        composer.Type("for this chat");
        NewChat(host, composer);
        Assert.Equal("", composer.Shown.Text);
        GoTo(host, composer, used);
        Assert.Equal("for this chat", composer.Shown.Text);
        host.DeleteSession(used.Id);
        composer.Follow();
        host.WaitForSteerWrites();
        Assert.Equal("", host.ComposerDrafts.Load(used.Id)); // gone with the chat
        Assert.False(File.Exists(host.ComposerDrafts.PathFor(used.Id)));
        return Task.CompletedTask;
    });

    [Fact]
    public void AChatUsedAfterTypingTakesTheTextWithIt() => RunNew(host =>
    {
        var composer = new Composer(host);
        var vm = NewChat(host, composer);
        composer.Type("half an idea");
        host.RenameSession(vm.Id, "Plans");
        NewChat(host, composer);
        Assert.Equal("", composer.Shown.Text);
        GoTo(host, composer, vm);
        Assert.Equal("half an idea", composer.Shown.Text);
        return Task.CompletedTask;
    });

    [Fact]
    public void VoiceInputStartsWithAnEmptyBoxAndLosesNothing() => RunNew(host =>
    {
        var composer = new Composer(host);
        var first = NewChat(host, composer);
        composer.Type("typed before");
        var spoken = host.NewSession(null, select: false);
        host.StartWithEmptyBox(spoken);
        GoTo(host, composer, spoken);
        Assert.Null(host.Session(first.Id));
        Assert.Equal("", composer.Shown.Text);
        composer.Type("said");
        composer.Send();
        NewChat(host, composer);
        Assert.Equal("typed before", composer.Shown.Text);
        return Task.CompletedTask;
    });

    /// <summary>A new chat's pictures are kept with the box it shares, not with the chat that may go: after the chat went and the
    /// app was quit, the next new chat there names them by a path that is still there.</summary>
    [Fact]
    public void PicturesWaitWithTheBoxNotWithTheChat() => UiThread.Run(async () =>
    {
        var host = MakeHost();
        host.LetsUnusedChatsGo = true;
        var composer = new Composer(host);
        var key = NewChatBox.Key(isAgent: false, inCode: false, project: null);
        var picture = new MessageAttachment(AttachmentKind.Image, "shot.png", [1, 2, 3, 4]);
        var spec = Path.Combine(Dir, "spec.md");
        try
        {
            NewChat(host, composer);
            composer.Shown = new PromptBox { Text = "like this", Attachments = [picture], Links = [new LinkedPath(spec)] };
            composer.Keep();
            host.WaitForSteerWrites();
            await WaitUntil("the picture to be kept", () => File.Exists(host.ComposerDrafts.PathFor(key))
                                                                 && host.ComposerDrafts.Load(key).Contains(PromptPaths.ImagePrefix, StringComparison.Ordinal));
            GoTo(host, composer, UsedChat(host));
            NewChat(host, composer);
            Assert.Equal("like this", composer.Shown.Text); // still cards
            Assert.Equal(["shot.png"], composer.Shown.Attachments.Select(x => x.Name));
            host.PromptBoxes.SaveAll();
            host.WaitForSteerWrites();
        }
        finally
        {
            host.StopAll();
            host.WaitForSteerWrites();
        }

        var next = MakeHost();
        next.LetsUnusedChatsGo = true;
        try
        {
            var saved = next.PromptBoxes.Contents(key).Text;
            Assert.StartsWith("like this\n", saved, StringComparison.Ordinal);
            Assert.Contains(PromptPaths.Mention(spec), saved, StringComparison.Ordinal);
            var line = Assert.Single(PromptPaths.Referenced(saved), l => l.IsImage);
            Assert.StartsWith(next.AttachmentStoreFor(key).Directory, line.Path, StringComparison.OrdinalIgnoreCase);
            Assert.Equal([1, 2, 3, 4], File.ReadAllBytes(line.Path));
        }
        finally
        {
            next.StopAll();
            next.WaitForSteerWrites();
            await Task.Delay(50);
        }
    });

    // MARK: Messages handed back

    /// <summary>Words a stopped turn handed back to a chat that isn't open are kept on disk until the composer takes them, so a crash
    /// loses nothing; the box gets them in front of what was typed.</summary>
    [Fact]
    public void AMessageHandedBackToAChatThatIsntOpenIsKept() => UiThread.Run(async () =>
    {
        var host = MakeHost();
        host.LetsUnusedChatsGo = true;
        var composer = new Composer(host);
        var used = UsedChat(host);
        try
        {
            GoTo(host, composer, used);
            composer.Type("typed since");
            NewChat(host, composer);
            host.ReturnToBoxForTesting(used, "never read");
            Assert.Equal(ChatUse.Timeline, host.UseOf(used));
            // The app crashes: nothing is saved on the way out but what already was.
            host.Log.Flush(wait: true);
            host.WaitForSteerWrites();
        }
        finally
        {
            host.StopAll();
        }
        var next = MakeHost();
        try
        {
            Assert.Equal("never read", next.TakeReturnedDraft(used.Id)?.Text);
            Assert.Equal("typed since", next.PromptBoxes.Open(used.Id).Text);
        }
        finally
        {
            next.StopAll();
            next.WaitForSteerWrites();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void ArchivingKeepsAMessageHandedBack() => RunNew(host =>
    {
        var composer = new Composer(host);
        var used = UsedChat(host);
        GoTo(host, composer, used);
        composer.Type("typed since");
        NewChat(host, composer);
        host.ReturnToBoxForTesting(used, "never read");
        Assert.True(host.ArchiveSession(used.Id, "test"));
        Assert.Null(host.Session(used.Id));
        host.WaitForSteerWrites();
        Assert.Equal("never read\n\ntyped since", host.ComposerDrafts.Load(used.Id));
        return Task.CompletedTask;
    });

    // MARK: The app: New Chat, the modes, the project

    private static AppModel Model(AgentHost host)
    {
        var model = new AppModel(host.Config, host.Log, Dispatcher.CurrentDispatcher, host);
        host.LetsUnusedChatsGo = true;
        return model;
    }

    [Fact]
    public void NewChatTwiceIsOneChat() => RunNew(host =>
    {
        var model = Model(host);
        string a = Folder("a"), b = Folder("b");
        model.OpenProject(a, activateSession: false);
        model.Mode = WorkspaceMode.Code;
        var first = model.NewChat();
        Assert.Same(first, model.NewChat());
        Assert.Equal([first.Id], Ids(host));

        // Another project, or another mode, is another chat — and the one left goes.
        model.OpenProject(b, activateSession: false);
        var second = model.NewChat();
        Assert.Equal([second.Id], Ids(host));
        model.Mode = WorkspaceMode.Chat;
        var third = model.NewChat();
        Assert.NotSame(second, third);
        Assert.False(third.IsCodeChat);
        Assert.Equal([third.Id], Ids(host));

        // Used, it is a chat like any other: New Chat makes another.
        third.Note("Here.");
        var fourth = model.NewChat();
        Assert.Equal(new[] { third.Id, fourth.Id }.Order(), Ids(host).Order());

        // Voice input's new chat is always a fresh one, with nothing in its box.
        var spoken = model.NewChat(emptyBox: true);
        Assert.NotSame(fourth, spoken);
        Assert.Equal(spoken.Id, host.PromptBoxes.KeyFor(spoken.Id));
        return Task.CompletedTask;
    });

    [Fact]
    public void ANewChatOpensInItsOwnModesBox() => RunNew(host =>
    {
        var model = Model(host);
        // The composer opens the box of each chat that comes up, as the window's chat view does.
        var composer = new Composer(host);
        host.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AgentHost.SelectedId)) composer.Follow();
        };
        var a = Folder("a");
        model.OpenProject(a, activateSession: false);
        model.Mode = WorkspaceMode.Chat;
        var chat = model.NewChat();
        // Selected once it was a conversation: its box is Chat mode's in the project, not Code mode's.
        Assert.Equal(NewChatBox.Key(isAgent: false, inCode: false, project: a), host.PromptBoxes.InUse(chat.Id));
        model.Mode = WorkspaceMode.Code;
        Assert.Same(chat, host.Selected); // Chat and Code mode list the same chats: it stays on screen
        var code = model.NewChat();
        Assert.Equal(NewChatBox.Key(isAgent: false, inCode: true, project: a), host.PromptBoxes.InUse(code.Id));
        var thread = host.NewAgentThread();
        Assert.Equal(NewChatBox.Key(isAgent: true, inCode: false, project: null), host.PromptBoxes.InUse(thread.Id));
        return Task.CompletedTask;
    });

    [Fact]
    public void ClosingTheProjectTakesItsNewChatAlong() => RunNew(host =>
    {
        var model = Model(host);
        model.OpenProject(Folder("a"), activateSession: false);
        model.Mode = WorkspaceMode.Chat;
        var inProject = model.NewChat();
        model.CloseProject();
        Assert.Null(host.Session(inProject.Id));
        Assert.True(host.Selected!.IsPlain); // one without a project takes its place

        // A chat with something in it stays where it is.
        host.Selected.Note("Here.");
        model.OpenProject(Folder("b"), activateSession: false);
        var used = model.NewChat();
        used.Note("Here.");
        model.CloseProject();
        Assert.Same(used, host.Selected);
        return Task.CompletedTask;
    });

    /// <summary>The chats come back as they were left for Agent mode: the chat, or — where a new one was — a new one again, with
    /// what was typed there. Ctrl+1 / Ctrl+2 from Agent mode go back to the chats, as the Chat button does.</summary>
    [Fact]
    public void TheChatsComeBackAsTheyWereLeftForAgentMode() => RunNew(host =>
    {
        var model = Model(host);
        var composer = new Composer(host);
        model.OpenProject(Folder("a"), activateSession: false);
        model.Mode = WorkspaceMode.Chat;
        var fresh = model.NewChat();
        composer.Follow();
        composer.Type("half an idea");

        model.Mode = WorkspaceMode.Agent;
        var thread = host.EnterAgentMode();
        composer.Follow();
        Assert.Null(host.Session(fresh.Id));
        thread.Note("Remembered.");

        model.Mode = WorkspaceMode.Chat;
        composer.Follow();
        Assert.False(host.Selected!.IsAgent);
        Assert.NotEqual(fresh.Id, host.SelectedId);
        Assert.Equal("half an idea", composer.Shown.Text);

        // Left at a chat with something in it: that one, by the key as well as by the button.
        var chat = host.Selected!;
        chat.Note("Here.");
        model.Mode = WorkspaceMode.Agent;
        Assert.Same(thread, host.EnterAgentMode());
        model.Mode = WorkspaceMode.Code;
        Assert.Same(chat, host.Selected);

        // Agent mode left on its thread comes back to it; Automations keeps whatever is behind it.
        model.Mode = WorkspaceMode.Agent;
        host.EnterAgentMode();
        model.Mode = WorkspaceMode.Automations;
        Assert.Same(thread, host.Selected);
        model.Mode = WorkspaceMode.Chat;
        Assert.Same(chat, host.Selected);
        return Task.CompletedTask;
    });

    /// <summary>A new chat without a project, left for Agent mode while a project is open: what was typed in it is in no other box,
    /// so a chat without a project is what comes back in Chat mode. Code mode's new chats are about the project.</summary>
    [Fact]
    public void AChatWithoutAProjectComesBackAsOne() => RunNew(host =>
    {
        var model = Model(host);
        var composer = new Composer(host);
        host.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AgentHost.SelectedId)) composer.Follow();
        };
        model.OpenProject(Folder("a"), activateSession: false);
        model.Mode = WorkspaceMode.Chat;
        var plain = model.NewPlainChat();
        Assert.Same(plain, model.NewPlainChat()); // twice is one chat
        composer.Type("no project needed");

        model.Mode = WorkspaceMode.Agent;
        host.EnterAgentMode();
        Assert.Null(host.Session(plain.Id));
        model.Mode = WorkspaceMode.Chat;
        Assert.True(host.Selected is { IsPlain: true, IsAgent: false });
        Assert.NotEqual(plain.Id, host.SelectedId);
        Assert.Equal("no project needed", composer.Shown.Text);

        model.Mode = WorkspaceMode.Agent;
        host.EnterAgentMode();
        model.Mode = WorkspaceMode.Code;
        Assert.True(host.Selected is { IsPlain: false, IsCodeChat: true });
        Assert.Equal("", composer.Shown.Text);
        return Task.CompletedTask;
    });

    /// <summary>New Chat in a Worktree opens on a box of its own: what waits for the repository's next new chat stays there, rather
    /// than being taken into the worktree chat. Real git; skipped without it.</summary>
    [Fact]
    public void ANewWorktreeChatOpensOnABoxOfItsOwn() => RunNew(async host =>
    {
        if (WorktreeGit.Repository(Path.Combine(Dir, "app")) is not { } repo) return;
        var composer = new Composer(host);
        host.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AgentHost.SelectedId)) composer.Follow();
        };
        var fresh = host.NewSession(repo, select: false);
        host.SelectedId = fresh.Id;
        composer.Type("half an idea");

        var chat = (await host.NewWorktreeChatAsync(repo, "Feature"))!;
        Assert.Same(chat, host.Selected);
        Assert.Null(host.Session(fresh.Id)); // the new chat it left goes
        Assert.Equal(chat.Id, host.PromptBoxes.InUse(chat.Id));
        Assert.Equal("", composer.Shown.Text);
        Assert.Equal("half an idea", host.PromptBoxes.Contents(AgentHost.NewChatBoxKey(fresh)).Text);
        Assert.Equal(AgentHost.NewChatBoxKey(fresh), NewChatBox.Key(isAgent: false, inCode: chat.IsCodeChat, project: chat.WorkspacePath)); // the same box, had it been a new chat
    });

    [Fact]
    public void AChatOpenedFromAgentModeIsTheOneThatShows() => RunNew(host =>
    {
        var model = Model(host);
        var fresh = host.NewSession(null);
        model.Mode = WorkspaceMode.Agent;
        host.EnterAgentMode().Note("Remembered.");
        Assert.Null(host.Session(fresh.Id));
        var other = UsedChat(host);
        var added = 0;
        host.Sessions.CollectionChanged += (_, e) => added += e.NewItems?.Count ?? 0;
        model.Reveal(other.Id);
        Assert.Equal(WorkspaceMode.Chat, model.Mode);
        Assert.Same(other, host.Selected);
        Assert.Equal(0, added); // no new chat made and dropped on the way
        return Task.CompletedTask;
    });

    /// <summary>The latest project is opened first at launch, whatever the chat that comes up is about.</summary>
    [Fact]
    public void TheLaunchGoesOnWithANewChatWithoutAProject()
    {
        Assert.True(AppModel.GoesOnWithNewChat(WorkspaceMode.Chat, isAgent: false, inCode: false, hasProject: false));
        Assert.False(AppModel.GoesOnWithNewChat(WorkspaceMode.Chat, isAgent: false, inCode: false, hasProject: true));
        Assert.False(AppModel.GoesOnWithNewChat(WorkspaceMode.Chat, isAgent: false, inCode: true, hasProject: false)); // another mode's
        Assert.False(AppModel.GoesOnWithNewChat(WorkspaceMode.Code, isAgent: false, inCode: false, hasProject: false)); // another mode's
        Assert.False(AppModel.GoesOnWithNewChat(WorkspaceMode.Chat, isAgent: true, inCode: false, hasProject: false));
    }

    // MARK: Earlier prompts

    /// <summary>What is saved while an earlier prompt is shown: a prompt sent long ago must not replace the half-typed one.</summary>
    [Fact]
    public void WhatWasTypedIsTheDraftUntilAnEarlierPromptIsEdited()
    {
        var recall = new PromptRecall(["newest", "older"], "half-typed");
        Assert.Equal("half-typed", recall.Typed("half-typed"));
        Assert.True(recall.Older());
        Assert.Equal("half-typed", recall.Typed("newest"));
        Assert.True(recall.Older());
        Assert.Equal("half-typed", recall.Typed("older"));
        Assert.Equal("older, edited", recall.Typed("older, edited"));
        recall.Reset();
        Assert.Equal("older", recall.Typed("older"));
    }
}
