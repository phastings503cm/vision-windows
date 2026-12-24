using System.IO;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>A saved route on a model its service retired moves to the replacement when the settings load, and keeps what was
/// stored under its old identity: its API key, being the primary, its project's choice, and the chats on it. Secrets stay in
/// memory and everything else in a temporary folder. The same case as RetiredModelMoveTests.swift in Vision for macOS, plus
/// the chats, which a Windows chat carries, two retired routes of one name, and the notice that says what moved.</summary>
[Collection(GuardianSerial.Name)]
public sealed class RetiredModelMoveTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-retired-{Guid.NewGuid():N}");
    private readonly bool _memoryOnly = SecretStore.UseMemoryOnly;
    /// <summary>A route name of its own, so no entry another test left in the shared memory store can match.</summary>
    private readonly string _kimiName = $"Kimi Code {Guid.NewGuid().ToString("N")[..8]}";
    private readonly FakeModelServer _server = new();

    public RetiredModelMoveTests()
    {
        Directory.CreateDirectory(_dir);
        SecretStore.UseMemoryOnly = true;
    }

    public void Dispose()
    {
        SecretStore.UseMemoryOnly = _memoryOnly;
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string SettingsPath => Path.Combine(_dir, "settings.json");
    private string Project => Path.Combine(_dir, "project");

    private ProviderProfile OldKimi => new(ProviderKind.OpenAICompat, _kimiName, "https://api.kimi.ai/coding/v1", "k3");
    private static readonly ProviderProfile OpenAi = new(ProviderKind.OpenAI, "OpenAI", "https://api.openai.com/v1", "gpt");

    /// <summary>Settings as an earlier build saved them: Kimi Code on k3 as the primary, with its key and a project that chose it.</summary>
    private void SaveOldSettings()
    {
        Directory.CreateDirectory(Project);
        var old = new AppConfig(SettingsPath);
        old.Providers.Clear();
        old.Store(OldKimi);
        old.Store(OpenAi);
        old.ActiveRoute = OldKimi.RouteId;
        old.SetApiKey("sk-test-kimi", OldKimi);
        old.RememberChoice(new ChatChoice(OldKimi.RouteId, "high"), Project);
        old.SaveNow();
    }

    private string LogFolder => Path.Combine(_dir, "log");

    private AgentHost MakeHost(AppConfig config, ConversationLog log) => new(config, log, Dispatcher.CurrentDispatcher,
        queueFile: Path.Combine(_dir, "task-queue.json"),
        skillLocations: new SkillLocations(_dir, Path.Combine(_dir, "support")),
        vault: new CredentialVault(Path.Combine(_dir, "vault"), new MemoryBlobStore()),
        memory: new MemoryStore(Path.Combine(_dir, "memory")))
    {
        HttpHandlerForTesting = _server,
        RetryPolicy = new RetryPolicy { Delay = _ => TimeSpan.FromMilliseconds(50) },
    };

    [Fact]
    public void ARouteOnARetiredModelKeepsItsKeyAndStaysThePrimary()
    {
        SaveOldSettings();
        var config = new AppConfig(SettingsPath);
        var moved = config.Providers.First(p => p.Name == _kimiName);
        Assert.Equal("k3.1-pro", moved.Model);
        // It had no window set and still has none: whether K3.1 Pro gives 256K or 1M depends on the membership, which nobody
        // said, so the server's figure counts (and the built-in table's when it gives none).
        Assert.Null(moved.ContextWindow);
        Assert.Equal(moved.RouteId, config.ActiveRoute); // still the primary
        Assert.Equal("sk-test-kimi", config.ApiKey(moved)); // its key came with it
        Assert.Equal([_kimiName, "OpenAI"], config.Providers.Select(p => p.Name)); // nothing else moved
        Assert.Equal(new ChatChoice(moved.RouteId, "high"), config.LastChoice(Project));
        Assert.Equal(moved.RouteId, config.MovedRoute(OldKimi.RouteId));
        Assert.Null(config.MovedRoute(moved.RouteId));
        Assert.Null(config.MovedRoute(OpenAi.RouteId));

        // Saved at once: the next launch reads the moved route, the primary and the project's choice as they are.
        var again = new AppConfig(SettingsPath);
        Assert.Equal("k3.1-pro", again.Providers.First(p => p.Name == _kimiName).Model);
        Assert.Equal(moved.RouteId, again.ActiveRoute);
        Assert.Equal("sk-test-kimi", again.ApiKey(moved));
        Assert.Equal(moved.RouteId, again.LastChoice(Project)!.Route);
        Assert.Equal(moved.RouteId, again.MovedRoute(OldKimi.RouteId));
    }

    /// <summary>An earlier guide saved k3 and k3-256k under one name. Both move, the second under a free name, each with its own
    /// key — whatever an earlier route of that name left in Credential Manager — its project's choice, and the primary's place.
    /// A window that was set stays.</summary>
    [Fact]
    public void TwoRetiredRoutesOfOneNameBothMoveWithTheirOwnKeys()
    {
        Directory.CreateDirectory(Project);
        var small = OldKimi with { Model = "k3-256k", ContextWindow = 262_144 };
        var old = new AppConfig(SettingsPath);
        old.Providers.Clear();
        old.Store(OldKimi);
        old.Store(small);
        old.ActiveRoute = small.RouteId;
        old.SetApiKey("sk-test-large", OldKimi);
        old.SetApiKey("sk-test-small", small);
        old.RememberChoice(new ChatChoice(small.RouteId, "low"), Project);
        old.SaveNow();
        SecretStore.Write(SecretStore.ProviderTarget($"{_kimiName} 2|k3.1-pro"), "stale");

        var config = new AppConfig(SettingsPath);
        Assert.Equal([$"{_kimiName}|k3.1-pro", $"{_kimiName} 2|k3.1-pro"], config.Providers.Select(p => p.RouteId));
        var (first, second) = (config.Providers[0], config.Providers[1]);
        Assert.Equal("sk-test-large", config.ApiKey(first));
        Assert.Equal("sk-test-small", config.ApiKey(second));
        Assert.Null(first.ContextWindow);
        Assert.Equal(262_144, second.ContextWindow);
        Assert.Equal(second.RouteId, config.ActiveRoute);
        Assert.Equal(new ChatChoice(second.RouteId, "low"), config.LastChoice(Project));
        Assert.Equal(first.RouteId, config.MovedRoute(OldKimi.RouteId));
        Assert.Equal(second.RouteId, config.MovedRoute(small.RouteId));
        Assert.Contains($"moved from k3-256k to k3.1-pro as “{_kimiName} 2”, keeping its 256K context window", config.PendingRouteNotice);

        // And so they stay.
        var again = new AppConfig(SettingsPath);
        Assert.Equal(config.Providers.Select(p => p.RouteId), again.Providers.Select(p => p.RouteId));
        Assert.Equal("sk-test-small", again.ApiKey(second));
    }

    /// <summary>What moved is said in the banner, once — however many starts it takes until somebody could read it, and only once
    /// nothing more pressing is there.</summary>
    [Fact]
    public void TheMoveIsSaidOnceAndNotForgottenBeforeItWasShown() => UiThread.Run(async () =>
    {
        SaveOldSettings();
        var notice = new AppConfig(SettingsPath).PendingRouteNotice; // a start that showed no window (--migrate-only)
        Assert.Contains($"“{_kimiName}” moved from k3 to k3.1-pro", notice);

        Directory.CreateDirectory(LogFolder);
        File.WriteAllText(Path.Combine(LogFolder, "bad.json"), "{ not a chat");
        var config = new AppConfig(SettingsPath) { ComputerToolsEnabled = false };
        Assert.Equal(notice, config.PendingRouteNotice);
        var host = MakeHost(config, new ConversationLog(LogFolder));
        try
        {
            // Chats that couldn't be read come first; closing that leaves room for the notice.
            Assert.StartsWith("1 chat couldn't be read", host.Banner);
            Assert.False(host.RouteNoticeInBanner);
            host.DismissBanner();
            Assert.Equal(notice, host.Banner);
            Assert.True(host.RouteNoticeInBanner);

            // Something else takes the banner before it was seen: it waits its turn, and that being seen isn't it being seen.
            host.Banner = "Something else";
            host.BannerSeen();
            Assert.Equal(notice, config.PendingRouteNotice);
            host.Banner = null;
            Assert.Equal(notice, host.Banner);

            // Seen: it stays up until it is closed, and that was that.
            host.BannerSeen();
            Assert.Null(config.PendingRouteNotice);
            Assert.Equal(notice, host.Banner);
            host.DismissBanner();
            Assert.Null(host.Banner);
            config.SaveNow();
            Assert.Null(new AppConfig(SettingsPath).PendingRouteNotice);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    /// <summary>Closing the notice at once counts as having read it: it doesn't pop up again.</summary>
    [Fact]
    public void ClosingTheNoticeIsEnough() => UiThread.Run(async () =>
    {
        SaveOldSettings();
        var config = new AppConfig(SettingsPath) { ComputerToolsEnabled = false };
        var host = MakeHost(config, new ConversationLog(LogFolder));
        try
        {
            Assert.True(host.RouteNoticeInBanner);
            host.DismissBanner();
            Assert.Null(host.Banner);
            Assert.Null(config.PendingRouteNotice);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    /// <summary>Settings with nothing to move have nothing to say, and write nothing about it.</summary>
    [Fact]
    public void NoMoveNoNotice()
    {
        var config = new AppConfig(SettingsPath);
        config.Providers.Clear();
        config.Store(OpenAi);
        config.SaveNow();
        Assert.Null(new AppConfig(SettingsPath).PendingRouteNotice);
        Assert.DoesNotContain("pendingRouteNotice", File.ReadAllText(SettingsPath), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A chat stored on the retired model's route follows the route to its new model: no "no longer set up", its turns
    /// go to Kimi Code as before, and its record says the new route.</summary>
    [Fact]
    public void AChatOnARetiredModelFollowsItsRoute() => UiThread.Run(async () =>
    {
        SaveOldSettings();
        var log = new ConversationLog(LogFolder);
        log.Upsert("chat-kimi", Project, "On Kimi", PermissionPreset.FullAccess.RawValue());
        log.SetChoice("chat-kimi", OldKimi.RouteId, "high");
        log.Upsert("chat-pinned", Project, "Pinned to Kimi", PermissionPreset.FullAccess.RawValue());
        log.SetPinnedRoute("chat-pinned", OldKimi.RouteId);

        var config = new AppConfig(SettingsPath);
        config.ComputerToolsEnabled = false;
        var newRoute = config.Providers.First(p => p.Name == _kimiName).RouteId;
        var host = MakeHost(config, log);
        try
        {
            var chat = host.Session("chat-kimi")!;
            Assert.Equal(newRoute, chat.RouteId);
            Assert.Equal(newRoute, host.ChatRouteId(chat));
            Assert.Equal(ThinkingLevel.High, chat.Thinking);
            Assert.Equal(1_048_576, host.ContextLimit(chat)); // the built-in table's, until the server says otherwise
            Assert.Equal(newRoute, log.Row("chat-kimi")!.Route); // written once, so the next launch has it as it is
            Assert.Equal(newRoute, host.Session("chat-pinned")!.PinnedRoute);
            Assert.Equal(newRoute, log.Row("chat-pinned")!.PinnedRoute);

            _server.Reset((_, _) => new FakeReply.Text("fine"));
            host.Send("hello", chat.Id);
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (chat.Running || !chat.Entries.OfType<MessageEntryVM>().Any(m => m.Role == MessageRole.Assistant))
            {
                if (DateTime.UtcNow > deadline) Assert.Fail("timed out waiting for the reply");
                await Task.Delay(10);
            }
            Assert.Equal("api.kimi.ai", Assert.Single(_server.Seen, r => r.Fresh).Host);
            Assert.DoesNotContain(chat.Entries.OfType<MessageEntryVM>(), m => m.Text.Contains("no longer set up", StringComparison.Ordinal));
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });
}
