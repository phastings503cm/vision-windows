using System.IO;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>Permissions by mode: Code, Agent mode and Automations may each be set apart from the preset new chats
/// start with, and every one of them follows the default until it is.</summary>
public sealed class SectionPresetTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-presets-{Guid.NewGuid():N}");

    private readonly string? _previousHome = Environment.GetEnvironmentVariable("VISION_HOME");

    public SectionPresetTests()
    {
        Directory.CreateDirectory(_dir);
        // Entering Agent mode makes the agent's scratch folder under AppPaths.Root, which is the real
        // %APPDATA%\Vision unless VISION_HOME points elsewhere. A test must not write there.
        Environment.SetEnvironmentVariable("VISION_HOME", Path.Combine(_dir, "home"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("VISION_HOME", _previousHome);
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string SettingsPath => Path.Combine(_dir, "settings.json");

    private AgentHost Host(AppConfig config) => new(config, new ConversationLog(Path.Combine(_dir, "log")),
        Dispatcher.CurrentDispatcher, queueFile: Path.Combine(_dir, "task-queue.json"),
        skillLocations: new SkillLocations(_dir, Path.Combine(_dir, "support")),
        vault: new CredentialVault(Path.Combine(_dir, "vault"), new MemoryBlobStore()),
        memory: new MemoryStore(Path.Combine(_dir, "memory")));

    [Fact]
    public void EveryModeFollowsTheDefaultUntilItIsSetApart()
    {
        var config = new AppConfig(SettingsPath) { Preset = PermissionPreset.WorkspaceWrite.RawValue() };
        foreach (var section in PresetSections.All)
            Assert.Equal(PermissionPreset.WorkspaceWrite, config.PresetFor(section));

        // A single choice still governs everything.
        config.Preset = PermissionPreset.FullAccess.RawValue();
        foreach (var section in PresetSections.All)
            Assert.Equal(PermissionPreset.FullAccess, config.PresetFor(section));

        Assert.Equal(PresetSections.Inherit, config.RawPresetFor(PresetSection.Agent));
    }

    [Fact]
    public void AnUnwatchedRunCanBeGivenFullAccessWhileTheRestOfTheAppStaysConfined()
    {
        var config = new AppConfig(SettingsPath) { Preset = PermissionPreset.WorkspaceWrite.RawValue() };

        config.SetPresetFor(PresetSection.Automations, PermissionPreset.FullAccess.RawValue());
        config.SetPresetFor(PresetSection.Agent, PermissionPreset.FullAccess.RawValue());

        Assert.Equal(PermissionPreset.FullAccess, config.PresetFor(PresetSection.Automations));
        Assert.Equal(PermissionPreset.FullAccess, config.PresetFor(PresetSection.Agent));
        Assert.Equal(PermissionPreset.WorkspaceWrite, config.PresetFor(PresetSection.Code));
        Assert.Equal(PermissionPreset.WorkspaceWrite, config.AsPreset);

        // And back to following the default.
        config.SetPresetFor(PresetSection.Agent, PresetSections.Inherit);
        Assert.Equal(PermissionPreset.WorkspaceWrite, config.PresetFor(PresetSection.Agent));
    }

    [Fact]
    public void TheChoiceIsRememberedAndSurvivesARestart()
    {
        var config = new AppConfig(SettingsPath);
        config.SetPresetFor(PresetSection.Code, PermissionPreset.Plan.RawValue());
        config.SetPresetFor(PresetSection.Automations, PermissionPreset.FullAccess.RawValue());

        var reloaded = new AppConfig(SettingsPath);
        Assert.Equal(PermissionPreset.Plan, reloaded.PresetFor(PresetSection.Code));
        Assert.Equal(PermissionPreset.FullAccess, reloaded.PresetFor(PresetSection.Automations));
        Assert.Equal(PresetSections.Inherit, reloaded.RawPresetFor(PresetSection.Agent));
    }

    [Fact]
    public void AnOlderSettingsFileWithNoModeChoicesFollowsTheDefault()
    {
        File.WriteAllText(SettingsPath, """{ "preset": "fullAccess", "wizardCompleted": true }""");
        var config = new AppConfig(SettingsPath);
        Assert.Equal(PermissionPreset.FullAccess, config.AsPreset);
        foreach (var section in PresetSections.All)
            Assert.Equal(PermissionPreset.FullAccess, config.PresetFor(section));
    }

    [Fact]
    public void ADamagedModeChoiceFallsBackToTheDefaultRatherThanFailing()
    {
        File.WriteAllText(SettingsPath,
            """{ "preset": "workspaceWrite", "agentPreset": "nonsense", "codePreset": "", "automationsPreset": null }""");
        var config = new AppConfig(SettingsPath);
        foreach (var section in PresetSections.All)
        {
            Assert.Equal(PresetSections.Inherit, config.RawPresetFor(section));
            Assert.Equal(PermissionPreset.WorkspaceWrite, config.PresetFor(section));
        }
    }

    /// <summary>The bug this guards: an Agent thread created before the mode was given full access was reused forever,
    /// so the choice never reached the one thread the user actually works in.</summary>
    [Fact]
    public void AnAgentThreadMadeEarlierPicksUpTheModePresetWhenItIsEntered() => UiThread.Run(() =>
    {
        var config = new AppConfig(SettingsPath) { Preset = PermissionPreset.WorkspaceWrite.RawValue() };
        var host = Host(config);

        // The thread as it was made, while the mode still followed the default.
        var thread = host.NewAgentThread();
        Assert.Equal(PermissionPreset.WorkspaceWrite, thread.Preset);

        // The user grants the mode full access, then comes back to that same thread.
        config.SetPresetFor(PresetSection.Agent, PermissionPreset.FullAccess.RawValue());
        var entered = host.EnterAgentMode();

        Assert.Equal(thread.Id, entered.Id);
        Assert.Equal(PermissionPreset.FullAccess, entered.Preset);

        // And the tools follow, which is the point: no approval nobody is there to give.
        var policy = new PermissionPolicy(entered.Preset, thread.WorkspacePath);
        Assert.Equal(PermissionVerdict.Proceed, policy.CheckWrite(Path.Combine(_dir, "outside.txt")).Verdict);
        return Task.CompletedTask;
    });

    /// <summary>Entering Agent mode is how the user gets back to their thread; a thread made before the mode was given
    /// full access must not keep asking for approval nobody is present to give.</summary>
    [Fact]
    public void EnteringAgentModeAgainKeepsTheThreadAndMovesItToTheModePreset() => UiThread.Run(() =>
    {
        var config = new AppConfig(SettingsPath) { Preset = PermissionPreset.WorkspaceWrite.RawValue() };
        var host = Host(config);
        config.SetPresetFor(PresetSection.Agent, PermissionPreset.FullAccess.RawValue());

        // A brand-new thread already has it.
        var first = host.NewAgentThread();
        Assert.Equal(PermissionPreset.FullAccess, first.Preset);

        // A thread that predates the choice (as if made before) is brought into line on the way in.
        first.Preset = PermissionPreset.WorkspaceWrite;
        var again = host.EnterAgentMode();
        Assert.Equal(first.Id, again.Id);
        Assert.Equal(PermissionPreset.FullAccess, again.Preset);

        // Going back to inherit returns the thread to the default too, so the choice stays reversible.
        config.SetPresetFor(PresetSection.Agent, PresetSections.Inherit);
        var third = host.EnterAgentMode();
        Assert.Equal(PermissionPreset.WorkspaceWrite, third.Preset);
        return Task.CompletedTask;
    });

    /// <summary>The Active Agents list opens an Agent thread straight into Agent mode, the way the mode's button comes in:
    /// leaving goes back to the chat that was open (not the newest), and the thread carries the mode's preset.</summary>
    [Fact]
    public void OpeningAnAgentThreadFromActiveAgentsEntersTheModeLikeItsButton() => UiThread.Run(() =>
    {
        var project = Path.Combine(_dir, "project");
        Directory.CreateDirectory(project);
        var config = new AppConfig(SettingsPath) { Preset = PermissionPreset.WorkspaceWrite.RawValue() };
        var host = Host(config);
        var chat = host.NewSession(project);
        var thread = host.NewAgentThread();
        host.NewAgentThread();
        host.NewSession(project); // the newest chat, which is not the one open
        host.SelectedId = chat.Id;
        config.SetPresetFor(PresetSection.Agent, PermissionPreset.FullAccess.RawValue());

        Assert.Same(thread, host.EnterAgentMode(thread));
        Assert.Equal(thread.Id, host.SelectedId);
        Assert.Equal(PermissionPreset.FullAccess, thread.Preset);

        host.LeaveAgentMode();
        Assert.Equal(chat.Id, host.SelectedId);
        // And the mode's button comes back to the thread that was opened.
        Assert.Equal(thread.Id, host.EnterAgentMode().Id);
        return Task.CompletedTask;
    });

    [Fact]
    public void MovingAChatToFullAccessChangesWhatItsToolsMayDo() => UiThread.Run(() =>
    {
        var project = Path.Combine(_dir, "project");
        Directory.CreateDirectory(project);
        var config = new AppConfig(SettingsPath);
        config.Preset = PermissionPreset.WorkspaceWrite.RawValue();
        var host = new AgentHost(config, new ConversationLog(Path.Combine(_dir, "log")), Dispatcher.CurrentDispatcher,
            queueFile: Path.Combine(_dir, "task-queue.json"),
            skillLocations: new SkillLocations(_dir, Path.Combine(_dir, "support")),
            vault: new CredentialVault(Path.Combine(_dir, "vault"), new MemoryBlobStore()),
            memory: new MemoryStore(Path.Combine(_dir, "memory")));

        var chat = host.NewSession(project);
        Assert.Equal(PermissionPreset.WorkspaceWrite, chat.Preset);

        // Confined: a write outside the project asks, and so does a command that changes things.
        var confined = new PermissionPolicy(chat.Preset, project);
        var outside = Path.Combine(_dir, "elsewhere.txt");
        Assert.Equal(PermissionVerdict.Ask, confined.CheckWrite(outside).Verdict);
        Assert.Equal(PermissionVerdict.Ask, confined.CheckShell("Remove-Item C:\\temp\\x -Force").Verdict);

        host.SetSessionPreset(chat, PermissionPreset.FullAccess);

        Assert.Equal(PermissionPreset.FullAccess, chat.Preset);
        var open = new PermissionPolicy(chat.Preset, project);
        Assert.Equal(PermissionVerdict.Proceed, open.CheckWrite(outside).Verdict);
        Assert.Equal(PermissionVerdict.Proceed, open.CheckShell("Remove-Item C:\\temp\\x -Force").Verdict);
        // Driving the machine needs no approval either, which is the whole point of an unattended run.
        Assert.Equal(PermissionVerdict.Proceed, open.CheckComputer(ComputerAccess.Control).Verdict);

        // And it was said in the chat, and kept.
        Assert.Contains(chat.Entries, e => e is MessageEntryVM { Text: var text }
                                        && text.Contains("Full access", StringComparison.Ordinal));
        return Task.CompletedTask;
    });
}
