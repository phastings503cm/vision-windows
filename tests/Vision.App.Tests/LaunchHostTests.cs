using System.IO;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>An agent started from the tray launcher or a vision:// link: in its own chat, in the background, where the plan says,
/// under the permissions new chats of its kind start with. The same cases as Vision for macOS (AgentLaunchTests.swift).</summary>
public sealed class LaunchHostTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-launch-{Guid.NewGuid():N}");
    private readonly FakeModelServer _server = new();
    private readonly string _project;
    private readonly string _other;
    private readonly string? _previousHome = Environment.GetEnvironmentVariable("VISION_HOME");

    private static readonly ProviderProfile Main = new(ProviderKind.OpenAICompat, "main", "http://main.test/v1", "main-model");

    public LaunchHostTests()
    {
        // Every chat here has a project: a chat without one makes its scratch folder in the real data folder.
        _project = Path.Combine(_dir, "project");
        _other = Path.Combine(_dir, "other");
        Directory.CreateDirectory(_project);
        Directory.CreateDirectory(_other);
        // An Agent thread works in the agent's folder under AppPaths.Root, which is the real %APPDATA%\Vision unless VISION_HOME
        // points elsewhere. A test must not write there.
        Environment.SetEnvironmentVariable("VISION_HOME", Path.Combine(_dir, "home"));
        _server.Reset((_, _) => new FakeReply.Text("On it."));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("VISION_HOME", _previousHome);
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private AppConfig NewConfig(bool configured = true)
    {
        var config = new AppConfig(Path.Combine(_dir, "settings.json"));
        if (configured) config.Activate(Main);
        config.Preset = PermissionPreset.WorkspaceWrite.RawValue();
        config.ComputerToolsEnabled = false;
        return config;
    }

    private AgentHost MakeHost(AppConfig config) =>
        new(config, new ConversationLog(Path.Combine(_dir, "log")), Dispatcher.CurrentDispatcher,
            queueFile: Path.Combine(_dir, "task-queue.json"),
            skillLocations: new SkillLocations(_dir, Path.Combine(_dir, "support")),
            vault: new CredentialVault(Path.Combine(_dir, "vault"), new MemoryBlobStore()),
            memory: new MemoryStore(Path.Combine(_dir, "memory")))
        {
            HttpHandlerForTesting = _server,
            RetryPolicy = new RetryPolicy { Delay = _ => TimeSpan.FromMilliseconds(20) },
            GoalErrorBackoff = _ => TimeSpan.FromMilliseconds(20),
        };

    private void Run(Func<AgentHost, AppConfig, Task> body, bool configured = true) => UiThread.Run(async () =>
    {
        var config = NewConfig(configured);
        var host = MakeHost(config);
        try
        {
            await body(host, config);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    private static async Task WaitUntil(string what, Func<bool> condition, double seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"timed out waiting for: {what}");
            await Task.Delay(10);
        }
    }

    private static List<string> Replies(SessionVM vm) =>
        vm.Entries.OfType<MessageEntryVM>().Where(m => m.Role == MessageRole.Assistant).Select(m => m.Text).ToList();

    private static List<string> Notes(SessionVM vm) =>
        vm.Entries.OfType<MessageEntryVM>().Where(m => m.Role == MessageRole.Notice).Select(m => m.Text).ToList();

    [Fact]
    public void ACodeAgentWorksInTheBackgroundInItsProject() => Run(async (host, config) =>
    {
        config.SetPresetFor(PresetSection.Code, PermissionPreset.Plan.RawValue());
        var onScreen = host.NewSession(_project);
        var outcome = host.LaunchAgent(new AgentLaunchRequest("fix the tests", _other, AgentLaunchMode.Code, false), _project, "Started from the tray launcher.");
        Assert.True(outcome.Started, outcome.Problem);
        var vm = outcome.Session!;
        // The chat on screen stays on screen.
        Assert.Equal(onScreen.Id, host.SelectedId);
        Assert.Equal(_other, vm.WorkspacePath);
        Assert.Equal(PermissionPreset.Plan, vm.Preset);
        Assert.Contains("Started from the tray launcher.", Notes(vm));
        await WaitUntil("a reply", () => Replies(vm).Count > 0 && !vm.Running);
        Assert.Equal("fix the tests", _server.Seen[^1].LastUser);
    });

    /// <summary>An Agent thread the launcher starts works in the background: the chat on screen stays, and Agent mode still comes
    /// back to the thread the user was working in, not the one started for them.</summary>
    [Fact]
    public void AnAgentThreadWorksInTheBackgroundUnderTheAgentPermissions() => Run(async (host, config) =>
    {
        config.SetPresetFor(PresetSection.Agent, PermissionPreset.FullAccess.RawValue());
        var mine = host.NewAgentThread();
        var onScreen = host.NewSession(_project);
        var outcome = host.LaunchAgent(new AgentLaunchRequest("tidy up", null, AgentLaunchMode.Agent, false), _project, "Started from the tray launcher.");
        Assert.True(outcome.Started, outcome.Problem);
        var vm = outcome.Session!;
        Assert.True(vm.IsAgent);
        Assert.Equal(PermissionPreset.FullAccess, vm.Preset);
        Assert.Equal(onScreen.Id, host.SelectedId);
        Assert.Equal(mine.Id, host.EnterAgentMode().Id);
        await WaitUntil("a reply", () => Replies(vm).Count > 0 && !vm.Running);
        Assert.Contains(_server.Seen, r => r.LastUser.Contains("tidy up", StringComparison.Ordinal));
    });

    [Fact]
    public void NoProjectNamedMeansTheOpenOne() => Run(async (host, _) =>
    {
        var outcome = host.LaunchAgent(new AgentLaunchRequest("look around", null, null, false), _project, "Started from a vision:// link.");
        Assert.True(outcome.Started, outcome.Problem);
        Assert.Equal(_project, outcome.Session!.WorkspacePath);
        await WaitUntil("a reply", () => Replies(outcome.Session).Count > 0 && !outcome.Session.Running);
    });

    [Fact]
    public void AGoalIsSentAsAGoal() => Run(async (host, _) =>
    {
        var outcome = host.LaunchAgent(new AgentLaunchRequest("ship it", _project, AgentLaunchMode.Chat, true), null, "Started from the tray launcher.");
        Assert.True(outcome.Started, outcome.Problem);
        Assert.Equal(PermissionPreset.WorkspaceWrite, outcome.Session!.Preset);
        await WaitUntil("the goal's kickoff", () => _server.Seen.Any(r => r.KickoffOf("ship it")));
    });

    [Fact]
    public void NothingStartsWithoutAModel() => Run((host, _) =>
    {
        var before = host.Sessions.Count;
        var outcome = host.LaunchAgent(new AgentLaunchRequest("fix it", _project, AgentLaunchMode.Code, false), null, "Started from the tray launcher.");
        Assert.False(outcome.Started);
        Assert.Contains("no model set up", outcome.Problem);
        Assert.Equal(before, host.Sessions.Count);
        return Task.CompletedTask;
    }, configured: false);

    [Fact]
    public void AFolderThatWentStartsNothing() => Run((host, _) =>
    {
        var gone = Path.Combine(_dir, "gone");
        var before = host.Sessions.Count;
        var outcome = host.LaunchAgent(new AgentLaunchRequest("fix it", gone, AgentLaunchMode.Code, false), null, "Started from a vision:// link.");
        Assert.False(outcome.Started);
        Assert.Contains("doesn't exist", outcome.Problem);
        Assert.Equal(before, host.Sessions.Count);
        return Task.CompletedTask;
    });

    [Fact]
    public void EachKindStartsWithItsSectionsPermissions() => Run((host, config) =>
    {
        config.SetPresetFor(PresetSection.Code, PermissionPreset.Plan.RawValue());
        config.SetPresetFor(PresetSection.Agent, PermissionPreset.FullAccess.RawValue());
        Assert.Equal(PermissionPreset.Plan, host.LaunchPreset(AgentLaunchMode.Code));
        Assert.Equal(PermissionPreset.FullAccess, host.LaunchPreset(AgentLaunchMode.Agent));
        Assert.Equal(PermissionPreset.WorkspaceWrite, host.LaunchPreset(AgentLaunchMode.Chat));
        Assert.Equal(AgentLaunchMode.Code, AppModel.LaunchMode(WorkspaceMode.Automations));
        Assert.Equal(AgentLaunchMode.Agent, AppModel.LaunchMode(WorkspaceMode.Agent));
        Assert.Equal(AgentLaunchMode.Chat, AppModel.LaunchMode(WorkspaceMode.Chat));
        Assert.Equal(AgentLaunchMode.Code, AppModel.LaunchMode(WorkspaceMode.Code));
        return Task.CompletedTask;
    });

    /// <summary>A chat about a project, started in chat mode, is listed with the conversations; in code mode, with the code chats
    /// (Vision for macOS's history bucket).</summary>
    [Fact]
    public void AChatAboutAProjectStaysAConversation() => Run(async (host, _) =>
    {
        var chat = host.LaunchAgent(new AgentLaunchRequest("explain it", _project, AgentLaunchMode.Chat, false), null, "Started from the tray launcher.");
        Assert.True(chat.Started, chat.Problem);
        Assert.Equal(_project, chat.Session!.WorkspacePath);
        Assert.False(chat.Session.IsCodeChat);
        var code = host.LaunchAgent(new AgentLaunchRequest("fix it", _project, AgentLaunchMode.Code, false), null, "Started from the tray launcher.");
        Assert.True(code.Session!.IsCodeChat);
        await WaitUntil("both replied", () => Replies(chat.Session).Count > 0 && Replies(code.Session).Count > 0 && !chat.Session.Running && !code.Session.Running);
    });
}
