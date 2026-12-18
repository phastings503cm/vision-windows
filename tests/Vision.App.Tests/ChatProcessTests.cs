using System.IO;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>Ported from testDeletingTheChatEndsTheProcessesItStartedButStopDoesNot (PlainChatTests.swift): a background
/// process belongs to the chat that started it. The chat's own Stop leaves it running (a server the user asked for keeps
/// serving); deleting the chat, or Stop all, ends it. End to end through AgentHost against a fake model server.</summary>
public sealed class ChatProcessTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-chatproc-{Guid.NewGuid():N}");
    private readonly FakeModelServer _server = new();

    public ChatProcessTests()
    {
        Directory.CreateDirectory(_dir);
        _server.Reset((seen, _) => seen.Fresh && seen.LastUser.Contains("serve", StringComparison.Ordinal)
            ? new FakeReply.ToolCall("process_start", """{"command":"ping -n 300 127.0.0.1"}""")
            : new FakeReply.Text("Started."));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // A log file still closing; the temp folder is cleaned eventually.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private AgentHost MakeHost()
    {
        var config = new AppConfig(Path.Combine(_dir, "settings.json"));
        config.Activate(new ProviderProfile(ProviderKind.OpenAICompat, "stub", "http://stub.test/v1", "stub-model"));
        config.Preset = PermissionPreset.FullAccess.RawValue();
        config.ComputerToolsEnabled = false;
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
            await Task.Delay(20);
        }
    }

    private string Project()
    {
        var path = Path.Combine(_dir, "project");
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public void DeletingTheChatEndsTheProcessesItStartedButStopDoesNot() => UiThread.Run(async () =>
    {
        var host = MakeHost();
        var vm = host.NewSession(Project(), PermissionPreset.FullAccess);
        try
        {
            host.Send("serve", vm.Id);
            await WaitUntil("the process to start", () => ProcessManager.Shared.All(vm.Id).Count > 0);
            await WaitUntil("the turn to end", () => !vm.Running);
            var process = ProcessManager.Shared.All(vm.Id)[0];
            Assert.Equal(vm.Id, process.Owner);
            Assert.True(process.IsRunning);

            host.StopSession(vm.Id);
            await Task.Delay(300);
            Assert.True(process.IsRunning, "the chat's Stop leaves its servers running");

            host.DeleteSession(vm.Id);
            Assert.Empty(ProcessManager.Shared.All(vm.Id));
            await WaitUntil("the process to end", () => !process.IsRunning, 5);
        }
        finally
        {
            ProcessManager.Shared.StopAll(vm.Id);
            host.StopAll();
        }
    });

    [Fact]
    public void StopAllEndsTheProcessesEveryChatStarted() => UiThread.Run(async () =>
    {
        var host = MakeHost();
        var vm = host.NewSession(Project(), PermissionPreset.FullAccess);
        try
        {
            host.Send("serve", vm.Id);
            await WaitUntil("the process to start", () => ProcessManager.Shared.All(vm.Id).Count > 0);
            await WaitUntil("the turn to end", () => !vm.Running);
            var process = ProcessManager.Shared.All(vm.Id)[0];

            host.StopAll();
            Assert.Empty(ProcessManager.Shared.All(vm.Id));
            await WaitUntil("the process to end", () => !process.IsRunning, 5);
        }
        finally
        {
            ProcessManager.Shared.StopAll(vm.Id);
        }
    });
}
