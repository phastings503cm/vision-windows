using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.App.Views;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>The sidebar's Active Agents list: Stop All asks before it stops everything.</summary>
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
}
