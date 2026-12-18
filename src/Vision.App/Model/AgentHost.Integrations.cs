using Vision.Core;

namespace Vision.App.Model;

// MARK: - Integrations in a chat
//
// The user's own ElevenLabs and Meshy accounts (Settings › Integrations): while a key is saved, every chat on Vision's own
// agent loop gets that integration's tool and a few lines in its system prompt saying when to use it. The key itself never
// enters the prompt — the tool reads it from Credential Manager when it runs — and the shield masks it should it turn up in
// a chat. Saving or removing a key rebuilds a chat's engine at its next message (the engine key carries the set). Claude
// Code runs its own loop and doesn't get them, as in Vision for macOS (AppTransport.swift). UI thread.

public sealed partial class AgentHost
{
    /// <summary>The integrations whose key is saved, as the engine key keeps them ("elevenlabs,meshy").</summary>
    private string IntegrationsStamp() => string.Join(",", Config.ConfiguredIntegrations.Select(i => i.Id()).Order(StringComparer.Ordinal));

    /// <summary>The tools for <paramref name="configured"/>: elevenlabs_speech (falling back on the Read Aloud voice and model)
    /// and meshy_generate_3d. Offered in every preset; Meshy refuses itself in Plan mode.</summary>
    private IReadOnlyList<IToolExecutor> IntegrationToolsFor(IReadOnlySet<Integration> configured)
    {
        var config = Config;
        return ToolRegistry.IntegrationTools(config.IntegrationKeys, () => config.SpeechDefaultsSource(), configured);
    }
}
