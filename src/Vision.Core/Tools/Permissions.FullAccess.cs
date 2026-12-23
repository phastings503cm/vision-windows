namespace Vision.Core;

// MARK: - Full access never asks (Vision for macOS 0.24, e5bb736)
//
// Under full access nothing stops to ask the user: not the shell, not a write outside the project, not a plugin command, an
// MCP tool, the model server, a paid integration (ElevenLabs, Meshy), the browser, or an "ask first" vault credential. Every
// tool's question goes through the engine's permission gate, and every subagent inherits that gate, so answering yes there
// covers them all. Plan mode's refusals are denials, not questions, and still apply under the plan preset; a credential marked
// Never in the vault stays off-limits (that is a refusal too).

public sealed partial class PermissionPolicy
{
    /// <summary>Whether this preset ever stops to ask the user. Full access never does.</summary>
    public bool AsksQuestions => Preset != PermissionPreset.FullAccess;

    /// <summary>The gate a run under <paramref name="preset"/> uses: under full access every question is answered yes without
    /// reaching the user, so no tool (a plugin, an MCP server, an "ask first" vault credential, a paid integration, the model
    /// server, the browser) can put a prompt in front of them. Other presets ask through <paramref name="ask"/>.</summary>
    public static PermissionGate Gate(PermissionGate ask, PermissionPreset preset) =>
        preset == PermissionPreset.FullAccess ? AnswerYes : ask;

    private static readonly PermissionGate AnswerYes = static (_, _, _) => Task.FromResult(true);
}
