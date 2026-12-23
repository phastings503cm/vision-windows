using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.App.Views;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>The sidebar's Active Agents list: Stop All asks before it stops everything, and a row opens its chat, and is stopped,
/// without a mouse.</summary>
public sealed class ActiveAgentsPanelTests : RunControlHarness
{
    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T found) yield return found;
            foreach (var inner in All<T>(child)) yield return inner;
        }
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    [Fact]
    public void StopAllAsksFirstFoldedAndUnfolded() => Run(async host =>
    {
        Server.Reset((_, _) => new FakeReply.Slow(TimeSpan.FromSeconds(20), "Done."));
        host.Config.SidebarActiveAgentsCollapsed = true;
        var asked = new List<int>();
        var answer = false;
        var panel = new ActiveAgentsPanel(new AppModel(host.Config, host.Log, Dispatcher.CurrentDispatcher, host))
        {
            ConfirmStopAll = count =>
            {
                asked.Add(count);
                return answer;
            },
        };
        Button StopAll() => Assert.Single(All<Button>(panel), b => Equals(b.ToolTip, ActiveAgentsPanel.StopAllTooltip) && b.Visibility == Visibility.Visible);

        // Nothing is working: nothing would be lost, so nothing is asked.
        panel.StopAllAsking();
        Assert.Empty(asked);

        var vm = Chat(host, select: false);
        host.Send("work", vm.Id);
        await WaitUntil("running", () => vm.Running);
        panel.Refresh();
        Click(StopAll());
        Assert.Equal([1], asked);
        Assert.True(vm.Running); // Cancel stops nothing

        host.Config.SidebarActiveAgentsCollapsed = false;
        panel.Refresh();
        Click(StopAll());
        Assert.Equal([1, 1], asked);
        Assert.True(vm.Running);

        answer = true;
        Click(StopAll());
        Assert.Equal([1, 1, 1], asked);
        await WaitUntil("stopped", () => !vm.Running);
    });

    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_000);

    private static ActiveAgent Agent(ActiveAgentStop? stop) => new("c1", ActiveAgentGroup.Code, "Fix the tests", "c1") { Stop = stop };

    /// <summary>A key as the keyboard sends it to the focused <paramref name="target"/>; whether anything took it.</summary>
    private static bool Press(UIElement target, Key key)
    {
        using var source = new HwndSource(new HwndSourceParameters("keys") { WindowStyle = 0 });
        var pressed = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key) { RoutedEvent = Keyboard.KeyDownEvent };
        target.RaiseEvent(pressed);
        return pressed.Handled;
    }

    [Fact]
    public void ARowOpensItsChatFromTheKeyboard() => UiThread.Run(async () =>
    {
        var opened = new List<string>();
        var stopped = new List<string>();
        var row = new ActiveAgentRow(Agent(new ActiveAgentStop.Session("c1")), Now, a => stopped.Add(a.Title), a => opened.Add(a.Title));
        Assert.True(row.Focusable);
        Assert.True(KeyboardNavigation.GetIsTabStop(row));
        Assert.True(Press(row, Key.Enter));
        Assert.True(Press(row, Key.Space));
        Assert.Equal(["Fix the tests", "Fix the tests"], opened);
        Assert.False(Press(row, Key.A));

        // Its stop button's Enter stops it, and opens nothing.
        var stop = Assert.Single(All<Button>(row));
        Assert.True(Press(stop, Key.Enter));
        Assert.Equal(["Fix the tests"], stopped);
        Assert.Equal(2, opened.Count);

        // A screen reader finds a button named for the agent, and presses it: the agent as it is now.
        row.Update(Agent(new ActiveAgentStop.Session("c1")) with { Title = "Fix the build" }, Now, textChanged: true);
        var peer = UIElementAutomationPeer.CreatePeerForElement(row);
        Assert.Equal(AutomationControlType.Button, peer.GetAutomationControlType());
        Assert.Equal("Fix the build", peer.GetName());
        Assert.IsAssignableFrom<IInvokeProvider>(peer.GetPattern(PatternInterface.Invoke)).Invoke();
        await WaitUntil("opened", () => opened.Count == 3);
        Assert.Equal("Fix the build", opened[^1]);
    });

    [Fact]
    public void ARowsMenuOpensAndStopsIt() => UiThread.Run(() =>
    {
        var opened = 0;
        var stopped = 0;
        List<MenuItem> Menu(ActiveAgentStop? stop) =>
            new ActiveAgentRow(Agent(stop), Now, _ => stopped++, _ => opened++).ContextMenu!.Items.OfType<MenuItem>().ToList();

        var menu = Menu(new ActiveAgentStop.Session("c1"));
        Assert.Equal(["Open Chat", "Stop Agent"], menu.Select(i => (string)i.Header));
        menu[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Equal((1, 0), (opened, stopped));
        menu[1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Equal((1, 1), (opened, stopped));

        Assert.Equal(["Open Chat", "Stop Task List"], Menu(new ActiveAgentStop.Queue("c1")).Select(i => (string)i.Header));
        Assert.Equal(["Open Chat", "Stop Background Agent"], Menu(new ActiveAgentStop.BackgroundJob("c1", "j1")).Select(i => (string)i.Header));
        // A foreground subagent stops with its chat's turn, not on its own.
        Assert.Equal(["Open Chat"], Menu(null).Select(i => (string)i.Header));
        return Task.CompletedTask;
    });
}
