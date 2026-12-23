using System.IO;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>Ported from KeepComputerAwakeTests.swift (Vision for macOS 0.24): "Keep computer awake" holds off sleep for as long
/// as the setting is on, separate from the hold taken while agents work, and lets go when it's turned off. On Windows both go
/// into the UI thread's one SetThreadExecutionState call; the tests watch what would be asked of Windows.</summary>
public sealed class KeepComputerAwakeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-awake-{Guid.NewGuid():N}");

    public KeepComputerAwakeTests() => Directory.CreateDirectory(_dir);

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

    private string SettingsPath => Path.Combine(_dir, "settings.json");

    private AgentHost MakeHost(List<(bool System, bool Display)> asked) =>
        new(new AppConfig(SettingsPath), new ConversationLog(Path.Combine(_dir, "log")), Dispatcher.CurrentDispatcher,
            queueFile: Path.Combine(_dir, "task-queue.json"),
            skillLocations: new SkillLocations(_dir, Path.Combine(_dir, "support")),
            vault: new CredentialVault(Path.Combine(_dir, "vault"), new MemoryBlobStore()),
            memory: new MemoryStore(Path.Combine(_dir, "memory")))
        {
            // Never the PC's real sleep setting.
            ExecutionStateSetterForTesting = (system, display) => asked.Add((system, display)),
        };

    [Fact]
    public void TheSettingTakesAndReleasesItsHold() => UiThread.Run(() =>
    {
        var asked = new List<(bool System, bool Display)>();
        var host = MakeHost(asked);
        Assert.False(host.IsHoldingComputerAwake);

        host.SetKeepComputerAwake(true);
        Assert.True(host.IsHoldingComputerAwake);
        Assert.True(host.Config.KeepComputerAwake);
        Assert.Equal((true, false), asked[^1]);

        // Asking for the display too takes it with the hold.
        host.SetKeepComputerAwake(true, display: true);
        Assert.True(host.IsHoldingComputerAwake);
        Assert.True(host.IsHoldingDisplayAwake);
        Assert.True(host.Config.KeepDisplayAwake);
        Assert.Equal((true, true), asked[^1]);

        host.SetKeepComputerAwake(false);
        Assert.False(host.IsHoldingComputerAwake);
        Assert.False(host.IsHoldingDisplayAwake);
        Assert.False(host.Config.KeepComputerAwake);
        Assert.Equal((false, false), asked[^1]);

        // Nothing changed, nothing asked.
        var count = asked.Count;
        host.ReconcileKeepComputerAwake();
        Assert.Equal(count, asked.Count);
        return Task.CompletedTask;
    });

    [Fact]
    public void WhatWindowsIsAskedFor()
    {
        Assert.Equal((true, false), AgentHost.ExecutionRequest(working: true, keepAwake: false, keepDisplay: false));
        Assert.Equal((true, false), AgentHost.ExecutionRequest(working: false, keepAwake: true, keepDisplay: false));
        Assert.Equal((true, true), AgentHost.ExecutionRequest(working: false, keepAwake: true, keepDisplay: true));
        // The display option means nothing while the setting is off.
        Assert.Equal((false, false), AgentHost.ExecutionRequest(working: false, keepAwake: false, keepDisplay: true));
        Assert.Equal((true, false), AgentHost.ExecutionRequest(working: true, keepAwake: false, keepDisplay: true));
        Assert.Equal((false, false), AgentHost.ExecutionRequest(working: false, keepAwake: false, keepDisplay: false));
    }

    /// <summary>The hold for agents at work and the setting's share one execution state: the work ending doesn't let the PC
    /// sleep while the setting is on.</summary>
    [Fact]
    public void TheSettingOutlastsTheWork() => UiThread.Run(() =>
    {
        var asked = new List<(bool System, bool Display)>();
        var host = MakeHost(asked);
        host.WatchKeepAwake();
        try
        {
            host.SetKeepComputerAwake(true, display: true);
            var chat = host.NewSession(null, select: false);
            chat.Running = true;
            host.ReconcileKeepAwake();
            Assert.True(host.IsKeepingAwake);
            Assert.Equal((true, true), asked[^1]);
            chat.Running = false;
            host.ReconcileKeepAwake();
            Assert.False(host.IsKeepingAwake);
            Assert.Equal((true, true), asked[^1]); // still up: the setting is on

            host.SetKeepComputerAwake(false);
            Assert.Equal((false, false), asked[^1]);
        }
        finally
        {
            host.StopWatchingKeepAwake();
        }
        return Task.CompletedTask;
    });

    [Fact]
    public void TheSettingsAreKeptAndUsageWaitsAreOnByDefault()
    {
        var config = new AppConfig(SettingsPath);
        Assert.False(config.KeepComputerAwake);
        Assert.False(config.KeepDisplayAwake);
        Assert.True(config.WaitOutUsageLimits);
        config.KeepComputerAwake = true;
        config.KeepDisplayAwake = true;
        config.WaitOutUsageLimits = false;
        config.SaveNow();

        var reloaded = new AppConfig(SettingsPath);
        Assert.True(reloaded.KeepComputerAwake);
        Assert.True(reloaded.KeepDisplayAwake);
        Assert.False(reloaded.WaitOutUsageLimits);
        var text = File.ReadAllText(SettingsPath);
        Assert.Contains("\"power\"", text);
        Assert.Contains("\"waitOutUsageLimits\": false", text);

        // Off again: nothing written (older builds never see the keys).
        reloaded.KeepComputerAwake = false;
        reloaded.KeepDisplayAwake = false;
        reloaded.WaitOutUsageLimits = true;
        reloaded.SaveNow();
        var after = File.ReadAllText(SettingsPath);
        Assert.DoesNotContain("\"power\"", after);
        Assert.DoesNotContain("waitOutUsageLimits", after);
    }

    [Fact]
    public void TheAwakeCommandSetsIt() => UiThread.Run(async () =>
    {
        var asked = new List<(bool System, bool Display)>();
        var host = MakeHost(asked);
        var vm = host.NewSession(null);
        host.Send("/awake display", vm.Id);
        await Task.Yield();
        Assert.True(host.Config.KeepComputerAwake);
        Assert.True(host.Config.KeepDisplayAwake);
        Assert.Equal((true, true), asked[^1]);
        host.Send("/awake off", vm.Id);
        await Task.Yield();
        Assert.False(host.Config.KeepComputerAwake);
        Assert.Equal((false, false), asked[^1]);
        Assert.Contains(vm.Entries.OfType<MessageEntryVM>(), m => m.Text.StartsWith("Keep computer awake is off", StringComparison.Ordinal));
        host.StopAll();
    });
}
