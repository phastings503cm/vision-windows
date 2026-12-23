using System.IO;
using System.Windows.Threading;
using Vision.App.Model;

namespace Vision.App.Tests;

/// <summary>A chat opened from another mode opens there in one step (Vision for macOS 0.23.2): the mode that lists it comes
/// first, without the mode opening anything of its own on the way, and a chat selected some other way where its mode doesn't
/// show it moves the mode too — never out of Automations.</summary>
public sealed class OpenAcrossModesTests : RunControlHarness
{
    private AppModel Model(AgentHost host)
    {
        var model = new AppModel(host.Config, host.Log, Dispatcher.CurrentDispatcher, host);
        model.Mode = WorkspaceMode.Chat;
        return model;
    }

    private string Folder(string name)
    {
        var path = Path.Combine(Dir, name);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>Every chat selected from now on, in order.</summary>
    private static List<string?> Selections(AgentHost host)
    {
        var seen = new List<string?>();
        host.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AgentHost.SelectedId)) seen.Add(host.SelectedId);
        };
        return seen;
    }

    /// <summary>Lets the work queued on the dispatcher run (the selection followed into its mode once it is complete).</summary>
    private static Task Settle() => Task.Delay(60);

    [Fact]
    public void AChatOpenedFromAgentModeOpensInChatModeInOneStep() => Run(async host =>
    {
        var model = Model(host);
        var older = host.NewSession(null, select: false);
        host.NewSession(null, select: false); // newer: first in the list
        model.Mode = WorkspaceMode.Agent;
        var thread = host.NewAgentThread();
        await Settle();
        Assert.Equal(WorkspaceMode.Agent, model.Mode); // a thread made in Agent mode is selected a moment before it is one: no bounce
        var seen = Selections(host);
        var onTheWay = new List<bool>();
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppModel.Mode)) onTheWay.Add(model.OpeningChosenChat);
        };

        model.Reveal(older.Id); // Active Agents, the queue's Open chat

        Assert.Equal(WorkspaceMode.Chat, model.Mode);
        Assert.Equal(older.Id, host.SelectedId);
        Assert.Equal([older.Id], seen); // nothing else opened on the way
        Assert.Equal([true], onTheWay); // and the mode change knew it was on the way to a chat
        await Settle();
        Assert.Equal(WorkspaceMode.Chat, model.Mode);
        // Agent mode comes back to the thread that was showing.
        Assert.Equal(thread.Id, host.EnterAgentMode().Id);
    });

    [Fact]
    public void AnAgentThreadOpenedFromChatModeOpensInAgentModeWithoutAnEmptyThread() => Run(async host =>
    {
        var model = Model(host);
        var thread = host.NewAgentThread(select: false);
        var older = host.NewSession(null, select: false);
        host.NewSession(null, select: false); // newer: first in the list
        model.Select(older.Id);
        var seen = Selections(host);

        model.Reveal(thread.Id);

        Assert.Equal(WorkspaceMode.Agent, model.Mode);
        Assert.Equal(thread.Id, host.SelectedId);
        Assert.Equal([thread.Id], seen);
        Assert.Single(host.AgentThreads); // no new "Agent" thread on the way
        await Settle();
        Assert.Equal(WorkspaceMode.Agent, model.Mode);
        // Leaving Agent mode comes back to the chat that was showing, not to the newest one.
        host.LeaveAgentMode();
        Assert.Equal(older.Id, host.SelectedId);
    });

    [Fact]
    public void AClickOnACodeChatWhileAgentModeShowsOpensItInCodeModeAtItsOwnProject() => Run(async host =>
    {
        var one = Folder("one");
        var two = Folder("two");
        var model = Model(host);
        model.OpenProject(one, activateSession: false);
        var code = host.NewSession(two, select: false);
        Assert.True(code.IsCodeChat);
        model.Mode = WorkspaceMode.Agent;
        host.NewAgentThread();
        await Settle();
        model.Code.ShowChat = false;
        var roots = new List<string?>();
        model.Code.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(model.Code.Root)) roots.Add(model.Code.Root);
        };

        model.Select(code.Id); // the sidebar

        Assert.Equal(WorkspaceMode.Code, model.Mode);
        Assert.Equal(code.Id, host.SelectedId);
        Assert.Equal(two, model.Project);
        Assert.Equal(two, model.Code.Root);
        Assert.Equal([two], roots); // not the project that was open before it first
        Assert.True(model.Code.ShowChat); // and the chat shows beside the files
        await Settle();
        Assert.Equal(WorkspaceMode.Code, model.Mode);
    });

    [Fact]
    public void AChatWithoutAProjectClickedInAgentModeOpensInChatMode() => Run(async host =>
    {
        var model = Model(host);
        var plain = host.NewSession(null, select: false);
        model.Mode = WorkspaceMode.Agent;
        host.NewAgentThread();
        await Settle();

        model.Select(plain.Id);

        Assert.Equal(WorkspaceMode.Chat, model.Mode);
        Assert.Equal(plain.Id, host.SelectedId);
    });

    [Fact]
    public void AutomationsIsNotLeftForTheChatBehindItButAChatOpenedFromItShows() => Run(async host =>
    {
        var model = Model(host);
        var other = host.NewSession(null, select: false);
        var next = host.NewSession(null, select: false);
        var open = host.NewSession(null, select: false);
        model.Select(open.Id);
        model.Mode = WorkspaceMode.Automations;

        // The chat behind the Automations screen goes (deleted, or archived after an automation's run): the next one is opened
        // behind it, and the screen stays.
        host.DeleteSession(open.Id);
        await Settle();
        Assert.Equal(next.Id, host.SelectedId);
        Assert.Equal(WorkspaceMode.Automations, model.Mode);

        // Selected behind it by the host some other way: still Automations.
        host.SelectedId = other.Id;
        await Settle();
        Assert.Equal(WorkspaceMode.Automations, model.Mode);

        // "Open its chat" for the chat already behind it, and a click on another chat in the sidebar: they show.
        model.Reveal(other.Id);
        Assert.Equal(WorkspaceMode.Chat, model.Mode);
        Assert.Equal(other.Id, host.SelectedId);
        model.Mode = WorkspaceMode.Automations;
        model.Select(next.Id);
        Assert.Equal(WorkspaceMode.Chat, model.Mode);
        Assert.Equal(next.Id, host.SelectedId);
    });

    [Fact]
    public void AThreadTheHostOpensInChatModeMovesToAgentModeOnceItIsOne() => Run(async host =>
    {
        var model = Model(host);
        var chat = host.NewSession(null, select: false);
        model.Select(chat.Id);

        var thread = host.NewAgentThread(); // selected by the host, marked an Agent thread right after
        await WaitUntil("Agent mode", () => model.Mode == WorkspaceMode.Agent);
        Assert.Equal(thread.Id, host.SelectedId);

        // And a new chat made while Agent mode shows moves to Chat mode, where it is listed.
        var fresh = model.NewChat();
        await WaitUntil("Chat mode", () => model.Mode == WorkspaceMode.Chat);
        Assert.Equal(fresh.Id, host.SelectedId);
    });

    [Fact]
    public void ASwitchByTheModeButtonsIsNotOnTheWayToAChat() => Run(host =>
    {
        var model = Model(host);
        var onTheWay = new List<bool>();
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppModel.Mode)) onTheWay.Add(model.OpeningChosenChat);
        };
        model.Mode = WorkspaceMode.Code;
        model.Mode = WorkspaceMode.Automations;
        Assert.Equal([false, false], onTheWay);
        return Task.CompletedTask;
    });
}
