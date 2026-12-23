using Vision.Core;

namespace Vision.App.Model;

// MARK: - One preset for every chat (Vision for macOS 0.24, e5bb736)
//
// The top bar's permission menu, Settings › General and the setup wizard set the preset for every chat at once, the ones
// already open included, and new chats (in every mode) start with it. A chat once kept the preset it was created with, so
// turning on full access left every chat already open asking. Under full access nothing asks — the engine answers every tool's
// question yes (Engine/PermissionPolicy.Gate), subagents too, and the gate here reads the chat's preset live — and switching
// to full access answers the questions already waiting (one chat moved there on its own too). UI thread only.

public sealed partial class AgentHost
{
    /// <summary>The words of the "Turn on full access?" confirmation (the top bar's menu, Settings › General).</summary>
    public const string FullAccessConfirmation =
        "Every chat — the ones already open included — writes files, runs commands, and uses plugins, the screen and keyboard, " +
        "model servers, paid integrations and “ask first” vault credentials without asking, anywhere your user account can reach. " +
        "Questions already waiting are answered yes.";

    /// <summary>Whether the chat never stops to ask (it is on full access).</summary>
    private static bool NeverAsks(SessionVM vm) => vm.Preset == PermissionPreset.FullAccess;

    /// <summary>Set the permission preset everywhere: the default for new chats (and for every mode — Code, Agent and Automations
    /// follow it again until one is set apart in <b>Permissions by mode</b>) and every chat already open, saved with each.
    /// Switching to full access also answers yes to any question already waiting, so a turn stalled on one carries on.</summary>
    public void ApplyPreset(PermissionPreset preset)
    {
        Config.Preset = preset.RawValue();
        // "Every chat" includes the modes: a mode left on its own preset would bring the asking back in its new chats (and an
        // Agent thread takes its mode's preset each time it is opened).
        foreach (var section in PresetSections.All)
            if (Config.RawPresetFor(section) != PresetSections.Inherit) Config.SetPresetFor(section, PresetSections.Inherit);
        var raw = preset.RawValue();
        // A copy: a chat's preset changing may redraw (and re-sort) what lists the chats.
        foreach (var vm in Sessions.ToList())
        {
            if (vm.Preset == preset) continue;
            // Its engine is rebuilt with the new preset at its next turn (the preset is part of EngineKey); until then the gate
            // reads the preset live.
            vm.Preset = preset;
            // Saved with the chat without touching its time: a relaunch keeps the preset and the sidebar keeps its order.
            Log.SetPreset(vm.Id, raw);
        }
        if (preset != PermissionPreset.FullAccess) return;
        foreach (var vm in Sessions.Where(s => s.PendingGates.Count > 0).ToList()) AnswerWaitingQuestionsYes(vm);
    }

    /// <summary>A chat now on full access: the questions it is waiting on are answered yes and their cards come down, so a turn
    /// stalled on one carries on (full access never asks, and that includes a question asked a moment before the switch).</summary>
    private void AnswerWaitingQuestionsYes(SessionVM vm)
    {
        if (vm.PendingGates.Count == 0) return;
        ResolveAllGates(vm.Id, true);
        vm.PendingGates.Clear();
    }
}
