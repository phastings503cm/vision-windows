using System.IO;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>ElevenLabs and Meshy in the app: their keys go to the secret store and nowhere else, a chat is offered (and told
/// about) an integration's tool exactly while its key is saved, and the shield masks a key that turns up in a chat. Vision for
/// macOS's IntegrationsHostTests. Every config here keeps its keys in a store of its own, never Credential Manager.</summary>
public sealed class IntegrationsHostTests : IDisposable
{
    private const string MeshyKey = "msy_host_test_0123456789";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-integrations-host-{Guid.NewGuid():N}");
    private readonly MemoryCredentialStore _secrets = new();
    private readonly FakeModelServer _server = new();

    public IntegrationsHostTests()
    {
        Directory.CreateDirectory(_dir);
        _server.Reset((_, _) => new FakeReply.Text("Done."));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Settings => Path.Combine(_dir, "settings.json");

    private AppConfig Config() => new(Settings) { IntegrationKeys = new IntegrationKeys(_secrets) };

    [Fact]
    public void AKeyIsKeptInTheSecretStoreOnlyAndSurvivesARelaunch() => UiThread.Run(() =>
    {
        var config = Config();
        Assert.Empty(config.ConfiguredIntegrations);
        Integration? changed = null;
        config.IntegrationsChanged += integration => changed = integration;
        Assert.Null(config.SetIntegrationKey(MeshyKey, Integration.Meshy));
        Assert.Equal(Integration.Meshy, changed);
        Assert.Equal([Integration.Meshy], config.ConfiguredIntegrations);
        Assert.Equal(MeshyKey, _secrets.Read("Vision/integrations/meshy")?.Secret);
        Assert.Contains(MeshyKey, config.IntegrationSecrets);

        config.SaveNow();
        Assert.DoesNotContain(MeshyKey, File.ReadAllText(Settings), StringComparison.Ordinal); // never in the settings file

        var again = Config();
        Assert.Equal([Integration.Meshy], again.ConfiguredIntegrations); // read back from the secret store at launch
        Assert.Null(again.SetIntegrationKey(null, Integration.Meshy));
        Assert.Empty(again.ConfiguredIntegrations);
        Assert.Empty(again.IntegrationSecrets);
        Assert.Null(_secrets.Read("Vision/integrations/meshy"));
        return Task.CompletedTask;
    });

    private AgentHost MakeHost()
    {
        var config = Config();
        config.Activate(new ProviderProfile(ProviderKind.OpenAICompat, "stub", "http://stub.test/v1", "stub-model"));
        config.Preset = PermissionPreset.WorkspaceWrite.RawValue();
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

    private string Project(string name)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public void AChatIsToldAboutAnIntegrationOnlyWhileItsKeyIsSaved() => UiThread.Run(async () =>
    {
        var project = Project("project");
        var host = MakeHost();
        host.AdoptProject(project);
        try
        {
            var vm = host.NewSession(project);
            host.Send("hi", vm.Id);
            await WaitUntil("first reply", () => !vm.Running && _server.Seen.Count == 1);
            Assert.DoesNotContain("--- Integrations ---", _server.Seen[0].System, StringComparison.Ordinal); // no keys, no integration tools
            Assert.DoesNotContain("meshy_generate_3d", _server.Seen[0].Tools);

            // Saved between messages: the next one is built with the Meshy tool.
            host.Config.SetIntegrationKey(MeshyKey, Integration.Meshy);
            host.Send("make me a chest", vm.Id);
            await WaitUntil("second reply", () => !vm.Running && _server.Seen.Count == 2);
            Assert.Contains("--- Integrations ---", _server.Seen[1].System, StringComparison.Ordinal);
            Assert.Contains("meshy_generate_3d", _server.Seen[1].System, StringComparison.Ordinal);
            Assert.DoesNotContain("elevenlabs_speech", _server.Seen[1].System, StringComparison.Ordinal);
            Assert.Contains("meshy_generate_3d", _server.Seen[1].Tools);
            Assert.DoesNotContain("elevenlabs_speech", _server.Seen[1].Tools);
            // The key is never sent to the model.
            Assert.DoesNotContain(_server.Seen, seen => seen.Messages.Any(m => (m.Content ?? "").Contains(MeshyKey, StringComparison.Ordinal)));

            // Removing the key takes the tool away.
            host.Config.SetIntegrationKey(null, Integration.Meshy);
            host.Send("never mind", vm.Id);
            await WaitUntil("third reply", () => !vm.Running && _server.Seen.Count == 3);
            Assert.DoesNotContain("meshy_generate_3d", _server.Seen[2].System, StringComparison.Ordinal);
            Assert.DoesNotContain("meshy_generate_3d", _server.Seen[2].Tools);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void TheShieldMasksAKeyPastedIntoAChat() => UiThread.Run(async () =>
    {
        var project = Project("shielded");
        var host = MakeHost();
        host.AdoptProject(project);
        // With the switch off, only secrets are masked: the vault's, and the integrations' keys.
        host.Config.Privacy = host.Config.Privacy with { Mask = false };
        host.Config.SetIntegrationKey(MeshyKey, Integration.Meshy);
        try
        {
            var vm = host.NewSession(project);
            host.Send($"my Meshy key is {MeshyKey}, is it right?", vm.Id);
            await WaitUntil("reply", () => !vm.Running && _server.Seen.Count == 1);
            Assert.DoesNotContain(MeshyKey, _server.Seen[0].AllUserText, StringComparison.Ordinal);
            Assert.Contains("my Meshy key is", _server.Seen[0].LastUser, StringComparison.Ordinal);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });
}
