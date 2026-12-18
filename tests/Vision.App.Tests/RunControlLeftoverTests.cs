using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>Run control's last pieces (Vision for macOS's forceStopSession and the sidebar): Force Stop on unattended work ends
/// the programs it started, as its own end would have; a chat's own Force Stop leaves its servers alone; and what a chat that
/// needs the user says in the sidebar.</summary>
public sealed class RunControlLeftoverTests : RunControlHarness
{
    private const string Serve = """{"command":"ping -n 300 127.0.0.1"}""";

    [Fact]
    public void ForceStopOnATaskListRunEndsTheProgramsItStarted() => Run(async host =>
    {
        Server.Reset((seen, n) => n == 1 ? new FakeReply.ToolCall("process_start", Serve) : new FakeReply.Slow(TimeSpan.FromSeconds(10), "late"));
        var vm = host.NewSession(Project(), PermissionPreset.FullAccess);
        try
        {
            var task = host.QueueAdd(vm.Id, "Serve and wait");
            host.StartQueue(vm.Id);
            await WaitUntil("the program to start", () => ProcessManager.Shared.All(vm.Id).Count > 0);
            await WaitUntil("stuck after it", () => Server.Seen.Count >= 2);
            var program = ProcessManager.Shared.All(vm.Id)[0];
            Assert.True(program.IsRunning);

            host.ForceStopSession(vm.Id);
            Assert.Empty(ProcessManager.Shared.All(vm.Id));
            await WaitUntil("the program to end", () => !program.IsRunning, 5);
            await WaitUntil("list let go", () => !host.IsQueueRunning(vm.Id) && !host.IsQueueStopping(vm.Id));
            Assert.Equal(QueueTaskStatus.Queued, host.Queue.Find(task.Id)?.Status);
        }
        finally
        {
            ProcessManager.Shared.StopAll(vm.Id);
        }
    });

    [Fact]
    public void ForceStopOnAnOrdinaryTurnLeavesItsServersRunning() => Run(async host =>
    {
        Server.Reset((seen, n) => n == 1 ? new FakeReply.ToolCall("process_start", Serve) : new FakeReply.Slow(TimeSpan.FromSeconds(10), "late"));
        var vm = host.NewSession(Project(), PermissionPreset.FullAccess);
        try
        {
            host.Send("serve it", vm.Id);
            await WaitUntil("the program to start", () => ProcessManager.Shared.All(vm.Id).Count > 0);
            await WaitUntil("stuck after it", () => Server.Seen.Count >= 2);
            var program = ProcessManager.Shared.All(vm.Id)[0];
            host.StopSession(vm.Id);
            host.ForceStopSession(vm.Id);
            Assert.False(vm.Running);
            await Task.Delay(300);
            Assert.True(program.IsRunning, "a server the user asked for keeps serving, as after Stop");
        }
        finally
        {
            ProcessManager.Shared.StopAll(vm.Id);
        }
    });

    [Fact]
    public void TheSidebarSaysWhatAChatNeeds()
    {
        Assert.Null(ChatAttention.Note(waitingForPermission: false, unseenError: false));
        Assert.Equal("Waiting for your permission", ChatAttention.Note(waitingForPermission: true, unseenError: false));
        Assert.Equal("Waiting for your permission", ChatAttention.Note(waitingForPermission: true, unseenError: true));
        Assert.Equal("A turn here ended in an error you haven't seen", ChatAttention.Note(waitingForPermission: false, unseenError: true));
        var dot = ChatAttentionConverter.Instance;
        Assert.Equal(System.Windows.Visibility.Collapsed, dot.Convert([0, false], typeof(System.Windows.Visibility), null, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(System.Windows.Visibility.Visible, dot.Convert([2, false], typeof(System.Windows.Visibility), null, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("A turn here ended in an error you haven't seen", dot.Convert([0, true], typeof(object), null, System.Globalization.CultureInfo.InvariantCulture));
    }
}
