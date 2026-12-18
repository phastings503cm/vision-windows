using System.IO;
using System.Net.Http;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>What the run-control tests share: a host over a scratch folder (never the real %APPDATA%\Vision) against the fake
/// model server, a second host on the same folders for "the next launch", and the waits.</summary>
public abstract class RunControlHarness : IDisposable
{
    protected readonly string Dir = Path.Combine(Path.GetTempPath(), $"vision-runctl-{Guid.NewGuid():N}");
    protected readonly FakeModelServer Server = new();

    protected RunControlHarness()
    {
        Directory.CreateDirectory(Dir);
        Server.Reset((_, _) => new FakeReply.Text("Done.\nGOAL_COMPLETE"));
        AgentHost.QueueBusyPoll = TimeSpan.FromMilliseconds(50);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Dir, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A file still closing; the temp folder is cleaned eventually.
        }
        GC.SuppressFinalize(this);
    }

    protected AgentHost MakeHost(Action<AppConfig>? configure = null, HttpMessageHandler? handler = null)
    {
        var config = new AppConfig(Path.Combine(Dir, "settings.json"));
        if (config.ActiveProvider is null)
            config.Activate(new ProviderProfile(ProviderKind.OpenAICompat, "stub", "http://stub.test/v1", "stub-model"));
        config.Preset = PermissionPreset.FullAccess.RawValue();
        config.ComputerToolsEnabled = false;
        configure?.Invoke(config);
        return new AgentHost(config, new ConversationLog(Path.Combine(Dir, "log")), Dispatcher.CurrentDispatcher,
            queueFile: Path.Combine(Dir, "task-queue.json"),
            skillLocations: new SkillLocations(Dir, Path.Combine(Dir, "support")),
            vault: new CredentialVault(Path.Combine(Dir, "vault"), new MemoryBlobStore()),
            memory: new MemoryStore(Path.Combine(Dir, "memory")),
            // From the constructor on: "the next launch" reads back what the last one kept there (a waiting first message's files).
            attachmentsRoot: Path.Combine(Dir, "attachments"))
        {
            HttpHandlerForTesting = handler ?? Server,
            RetryPolicy = new RetryPolicy { Delay = _ => TimeSpan.FromMilliseconds(50) },
            GoalErrorBackoff = _ => TimeSpan.FromMilliseconds(50),
            // Never the PC's real sleep setting.
            KeepAwakeSetterForTesting = _ => { },
        };
    }

    /// <summary>Run a test body on a UI thread with a fresh host; whatever it left running is stopped after.</summary>
    protected void Run(Func<AgentHost, Task> body, Action<AppConfig>? configure = null) => UiThread.Run(async () =>
    {
        var host = MakeHost(configure);
        try
        {
            await body(host);
        }
        finally
        {
            host.StopAll();
            host.StopWatchingKeepAwake();
            host.WaitForSteerWrites();
            await Task.Delay(50);
        }
    });

    protected string Project()
    {
        var folder = Path.Combine(Dir, "main");
        Directory.CreateDirectory(folder);
        return folder;
    }

    protected SessionVM Chat(AgentHost host, bool select = true) => host.NewSession(Project(), select: select);

    protected static async Task WaitUntil(string what, Func<bool> condition, double seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"timed out waiting for: {what}");
            await Task.Delay(10);
        }
    }

    protected static List<string> Texts(SessionVM vm, params MessageRole[] roles) =>
        vm.Entries.OfType<MessageEntryVM>().Where(m => roles.Contains(m.Role) && m.Steering is null).Select(m => m.Text).ToList();

    /// <summary>The fake server asks for a shell command on a fresh request (a Plan only chat asks permission for it), then
    /// answers <paramref name="after"/>.</summary>
    protected static FakeReply AsksForACommand(SeenRequest seen, string after) =>
        seen.Fresh ? new FakeReply.ToolCall("run_shell_command", """{"command":"echo hi"}""") : new FakeReply.Text(after);
}
