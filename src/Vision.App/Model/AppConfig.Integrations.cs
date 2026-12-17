using Vision.Core;

namespace Vision.App.Model;

// MARK: - Integrations
//
// The user's own ElevenLabs and Meshy keys (Settings › Integrations). The keys live in Windows Credential Manager only
// (Vision/integrations/<id>), never in settings.json: this keeps which integrations have one, read from Credential Manager
// the first time it's asked and kept current by SetIntegrationKey, so building a chat's tools and its shield doesn't read
// Credential Manager every time. As in Vision for macOS (AppConfig.swift, configuredIntegrations).

public sealed partial class AppConfig
{
    private readonly Lock _integrationLock = new();
    private IntegrationKeys _integrationKeys = new();
    private IReadOnlySet<Integration>? _configuredIntegrations;
    private IReadOnlyList<string>? _integrationSecrets;

    /// <summary>The integrations' keys: Credential Manager in the app; tests give a store of their own before first use.</summary>
    public IntegrationKeys IntegrationKeys
    {
        get => _integrationKeys;
        init => _integrationKeys = value;
    }

    /// <summary>The integrations whose API key is saved (ElevenLabs, Meshy): their tools are offered to the agent.</summary>
    public IReadOnlySet<Integration> ConfiguredIntegrations
    {
        get
        {
            LoadIntegrations();
            lock (_integrationLock) return _configuredIntegrations!;
        }
    }

    /// <summary>The saved keys themselves, for the sensitive-data shield to mask should one turn up in a chat. Never shown,
    /// logged or sent anywhere.</summary>
    internal IReadOnlyList<string> IntegrationSecrets
    {
        get
        {
            LoadIntegrations();
            lock (_integrationLock) return _integrationSecrets!;
        }
    }

    /// <summary>A key was saved or removed (Settings › Integrations). Raised on the thread that changed it.</summary>
    public event Action<Integration>? IntegrationsChanged;

    /// <summary>The Read Aloud choices elevenlabs_speech falls back on when a call names no voice or model. The voice settings
    /// (Settings › General › Voice) supply them; until a voice is chosen there, none (the tool uses Eldrin and Flash v2.5).</summary>
    public Func<SpeechDefaults> SpeechDefaultsSource { get; set; } = static () => new SpeechDefaults();

    /// <summary>Save an integration's key, or remove it with null. The key goes to Credential Manager only. Returns null when
    /// it worked, otherwise what went wrong (Credential Manager refused it).</summary>
    public string? SetIntegrationKey(string? key, Integration integration)
    {
        string? failure = null;
        try
        {
            _integrationKeys.SetKey(key, integration);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or System.Runtime.InteropServices.ExternalException)
        {
            failure = string.IsNullOrWhiteSpace(key) ? $"Couldn't remove the key: {ex.Message}" : $"Couldn't save the key: {ex.Message}";
        }
        ReloadIntegrations();
        IntegrationsChanged?.Invoke(integration);
        return failure;
    }

    private void LoadIntegrations()
    {
        lock (_integrationLock)
        {
            if (_configuredIntegrations is not null) return;
        }
        ReloadIntegrations();
    }

    /// <summary>Read which integrations have a key, and the keys, from the store again.</summary>
    private void ReloadIntegrations()
    {
        var configured = new HashSet<Integration>();
        var secrets = new List<string>();
        foreach (var integration in Integrations.All)
        {
            if (_integrationKeys.Key(integration) is not { } key) continue;
            configured.Add(integration);
            secrets.Add(key);
        }
        lock (_integrationLock)
        {
            _configuredIntegrations = configured;
            _integrationSecrets = secrets;
        }
    }
}
