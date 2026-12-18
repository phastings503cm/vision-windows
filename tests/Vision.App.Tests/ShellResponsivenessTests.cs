using System.Collections.Specialized;
using System.IO;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>Ported from ShellResponsivenessTests.swift (Vision for macOS 0.22): a working chat's date moves a few times a minute,
/// the sidebar keeps a steady order, opening a chat stamps nothing, deleting the chat on screen opens the next one as a click
/// does, code mode follows the project only while it shows, and projects come back from a cache.</summary>
public sealed class ShellResponsivenessTests : RunControlHarness
{
    // MARK: The chat's date

    [Fact]
    public void ToolCallsTouchTheChatsDateAFewTimesAMinuteNotEachTime()
    {
        var vm = new SessionVM("d", "T", null);
        var recent = DateTimeOffset.Now.AddSeconds(-2);
        vm.UpdatedAt = recent;
        vm.StartTool("1", "run_shell_command", "ls");
        vm.FinishTool("1", ok: true, "ok", null);
        Assert.Equal(recent, vm.UpdatedAt); // a burst of tool calls leaves the sidebar row alone

        vm.UpdatedAt = DateTimeOffset.Now.AddSeconds(-60);
        vm.StartTool("2", "run_shell_command", "ls");
        Assert.True(vm.UpdatedAt > DateTimeOffset.Now.AddSeconds(-1)); // a stale date is brought up to date
    }

    [Fact]
    public void StreamedTextIntoALiveBubbleTouchesTheDateOnlyWhenItIsStale()
    {
        var vm = new SessionVM("s", "T", null);
        vm.AppendDelta("Hello");
        var opened = vm.UpdatedAt;
        vm.UpdatedAt = opened.AddSeconds(-2);
        var stamps = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SessionVM.UpdatedAt)) stamps++;
        };
        for (var i = 0; i < 50; i++) vm.AppendDelta(" more");
        Assert.Equal(0, stamps);

        vm.UpdatedAt = DateTimeOffset.Now - SessionVM.StreamingTouchInterval - TimeSpan.FromSeconds(1);
        stamps = 0;
        vm.AppendDelta(" again");
        Assert.Equal(1, stamps);
        // A message of its own still stamps at once.
        vm.UpdatedAt = DateTimeOffset.Now.AddSeconds(-1);
        stamps = 0;
        vm.AppendMessage(MessageRole.User, "next");
        Assert.Equal(1, stamps);
    }

    [Fact]
    public void TouchWhileStreamingKeepsToTheInterval()
    {
        var vm = new SessionVM("t", "T", null);
        var start = new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);
        vm.UpdatedAt = start;
        vm.TouchWhileStreaming(start.AddSeconds(4.9));
        Assert.Equal(start, vm.UpdatedAt);
        vm.TouchWhileStreaming(start.AddSeconds(5));
        Assert.Equal(start.AddSeconds(5), vm.UpdatedAt);
    }

    // MARK: The sidebar's order

    [Fact]
    public void EveryChatKnowsItsPlaceInTheList() => Run(host =>
    {
        var a = host.NewSession(null);
        var b = host.NewSession(null);
        var c = host.NewSession(null);
        Assert.Equal([c.Id, b.Id, a.Id], host.Sessions.Select(s => s.Id));
        Assert.All(host.Sessions, s => Assert.Equal(host.Sessions.IndexOf(s), s.ListOrder));

        a.UpdatedAt = DateTimeOffset.Now.AddSeconds(5); // its turn just ended
        host.SortSessions();
        Assert.Equal([a.Id, c.Id, b.Id], host.Sessions.Select(s => s.Id));
        Assert.All(host.Sessions, s => Assert.Equal(host.Sessions.IndexOf(s), s.ListOrder));

        host.DeleteSession(c.Id);
        Assert.True(a.ListOrder < b.ListOrder); // the rest keep their order
        // Numbered again from the deleted row on: a chat appended later can't share a number with the last one.
        Assert.All(host.Sessions, s => Assert.Equal(host.Sessions.IndexOf(s), s.ListOrder));
        return Task.CompletedTask;
    });

    [Fact]
    public void ResortingAnUnchangedOrderTellsNoOne() => Run(host =>
    {
        var older = host.NewSession(null);
        older.UpdatedAt = DateTimeOffset.Now.AddMinutes(-5);
        var newer = host.NewSession(null);
        host.SortSessions();
        Assert.Equal([newer.Id, older.Id], host.Sessions.Select(s => s.Id));

        var told = 0;
        NotifyCollectionChangedEventHandler count = (_, _) => told++;
        host.Sessions.CollectionChanged += count;
        var orders = 0;
        older.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SessionVM.ListOrder)) orders++;
        };
        host.SortSessions();
        Assert.Equal(0, told); // the same order is not a change
        Assert.Equal(0, orders);

        older.UpdatedAt = DateTimeOffset.Now.AddMinutes(1);
        host.SortSessions();
        Assert.Equal(1, told);
        Assert.Equal([older.Id, newer.Id], host.Sessions.Select(s => s.Id));
        Assert.Equal(0, older.ListOrder);
        host.Sessions.CollectionChanged -= count;
        return Task.CompletedTask;
    });

    // MARK: Opening chats

    /// <summary>Two chats on disk ("new" and "old", each a question and an answer), and a host that lists them unread.</summary>
    private AgentHost HostWithStoredChats()
    {
        var log = new ConversationLog(Path.Combine(Dir, "log"));
        foreach (var id in new[] { "old", "new" })
        {
            log.Upsert(id, null, id, null);
            log.RecordItem(id, "user", "hi");
            log.RecordItem(id, "assistant", "hello");
            Thread.Sleep(20); // "new" is the newer
        }
        log.Flush(wait: true);
        return MakeHost();
    }

    [Fact]
    public void OpeningAChatKeepsItsDate() => UiThread.Run(() =>
    {
        var host = HostWithStoredChats();
        try
        {
            var old = host.Session("old")!;
            Assert.False(old.Loaded);
            var before = old.UpdatedAt;
            var stamps = 0;
            old.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SessionVM.UpdatedAt)) stamps++;
            };
            host.Hydrate(old);
            Assert.Equal(2, old.Entries.Count);
            Assert.Equal(before, old.UpdatedAt); // viewing a chat is not activity
            Assert.Equal(0, stamps);
            Assert.Equal(["new", "old"], host.Sessions.Select(s => s.Id));
        }
        finally
        {
            host.StopAll();
        }
        return Task.CompletedTask;
    });

    [Fact]
    public void DeletingTheChatOnScreenOpensTheNextOneAsAClickDoes() => UiThread.Run(() =>
    {
        var host = HostWithStoredChats();
        try
        {
            var model = new AppModel(host.Config, host.Log, Dispatcher.CurrentDispatcher, host);
            model.Select("new");
            var old = host.Session("old")!;
            Assert.False(old.Loaded);

            host.DeleteSession("new");

            Assert.Equal("old", host.SelectedId);
            Assert.True(old.Loaded); // its transcript is there, not an empty chat until a send
            Assert.Equal(2, old.Entries.Count);
        }
        finally
        {
            host.StopAll();
        }
        return Task.CompletedTask;
    });

    [Fact]
    public void DeletingTheLastChatOfAKindLeavesNothingSelected() => Run(host =>
    {
        var agent = host.NewSession(null);
        agent.IsAgent = true;
        var chat = host.NewSession(null);
        host.DeleteSession(chat.Id);
        Assert.Null(host.SelectedId); // an Agent mode thread doesn't open in the chat list's place
        return Task.CompletedTask;
    });

    // MARK: Code mode and projects

    private string Folder(string name)
    {
        var path = Path.Combine(Dir, name);
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public void SelectingAChatFromAnotherProjectKeepsCodeModeWhereItIsUntilItShows() => Run(host =>
    {
        var one = Folder("one");
        var two = Folder("two");
        File.WriteAllText(Path.Combine(one, "notes.txt"), "notes");
        var model = new AppModel(host.Config, host.Log, Dispatcher.CurrentDispatcher, host);
        model.OpenProject(one, activateSession: false);
        model.Mode = WorkspaceMode.Code;
        Assert.Equal(one, model.Code.Root);
        model.Code.OpenFile(Path.Combine(one, "notes.txt"));
        model.Mode = WorkspaceMode.Chat;

        var elsewhere = host.NewSession(two, select: false);
        model.Select(elsewhere.Id);

        Assert.Equal(two, model.Project); // the project follows the chat
        Assert.Equal(one, model.Code.Root); // code mode, not on screen, keeps its editors
        Assert.Single(model.Code.Buffers);

        model.Mode = WorkspaceMode.Code;
        Assert.Equal(two, model.Code.Root); // and moves when it comes on screen
        Assert.Empty(model.Code.Buffers);
        return Task.CompletedTask;
    });

    [Fact]
    public void AProjectSeenBeforeComesBackAtOnceAndIsCheckedAgainInTheBackground() => Run(async host =>
    {
        var one = Folder("one");
        var two = Folder("two");
        var agents = Path.Combine(one, "AGENTS.md");
        File.WriteAllText(agents, "first rules");
        host.AdoptProject(one);
        Assert.Contains(host.ProjectContext!.Instructions, i => i.Text.Contains("first rules"));
        host.AdoptProject(two);
        Assert.Equal(two, host.ProjectContext!.Root);

        File.WriteAllText(agents, "second rules");
        host.AdoptProject(one);
        Assert.Equal(one, host.ProjectContext!.Root); // the folder is the project at once
        await host.ProjectRecheck;
        await WaitUntil("the re-read", () => host.ProjectContext!.Instructions.Any(i => i.Text.Contains("second rules")));
    });

    [Fact]
    public void ReloadProjectContextReadsTheFilesAgainAtOnce() => Run(host =>
    {
        var one = Folder("one");
        var agents = Path.Combine(one, "AGENTS.md");
        File.WriteAllText(agents, "first rules");
        host.AdoptProject(one);
        File.WriteAllText(agents, "second rules");
        host.RefreshProjectContext();
        Assert.Contains(host.ProjectContext!.Instructions, i => i.Text.Contains("second rules"));
        return Task.CompletedTask;
    });

    [Fact]
    public void HoppingBetweenProjectsKeepsTheChatsEngines() => Run(async host =>
    {
        var one = Folder("one");
        var two = Folder("two");
        File.WriteAllText(Path.Combine(one, "AGENTS.md"), "rules");
        host.AdoptProject(one);
        var vm = host.NewSession(one);
        host.Send("hi", vm.Id);
        await WaitUntil("the reply", () => !vm.Running && vm.Entries.OfType<MessageEntryVM>().Any(m => m.IsAssistant));
        Assert.True(host.HoldsEngine(vm.Id));

        host.AdoptProject(two);
        await host.ProjectRecheck;
        host.AdoptProject(one);
        await host.ProjectRecheck;
        await Task.Delay(100);
        Assert.True(host.HoldsEngine(vm.Id)); // nothing it was built from changed
    });

    [Fact]
    public void AProjectFoundChangedAfterAQuickHopDropsTheEngines() => Run(async host =>
    {
        var one = Folder("one");
        var two = Folder("two");
        var agents = Path.Combine(one, "AGENTS.md");
        File.WriteAllText(agents, "first rules");
        host.AdoptProject(one);
        host.AdoptProject(two);
        var vm = host.NewSession(one);
        host.Send("hi", vm.Id);
        await WaitUntil("the reply", () => !vm.Running && vm.Entries.OfType<MessageEntryVM>().Any(m => m.IsAssistant));
        Assert.True(host.HoldsEngine(vm.Id));

        File.WriteAllText(agents, "second rules");
        host.AdoptProject(one); // the cached copy at once; read again in the background
        var recheck = host.ProjectRecheck;
        host.AdoptProject(two); // another project before the re-read lands
        await recheck;
        await WaitUntil("the engines to go", () => !host.HoldsEngine(vm.Id));
        Assert.Equal(two, host.ProjectContext!.Root);
    });
}
