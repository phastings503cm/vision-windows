using System.IO;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.App.Views.Chat;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>Waiting out a plan's used-up usage window through the app (Vision for macOS 0.24): the chat says it is paused and
/// why, counts down to the next check, and carries on by itself once the window resets — or, with Settings › General › Usage
/// limits off, the turn ends at once.</summary>
public sealed class UsageLimitHostTests : IDisposable
{
    private const string KimiFiveHour =
        """{"error":{"type":"rate_limit_error","message":"You've reached your 5-hour usage limit. Your quota will reset when the current 5-hour window ends."}}""";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-usage-{Guid.NewGuid():N}");
    private readonly FakeModelServer _server = new();

    public UsageLimitHostTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cleaned eventually.
        }
    }

    private AgentHost MakeHost()
    {
        var config = new AppConfig(Path.Combine(_dir, "settings.json"));
        // Its own server name: a refusal here never holds another test's route.
        config.Activate(new ProviderProfile(ProviderKind.OpenAICompat, "stub", "http://usage-limit.test/v1", "stub-model"));
        config.Preset = PermissionPreset.WorkspaceWrite.RawValue();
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
        };
    }

    private static async Task WaitUntil(string what, Func<bool> condition, double seconds = 20)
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

    /// <summary>Kimi Code's 403 for a used-up five-hour window: paused, waited out (5 minutes, here not waited), carried on.</summary>
    [Fact]
    public void AUsedUpWindowPausesTheChatAndItCarriesOnByItself() => UiThread.Run(async () =>
    {
        var host = MakeHost();
        var waits = new List<TimeSpan>();
        // The engine asks for five minutes; the test records it instead of waiting.
        RequestRetry.SleepOverride = wait =>
        {
            lock (waits) waits.Add(wait);
        };
        try
        {
            _server.Reset((_, n) => n == 1 ? new FakeReply.Http(403, KimiFiveHour) : new FakeReply.Text("Picked up again."));
            var vm = host.NewSession(null);
            host.Send("keep going", vm.Id);
            await WaitUntil("done", () => !vm.Running && _server.Seen.Count >= 2);
            Assert.Contains(Texts(vm, MessageRole.Notice), t => t.StartsWith("⏸ Paused: the 5-hour usage limit is used up (HTTP 403)", StringComparison.Ordinal)
                                                               && t.Contains("picks up where it stopped as soon as the limit resets", StringComparison.Ordinal));
            Assert.Contains(vm.Entries.OfType<MessageEntryVM>(), m => m.Text.Contains("Picked up again.", StringComparison.Ordinal));
            Assert.All(waits, wait => Assert.True(wait >= RequestRetry.FiveHourProbe, wait.ToString()));
            Assert.NotEmpty(waits);
        }
        finally
        {
            RequestRetry.SleepOverride = null;
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void WithTheSettingOffTheTurnEndsAtOnce() => UiThread.Run(async () =>
    {
        var host = MakeHost();
        host.SetWaitOutUsageLimits(false);
        Assert.False(host.Config.WaitOutUsageLimits);
        try
        {
            _server.Reset((_, _) => new FakeReply.Http(403, KimiFiveHour));
            var vm = host.NewSession(null);
            host.Send("keep going", vm.Id);
            await WaitUntil("failed", () => !vm.Running && _server.Seen.Count >= 1);
            Assert.DoesNotContain(Texts(vm, MessageRole.Notice), t => t.StartsWith("⏸ Paused", StringComparison.Ordinal));
            Assert.Contains(Texts(vm, MessageRole.Error), t => t.Contains("403", StringComparison.Ordinal));
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    /// <summary>Turning the setting off reaches a chat whose engine was already built: its next turn ends at the first refusal.</summary>
    [Fact]
    public void TurningTheSettingOffReachesAChatThatAlreadyRan() => UiThread.Run(async () =>
    {
        var host = MakeHost();
        try
        {
            _server.Reset((_, _) => new FakeReply.Text("First answer."));
            var vm = host.NewSession(null);
            host.Send("hello", vm.Id);
            await WaitUntil("first turn", () => !vm.Running && _server.Seen.Count >= 1);
            Assert.True(host.HoldsEngine(vm.Id));

            host.SetWaitOutUsageLimits(false);
            Assert.False(host.HoldsEngine(vm.Id)); // rebuilt with the setting at the next turn
            _server.Reset((_, _) => new FakeReply.Http(403, KimiFiveHour));
            host.Send("keep going", vm.Id);
            await WaitUntil("failed", () => !vm.Running && _server.Seen.Count >= 1);
            Assert.Single(_server.Seen);
            Assert.DoesNotContain(Texts(vm, MessageRole.Notice), t => t.StartsWith("⏸ Paused", StringComparison.Ordinal));
            Assert.Contains(Texts(vm, MessageRole.Error), t => t.Contains("403", StringComparison.Ordinal));
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void TheWorkingLineSaysItIsPausedAndCountsDown()
    {
        var now = DateTimeOffset.Now;
        var reason = RequestRetry.Reason(LlmException.Http(429, KimiFiveHour));
        var paused = ThinkingFooter.RetryHeadline(new RetryState(1, reason, now.AddSeconds(299)), now);
        Assert.Equal($"Paused: {reason} — checking again in 4m 59s. Stop to give up.", paused);
        Assert.Equal($"Paused: {reason} — checking now. Stop to give up.", ThinkingFooter.RetryHeadline(new RetryState(1, reason, now), now));
        // Any other wait is the model not answering, with its attempt.
        var other = ThinkingFooter.RetryHeadline(new RetryState(2, "timed out", now.AddSeconds(12)), now);
        Assert.Equal("Model unavailable (timed out) — retrying in 12s · attempt 3. Stop to give up.", other);
    }

    [Fact]
    public void TheNoteSaysPausedOnlyForAUsageWindow()
    {
        var reason = RequestRetry.Reason(LlmException.Http(429, KimiFiveHour));
        Assert.StartsWith("⏸ Paused: the 5-hour usage limit is used up", AgentHost.RetryNotice(reason));
        Assert.Equal("⚠️ The model didn't answer (timed out). Retrying automatically until it's available — press Stop to give up.",
            AgentHost.RetryNotice("timed out"));
    }
}
