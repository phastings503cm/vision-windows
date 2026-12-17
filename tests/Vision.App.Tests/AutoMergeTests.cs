using System.IO;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>The project's Auto-merge switch (code mode's project status bar): kept per project folder in the settings
/// file, off by default, and what puts the merge instructions into a chat's system prompt — only while it is on, from the
/// next message after it changes.</summary>
public sealed class AutoMergeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-automerge-{Guid.NewGuid():N}");
    private readonly FakeModelServer _server = new();

    public AutoMergeTests()
    {
        Directory.CreateDirectory(_dir);
        _server.Reset((_, _) => new FakeReply.Text("Done."));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Project(string name)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private string Settings => Path.Combine(_dir, "settings.json");

    [Fact]
    public void TheSwitchIsKeptPerProjectAndOffByDefault() => UiThread.Run(() =>
    {
        var inventory = Project("inventory");
        var billing = Project("billing");
        var config = new AppConfig(Settings);
        Assert.False(config.AutoMerges(inventory));
        Assert.False(config.AutoMerges(billing));
        Assert.False(config.AutoMerges(null)); // a chat without a project never merges

        config.SetAutoMerge(inventory + Path.DirectorySeparatorChar, true); // the same folder, however it is spelled
        Assert.True(config.AutoMerges(inventory));
        Assert.False(config.AutoMerges(billing));
        config.SaveNow();

        var reloaded = new AppConfig(Settings);
        Assert.True(reloaded.AutoMerges(inventory));
        Assert.False(reloaded.AutoMerges(billing));

        reloaded.SetAutoMerge(inventory, false);
        reloaded.SaveNow();
        Assert.False(new AppConfig(Settings).AutoMerges(inventory));
        // Nothing on: nothing written.
        Assert.DoesNotContain("AutoMergeProjects", File.ReadAllText(Settings), StringComparison.Ordinal);
        return Task.CompletedTask;
    });

    private AgentHost MakeHost()
    {
        var config = new AppConfig(Settings);
        config.Activate(new ProviderProfile(ProviderKind.OpenAICompat, "stub", "http://stub.test/v1", "stub-model"));
        config.Preset = PermissionPreset.WorkspaceWrite.RawValue();
        config.ComputerToolsEnabled = false;
        config.BrowserToolsEnabled = false;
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

    [Fact]
    public void TheAgentHearsAboutMergingOnlyWhileTheSwitchIsOn() => UiThread.Run(async () =>
    {
        var project = Project("main");
        var host = MakeHost();
        host.AdoptProject(project);
        try
        {
            var vm = host.NewSession(project);
            Assert.False(host.AutoMergeOn(vm));
            host.Send("fix the stock count", vm.Id);
            await WaitUntil("first reply", () => !vm.Running && _server.Seen.Count == 1);
            Assert.DoesNotContain("--- Auto-merge ---", _server.Seen[0].System, StringComparison.Ordinal);

            // Switched on between messages: the next one carries it.
            host.Config.SetAutoMerge(project, true);
            Assert.True(host.AutoMergeOn(vm));
            host.Send("and the totals", vm.Id);
            await WaitUntil("second reply", () => !vm.Running && _server.Seen.Count == 2);
            Assert.Contains(AutoMerge.PromptSection, _server.Seen[1].System, StringComparison.Ordinal);

            // And off again.
            host.Config.SetAutoMerge(project, false);
            host.Send("thanks", vm.Id);
            await WaitUntil("third reply", () => !vm.Running && _server.Seen.Count == 3);
            Assert.DoesNotContain("--- Auto-merge ---", _server.Seen[2].System, StringComparison.Ordinal);

            // Another project's switch doesn't reach this chat, and a chat without a project never has one.
            host.Config.SetAutoMerge(Project("other"), true);
            Assert.False(host.AutoMergeOn(vm));
            Assert.False(host.AutoMergeOn(host.NewSession(null)));
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });
}
