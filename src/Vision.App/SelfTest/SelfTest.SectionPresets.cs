using System.IO;
using Vision.App.Model;
using Vision.App.Views;
using Vision.Core;

namespace Vision.App;

// MARK: - Permissions by mode
//
// Code, Agent mode and Automations may each be given a preset of their own, and the top bar's permission menu sets it.
// The check here is the consequence rather than the click: a chat moved to full access may write outside its project and
// run a command that changes things without asking, and the notice in the chat says so.

public sealed partial class SelfTest
{
    private async Task PrepareSectionPresets(MainWindow window, AppModel model)
    {
        var original = model.Config.AgentPreset;

        // Inherit is the resting state: every mode follows the default.
        model.Config.SetPresetFor(PresetSection.Code, PresetSections.Inherit);
        model.Config.SetPresetFor(PresetSection.Agent, PresetSections.Inherit);
        model.Config.SetPresetFor(PresetSection.Automations, PresetSections.Inherit);
        var defaultPreset = model.Config.AsPreset;
        Note($"section presets inherit: code={model.Config.PresetFor(PresetSection.Code).RawValue()}, "
             + $"agent={model.Config.PresetFor(PresetSection.Agent).RawValue()}, "
             + $"automations={model.Config.PresetFor(PresetSection.Automations).RawValue()} "
             + $"(default {defaultPreset.RawValue()})");

        // Agent mode and Automations get full access; Code keeps following the default.
        model.Config.SetPresetFor(PresetSection.Agent, PermissionPreset.FullAccess.RawValue());
        model.Config.SetPresetFor(PresetSection.Automations, PermissionPreset.FullAccess.RawValue());
        Note($"section presets set: agent={model.Config.PresetFor(PresetSection.Agent).RawValue()}, "
             + $"automations={model.Config.PresetFor(PresetSection.Automations).RawValue()}, "
             + $"code={model.Config.PresetFor(PresetSection.Code).RawValue()}");

        // A chat that is already open is moved by hand, and its tools follow at once.
        var chat = model.NewChat();
        model.Select(chat.Id);
        var before = chat.Preset;
        var project = chat.WorkspacePath ?? Project;
        var outside = Path.Combine(Path.GetTempPath(), "vision-preset-check.txt");
        var confined = new PermissionPolicy(before, project).CheckWrite(outside).Verdict;
        model.Host.SetSessionPreset(chat, PermissionPreset.FullAccess);
        var open = new PermissionPolicy(chat.Preset, project).CheckWrite(outside).Verdict;
        Note($"moving a chat: {before.RawValue()} → {chat.Preset.RawValue()}; write outside the project " +
             $"asks={confined.ToString().ToLowerInvariant()} then asks={open.ToString().ToLowerInvariant()}");
        await Settle();

        // The menu itself, as the user sees it.
        model.Mode = WorkspaceMode.Chat;
        await Settle(600);
        Capture(window, "permissions-menu-closed");

        model.Config.SetPresetFor(PresetSection.Agent, original);
        model.Config.SetPresetFor(PresetSection.Automations, PresetSections.Inherit);
        model.Host.SetSessionPreset(chat, before);
    }
}
