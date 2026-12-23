using System.IO;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>Chats run until they're done (Vision for macOS 0.25): no turn cap unless Settings sets one, a cap pauses a plain turn
/// and says so but holds no goal back, a turn that stops short says so instead of looking finished, and the settings are kept
/// (settings written before they existed still load). Through AgentHost against a fake model server. (Ports of TurnEndHostTests
/// and the turn-cap parts of GoalScreenshotHostTests.)</summary>
public sealed class TurnCapHostTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-turncap-{Guid.NewGuid():N}");
    private readonly FakeModelServer _server = new();

    public TurnCapHostTests()
    {
        Directory.CreateDirectory(_dir);
        _server.Reset((_, _) => new FakeReply.Text("Done."));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A log file still closing; the temp folder is cleaned eventually.
        }
    }

    private string Project => Path.Combine(_dir, "main");
    private string SettingsFile => Path.Combine(_dir, "settings.json");

    private AgentHost MakeHost()
    {
        var config = new AppConfig(SettingsFile);
        config.Activate(new ProviderProfile(ProviderKind.OpenAICompat, "stub", "http://stub.test/v1", "stub-model"));
        config.Preset = PermissionPreset.FullAccess.RawValue();
        config.ComputerToolsEnabled = false;
        config.BrowserToolsEnabled = false;
        config.MemoryEnabled = false;
        return new AgentHost(config, new ConversationLog(Path.Combine(_dir, "log")), Dispatcher.CurrentDispatcher,
            queueFile: Path.Combine(_dir, "task-queue.json"),
            skillLocations: new SkillLocations(_dir, Path.Combine(_dir, "support")),
            vault: new CredentialVault(Path.Combine(_dir, "vault"), new MemoryBlobStore()),
            memory: new MemoryStore(Path.Combine(_dir, "memory")))
        {
            HttpHandlerForTesting = _server,
            RetryPolicy = new RetryPolicy { Delay = _ => TimeSpan.FromMilliseconds(50) },
            GoalErrorBackoff = _ => TimeSpan.FromMilliseconds(50),
            AttachmentsRootForTesting = Path.Combine(_dir, "attachments"),
        };
    }

    private void Run(Func<AgentHost, Task> body) => UiThread.Run(async () =>
    {
        Directory.CreateDirectory(Project);
        var host = MakeHost();
        host.AdoptProject(Project);
        try
        {
            await body(host);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    private static async Task WaitUntil(string what, Func<bool> condition, double seconds = 20)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"timed out waiting for: {what}");
            await Task.Delay(10);
        }
    }

    private static List<string> Notes(SessionVM vm) =>
        vm.Entries.OfType<MessageEntryVM>().Where(m => m.Role is MessageRole.Notice or MessageRole.Error).Select(m => m.Text).ToList();

    /// <summary>A step that is always new: a todo list with another item.</summary>
    private static FakeReply Step(int n) =>
        new FakeReply.ToolCall("todo_write", $$"""{"todos":[{"content":"step {{n}}","status":"in_progress"}]}""");

    [Fact]
    public void WithACapAPlainTurnPausesThereAndSaysSo() => Run(async host =>
    {
        host.Config.TurnStepCap = 5;
        _server.Reset((_, n) => Step(n));
        var vm = host.NewSession(Project);
        host.Send("do the long job", vm.Id);
        await WaitUntil("the pause", () => !vm.Running && Notes(vm).Any(n => n.StartsWith("Paused after", StringComparison.Ordinal)));

        Assert.Equal(5, _server.Seen.Count);
        Assert.Contains("Paused after 5 steps, the turn cap in Settings › General. Say “continue” to keep going, or turn the cap off there to let chats run until they're done.",
            Notes(vm));
        // It waits for the user: nothing starts by itself.
        await Task.Delay(300);
        Assert.Equal(5, _server.Seen.Count);
    });

    [Fact]
    public void ACapTurnedOffMeanwhileSaysSoInItsPause() => Run(async host =>
    {
        host.Config.TurnStepCap = 5;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.Reset((_, n) => n == 5 ? new FakeReply.Gated(release.Task, "") : Step(n));
        var vm = host.NewSession(Project);
        host.Send("do the long job", vm.Id);
        await WaitUntil("the fifth step", () => _server.Seen.Count == 5);
        host.Config.TurnStepCap = null; // applies from the next message
        release.SetResult();
        await WaitUntil("the pause", () => !vm.Running && Notes(vm).Any(n => n.StartsWith("Paused after", StringComparison.Ordinal)));
        Assert.Contains("Paused after 5 steps, the turn cap in Settings › General. It is off now: say “continue” to carry on until it's done.", Notes(vm));
    });

    [Fact]
    public void AGoalIsNotHeldToTheCap() => Run(async host =>
    {
        host.Config.TurnStepCap = 5;
        _server.Reset((_, n) => n <= 8 ? Step(n) : new FakeReply.ToolCall("goal_complete", """{"summary":"All eight done."}"""));
        var vm = host.NewSession(Project);
        host.Send("/goal do eight steps", vm.Id);
        await WaitUntil("the goal", () => !vm.Running && Notes(vm).Any(n => n.StartsWith("✅ Goal complete", StringComparison.Ordinal)));

        Assert.Contains(Notes(vm), n => n.StartsWith("✅ Goal complete after 1 round", StringComparison.Ordinal));
        Assert.DoesNotContain(Notes(vm), n => n.StartsWith("Paused after", StringComparison.Ordinal));
    });

    [Fact]
    public void ATurnThatStopsShortSaysSo() => Run(async host =>
    {
        _server.Reset((request, n) => n == 1 ? Step(1) : new FakeReply.Text("Now let me run the tests."));
        var vm = host.NewSession(Project);
        host.Send("fix it", vm.Id);
        await WaitUntil("the end", () => !vm.Running && Notes(vm).Any(n => n.Contains("Say “continue” to carry on.")));
        Assert.Contains("The agent said what it would do next but didn't do it. Say “continue” to carry on.", Notes(vm));
        // Asked to follow through twice before it gave up.
        Assert.Equal(1 + 1 + Vision.Core.FollowThrough.MaxInARow, _server.Seen.Count);
    });

    [Fact]
    public void AModelThatStopsAnsweringMidWorkSaysSo() => Run(async host =>
    {
        _server.Reset((_, n) => n == 1 ? Step(1) : new FakeReply.Text(""));
        var vm = host.NewSession(Project);
        host.Send("fix it", vm.Id);
        await WaitUntil("the end", () => !vm.Running && Notes(vm).Any(n => n.Contains("Say “continue” to carry on.")));
        Assert.Contains("The model stopped answering in the middle of the work. Say “continue” to carry on.", Notes(vm));
    });

    [Fact]
    public void TheCapAndTheOfferAreKeptAndOldSettingsStillLoad()
    {
        // Settings written before either existed: no cap, and the offer on.
        File.WriteAllText(SettingsFile, """{"preset":"workspace-write","wizardCompleted":true}""");
        var old = new AppConfig(SettingsFile);
        Assert.Null(old.TurnStepCap);
        Assert.True(old.OffersGoalScreenshots);

        old.TurnStepCap = 50;
        old.OffersGoalScreenshots = false;
        old.SaveNow();
        var text = File.ReadAllText(SettingsFile);
        Assert.Contains("\"turnStepCap\": 50", text);
        Assert.Contains("\"offersGoalScreenshots\": false", text);
        var reloaded = new AppConfig(SettingsFile);
        Assert.Equal(50, reloaded.TurnStepCap);
        Assert.False(reloaded.OffersGoalScreenshots);

        // Out of range is brought into it; off writes nothing.
        reloaded.TurnStepCap = 2;
        Assert.Equal(AppConfig.TurnStepCapMin, reloaded.TurnStepCap);
        reloaded.TurnStepCap = 1_000_000;
        Assert.Equal(AppConfig.TurnStepCapMax, reloaded.TurnStepCap);
        reloaded.TurnStepCap = null;
        reloaded.OffersGoalScreenshots = true;
        reloaded.SaveNow();
        text = File.ReadAllText(SettingsFile);
        Assert.DoesNotContain("turnStepCap", text);
        Assert.DoesNotContain("offersGoalScreenshots", text);
    }

    [Fact]
    public void TheStepLimitsFollowTheCapAndTheGoal() => Run(host =>
    {
        var vm = host.NewSession(Project);
        Assert.Equal(new AgentHost.StepLimits(30, true, 0), host.StepLimitsFor(vm)); // no cap: a checkpoint, never a stop
        host.Config.TurnStepCap = 40;
        Assert.Equal(new AgentHost.StepLimits(40, false, 0), host.StepLimitsFor(vm));
        vm.Goal = new GoalState("g", 1, DateTimeOffset.Now);
        Assert.Equal(new AgentHost.StepLimits(AgentHost.GoalRoundSteps, false, 0), host.StepLimitsFor(vm)); // rounds of 100
        vm.Goal = null;
        return Task.CompletedTask;
    });
}
