using System.IO;
using System.Windows.Threading;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ModelRequestsSerial
{
    /// <summary>Cancelling every model request in flight reaches every chat in the process, so these run on their own.</summary>
    public const string Name = "Model requests (process-wide in-flight requests)";
}

/// <summary>Many chats on one server, as the app shows it: a model call waiting for a free slot says so in the status line,
/// only a long sleep counts as one, and waking from it cuts the request in flight so the chat retries at once.</summary>
[Collection(ModelRequestsSerial.Name)]
public sealed class ModelRequestsHostTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-requests-{Guid.NewGuid():N}");
    private readonly FakeModelServer _server = new();

    public ModelRequestsHostTests()
    {
        Directory.CreateDirectory(_dir);
        _server.Reset((_, _) => new FakeReply.Text("Done."));
    }

    public void Dispose()
    {
        FailoverClient.ForgetShared();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cleaned eventually.
        }
    }

    [Fact]
    public void TheStatusLineSaysWhereACallWaitsForAModelSlot()
    {
        var vm = new SessionVM("s1", "Busy server", _dir, PermissionPreset.FullAccess);
        AgentHost.ShowSlotWait(vm, 2);
        Assert.Equal("Waiting for a free model slot (2 ahead)…", vm.Activity);
        AgentHost.ShowSlotWait(vm, 0);
        Assert.Equal("Waiting for a free model slot (next in line)…", vm.Activity);
        AgentHost.ShowSlotWait(vm, null);
        Assert.Null(vm.Activity);
        // Something else in the status line is left alone when the slot comes.
        vm.Activity = "Compacting conversation…";
        AgentHost.ShowSlotWait(vm, null);
        Assert.Equal("Compacting conversation…", vm.Activity);
    }

    [Fact]
    public void OnlyALongSleepCounts()
    {
        var slept = DateTimeOffset.FromUnixTimeSeconds(1_000);
        Assert.Null(AppHealth.LongSleepDuration(null, slept.AddHours(1))); // a wake without a sleep seen first cuts nothing
        Assert.Null(AppHealth.LongSleepDuration(slept, slept.AddSeconds(20)));
        Assert.Equal(TimeSpan.FromSeconds(1_800), AppHealth.LongSleepDuration(slept, slept.AddSeconds(1_800)));
        Assert.Equal(AppHealth.LongSleep, AppHealth.LongSleepDuration(slept, slept + AppHealth.LongSleep));
    }

    private AgentHost MakeHost()
    {
        var config = new AppConfig(Path.Combine(_dir, "settings.json"));
        config.Activate(new ProviderProfile(ProviderKind.OpenAICompat, "stub", "http://stub.test/v1", "stub-model"));
        config.Preset = PermissionPreset.FullAccess.RawValue();
        config.ComputerToolsEnabled = false;
        config.MemoryEnabled = false;
        return new AgentHost(config, new ConversationLog(Path.Combine(_dir, "log")), Dispatcher.CurrentDispatcher,
            queueFile: Path.Combine(_dir, "task-queue.json"),
            skillLocations: new SkillLocations(_dir, Path.Combine(_dir, "support")),
            vault: new CredentialVault(Path.Combine(_dir, "vault"), new MemoryBlobStore()),
            memory: new MemoryStore(Path.Combine(_dir, "memory")))
        {
            HttpHandlerForTesting = _server,
            RetryPolicy = new RetryPolicy { Delay = _ => TimeSpan.FromMilliseconds(50) },
        };
    }

    private static async Task WaitUntil(string what, Func<bool> condition, double seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"timed out waiting for: {what}");
            await Task.Delay(10);
        }
    }

    private static List<string> Texts(SessionVM vm, MessageRole role) =>
        vm.Entries.OfType<MessageEntryVM>().Where(m => m.Role == role).Select(m => m.Text).ToList();

    [Fact]
    public void WakingFromALongSleepCutsTheRequestInFlightAndTheChatRetriesAtOnce() => UiThread.Run(async () =>
    {
        // The first request reaches a server that will never answer (a socket the server gave up on during the sleep).
        var never = new TaskCompletionSource();
        _server.Reset((_, index) => index == 1 ? new FakeReply.Gated(never.Task, "never") : new FakeReply.Text("Back again."));
        var host = MakeHost();
        var project = Path.Combine(_dir, "project");
        Directory.CreateDirectory(project);
        try
        {
            var vm = host.NewSession(project);
            host.Send("hi", vm.Id);
            await WaitUntil("the request to go out", () => _server.Seen.Count == 1 && ModelRequests.InFlightCount > 0);

            Assert.True(host.DidWakeFromLongSleep(TimeSpan.FromMinutes(30)) >= 1);
            await WaitUntil("the retry to answer", () => !vm.Running && Texts(vm, MessageRole.Assistant).Count > 0);
            Assert.Equal(["Back again."], Texts(vm, MessageRole.Assistant));
            Assert.Equal(2, _server.Seen.Count);
            Assert.Contains(Texts(vm, MessageRole.Notice), n => n.Contains(ModelRequests.WakeReason, StringComparison.Ordinal));
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void AChangedRequestLimitReachesTheNextTurn() => UiThread.Run(async () =>
    {
        var host = MakeHost();
        var project = Path.Combine(_dir, "project");
        Directory.CreateDirectory(project);
        try
        {
            var vm = host.NewSession(project);
            host.Send("hi", vm.Id);
            await WaitUntil("the first reply", () => !vm.Running && Texts(vm, MessageRole.Assistant).Count == 1);
            // One slot, held elsewhere: the next turn waits for it in the app and says so.
            var route = host.Config.Providers.Single(p => p.RouteId == host.Config.ActiveRoute) with { MaxParallelRequests = 1 };
            host.Config.Store(route);
            var blocker = await ModelRequestGate.Shared.AcquireAsync(route);
            host.Send("again", vm.Id);
            await WaitUntil("the wait to show", () => vm.Activity?.StartsWith(AgentHost.SlotWaitPrefix, StringComparison.Ordinal) == true);
            Assert.Single(_server.Seen);
            blocker.Dispose();
            await WaitUntil("the second reply", () => !vm.Running && Texts(vm, MessageRole.Assistant).Count == 2);
            Assert.False(vm.Activity?.StartsWith(AgentHost.SlotWaitPrefix, StringComparison.Ordinal) == true);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });
}
