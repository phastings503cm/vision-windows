using System.IO;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>A saved route on a model its service retired moves to the replacement when the settings load, and keeps what was
/// stored under its old identity: its API key, being the primary, its project's choice, and the chats on it. Secrets stay in
/// memory and everything else in a temporary folder. The same case as RetiredModelMoveTests.swift in Vision for macOS, plus
/// the chats, which a Windows chat carries.</summary>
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

    [Fact]
    public void ARouteOnARetiredModelKeepsItsKeyAndStaysThePrimary()
    {
        SaveOldSettings();
        var config = new AppConfig(SettingsPath);
        var moved = config.Providers.First(p => p.Name == _kimiName);
        Assert.Equal("k3.1-pro", moved.Model);
        Assert.Equal(1_048_576, moved.ContextWindow); // the replacement's window, as the plan guide would save it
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

    /// <summary>A chat stored on the retired model's route follows the route to its new model: no "no longer set up", its turns
    /// go to Kimi Code as before, and its record says the new route.</summary>
    [Fact]
    public void AChatOnARetiredModelFollowsItsRoute() => UiThread.Run(async () =>
    {
        SaveOldSettings();
        var log = new ConversationLog(Path.Combine(_dir, "log"));
        log.Upsert("chat-kimi", Project, "On Kimi", PermissionPreset.FullAccess.RawValue());
        log.SetChoice("chat-kimi", OldKimi.RouteId, "high");
        log.Upsert("chat-pinned", Project, "Pinned to Kimi", PermissionPreset.FullAccess.RawValue());
        log.SetPinnedRoute("chat-pinned", OldKimi.RouteId);

        var config = new AppConfig(SettingsPath);
        config.ComputerToolsEnabled = false;
        var newRoute = config.Providers.First(p => p.Name == _kimiName).RouteId;
        var host = new AgentHost(config, log, Dispatcher.CurrentDispatcher,
            queueFile: Path.Combine(_dir, "task-queue.json"),
            skillLocations: new SkillLocations(_dir, Path.Combine(_dir, "support")),
            vault: new CredentialVault(Path.Combine(_dir, "vault"), new MemoryBlobStore()),
            memory: new MemoryStore(Path.Combine(_dir, "memory")))
        {
            HttpHandlerForTesting = _server,
            RetryPolicy = new RetryPolicy { Delay = _ => TimeSpan.FromMilliseconds(50) },
        };
        try
        {
            var chat = host.Session("chat-kimi")!;
            Assert.Equal(newRoute, chat.RouteId);
            Assert.Equal(newRoute, host.ChatRouteId(chat));
            Assert.Equal(ThinkingLevel.High, chat.Thinking);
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
