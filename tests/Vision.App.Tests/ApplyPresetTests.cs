using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>Ported from ApplyPresetTests.swift (Vision for macOS 0.24): the top bar's preset applies to every chat, the ones
/// already open included — full access used to reach only new chats, so every chat already open kept asking. On Windows the
/// modes (Code, Agent, Automations) follow it again too.</summary>
public sealed class ApplyPresetTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-apply-preset-{Guid.NewGuid():N}");
    private readonly FakeModelServer _server = new();

    public ApplyPresetTests() => Directory.CreateDirectory(_dir);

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
        config.Activate(new ProviderProfile(ProviderKind.OpenAICompat, "stub", "http://apply-preset.test/v1", "stub-model"));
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

    private string Project(string name)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(path);
        return path;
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

    [Fact]
    public void FullAccessReachesChatsAlreadyOpen() => UiThread.Run(() =>
    {
        var host = MakeHost();
        var first = host.NewSession(null, select: false);
        var second = host.NewSession(null, PermissionPreset.Plan, select: false);
        Assert.Equal(PermissionPreset.WorkspaceWrite, first.Preset);
        var stamped = host.Log.Session(first.Id)!.UpdatedAt;

        host.ApplyPreset(PermissionPreset.FullAccess);

        Assert.Equal(PermissionPreset.FullAccess, first.Preset);
        Assert.Equal(PermissionPreset.FullAccess, second.Preset);
        Assert.Equal(PermissionPreset.FullAccess, host.Config.AsPreset);
        // Saved with each chat, so a relaunch keeps it — without moving the chat in the sidebar.
        Assert.Equal(PermissionPreset.FullAccess.RawValue(), host.Log.Session(first.Id)?.Preset);
        Assert.Equal(stamped, host.Log.Session(first.Id)!.UpdatedAt);
        // And new chats start with it.
        Assert.Equal(PermissionPreset.FullAccess, host.NewSession(null, select: false).Preset);
        host.StopAll();
        return Task.CompletedTask;
    });

    [Fact]
    public void OtherPresetsApplyEverywhereToo() => UiThread.Run(() =>
    {
        var host = MakeHost();
        var chat = host.NewSession(null, select: false);
        host.ApplyPreset(PermissionPreset.FullAccess);
        host.ApplyPreset(PermissionPreset.Plan);
        Assert.Equal(PermissionPreset.Plan, chat.Preset);
        Assert.Equal(PermissionPreset.Plan, host.Config.AsPreset);
        host.StopAll();
        return Task.CompletedTask;
    });

    /// <summary>"Every chat" includes the modes: one left on its own preset would bring the asking back in its new chats.</summary>
    [Fact]
    public void EveryModeFollowsTheChoiceAgain() => UiThread.Run(() =>
    {
        var host = MakeHost();
        host.Config.SetPresetFor(PresetSection.Code, PermissionPreset.Plan.RawValue());
        host.Config.SetPresetFor(PresetSection.Agent, PermissionPreset.WorkspaceWrite.RawValue());
        host.ApplyPreset(PermissionPreset.FullAccess);
        foreach (var section in PresetSections.All)
        {
            Assert.Equal(PresetSections.Inherit, host.Config.RawPresetFor(section));
            Assert.Equal(PermissionPreset.FullAccess, host.Config.PresetFor(section));
        }
        // A mode can still be set apart afterwards.
        host.Config.SetPresetFor(PresetSection.Automations, PermissionPreset.WorkspaceWrite.RawValue());
        Assert.Equal(PermissionPreset.WorkspaceWrite, host.Config.PresetFor(PresetSection.Automations));
        host.StopAll();
        return Task.CompletedTask;
    });

    [Fact]
    public void FullAccessClearsQuestionsAlreadyShowing() => UiThread.Run(() =>
    {
        var host = MakeHost();
        var chat = host.NewSession(null, select: false);
        chat.PendingGates.Add(new GateVM("g1", "run_shell_command", "rm -rf build"));
        host.ApplyPreset(PermissionPreset.FullAccess);
        Assert.Empty(chat.PendingGates);
        host.StopAll();
        return Task.CompletedTask;
    });

    /// <summary>One chat moved to full access on its own (the top bar's "Move this chat to …") stops asking too: the question it
    /// was waiting on is answered yes. Another chat's question still waits.</summary>
    [Fact]
    public void MovingOneChatToFullAccessAnswersItsWaitingQuestion() => UiThread.Run(() =>
    {
        var host = MakeHost();
        var moved = host.NewSession(null, select: false);
        var other = host.NewSession(null, select: false);
        moved.PendingGates.Add(new GateVM("g1", "run_shell_command", "rm -rf build"));
        other.PendingGates.Add(new GateVM("g2", "run_shell_command", "rm -rf dist"));
        host.SetSessionPreset(moved, PermissionPreset.FullAccess);
        Assert.Empty(moved.PendingGates);
        Assert.Single(other.PendingGates);
        // Any other preset leaves a waiting question alone.
        host.SetSessionPreset(other, PermissionPreset.Plan);
        Assert.Single(other.PendingGates);
        host.StopAll();
        return Task.CompletedTask;
    });

    /// <summary>A turn stalled on a question carries on when the chat is switched to full access: the question is answered yes,
    /// and the write it asked about happens.</summary>
    [Fact]
    public void SwitchingToFullAccessAnswersAWaitingQuestionYes() => UiThread.Run(async () =>
    {
        var host = MakeHost();
        var outside = Path.Combine(Project("elsewhere"), "note.txt");
        _server.Reset((_, n) => n == 1
            ? new FakeReply.ToolCall("write_file", JsonSerializer.Serialize(new { file_path = outside, content = "hi" }))
            : new FakeReply.Text("Wrote it."));
        var vm = host.NewSession(Project("main"));
        try
        {
            host.Send("write the note", vm.Id);
            await WaitUntil("asked", () => vm.PendingGates.Count > 0);
            Assert.StartsWith("Write outside the project", vm.PendingGates[0].Detail);

            host.ApplyPreset(PermissionPreset.FullAccess);

            await WaitUntil("done", () => !vm.Running && _server.Seen.Count >= 2);
            Assert.Empty(vm.PendingGates);
            Assert.Equal("hi", File.ReadAllText(outside));

            // The next turn's questions don't reach the user at all.
            var again = Path.Combine(Project("elsewhere"), "again.txt");
            _server.Reset((_, n) => n == 1
                ? new FakeReply.ToolCall("write_file", JsonSerializer.Serialize(new { file_path = again, content = "again" }))
                : new FakeReply.Text("Done."));
            host.Send("and another", vm.Id);
            await WaitUntil("second turn", () => !vm.Running && _server.Seen.Count >= 2);
            Assert.Equal("again", File.ReadAllText(again));
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });
}
