using System.Runtime.InteropServices;

namespace Vision.Core;

// MARK: - Integrations
//
// Services the agent's tools call that aren't model routes: ElevenLabs (speech) and Meshy (3D models). Each has an API
// key, kept in Windows Credential Manager as Vision/integrations/<id>. A key is never written to the settings file or a
// log, never shown whole (see Integrations.Mask), and never put in front of the model: the tools read it when they run
// and send it only to the service it belongs to. The tools are offered only while their key is saved (see
// IntegrationRules.Tools). The same catalog, rules and words as Vision for macOS (Integrations.swift).

/// <summary>One service Vision can call with the user's own API key.</summary>
public enum Integration { ElevenLabs, Meshy }

public static class Integrations
{
    /// <summary>Every integration, in the order Settings › Integrations lists them.</summary>
    public static IReadOnlyList<Integration> All { get; } = [Integration.ElevenLabs, Integration.Meshy];

    /// <summary>"elevenlabs", "meshy": the name its key is kept under.</summary>
    public static string Id(this Integration integration) => integration switch
    {
        Integration.ElevenLabs => "elevenlabs",
        _ => "meshy",
    };

    public static Integration? FromId(string? id) =>
        All.Cast<Integration?>().FirstOrDefault(i => string.Equals(i!.Value.Id(), id?.Trim(), StringComparison.OrdinalIgnoreCase));

    public static string DisplayName(this Integration integration) => integration switch
    {
        Integration.ElevenLabs => "ElevenLabs",
        _ => "Meshy",
    };

    /// <summary>What it does for the agent, in a line.</summary>
    public static string Summary(this Integration integration) => integration switch
    {
        Integration.ElevenLabs =>
            "Speech from text in ElevenLabs voices: Read Aloud can use one, and the agent can save speech as an .mp3 (elevenlabs_speech).",
        _ =>
            "3D models from a prompt or a picture: the agent can make one and save it to the project as .glb, .fbx, .obj or .usdz (meshy_generate_3d). Spends Meshy credits.",
    };

    /// <summary>Where the user makes a key.</summary>
    public static string KeyPage(this Integration integration) => integration switch
    {
        Integration.ElevenLabs => "https://elevenlabs.io/app/developers/api-keys",
        _ => "https://www.meshy.ai/developers/keys",
    };

    /// <summary>What a key looks like, and what the service needs before it gives one.</summary>
    public static string KeyHint(this Integration integration) => integration switch
    {
        Integration.ElevenLabs =>
            "An ElevenLabs API key (MCP and API › API Keys). A key limited to some endpoints works if it may use text to speech and voices.",
        _ => "A Meshy API key, starting msy_. Making keys needs the Pro plan or higher.",
    };

    /// <summary>The tool the integration adds.</summary>
    public static string ToolName(this Integration integration) => integration switch
    {
        Integration.ElevenLabs => ElevenLabsSpeechTool.ToolName,
        _ => MeshyGenerate3DTool.ToolName,
    };

    /// <summary>Something wrong with a pasted key that can be told without asking the service; null when it looks fine.</summary>
    public static string? KeyProblem(string? raw, Integration integration)
    {
        var key = (raw ?? "").Trim();
        if (key.Length == 0) return "Paste a key first.";
        if (key.Any(char.IsWhiteSpace)) return "A key has no spaces in it; check what was pasted.";
        switch (integration)
        {
            case Integration.ElevenLabs:
                // ElevenLabs doesn't publish a prefix, so none is enforced; a Meshy key in the wrong place is still caught.
                if (key.StartsWith("msy_", StringComparison.Ordinal)) return "That looks like a Meshy key (msy_…). Paste it under Meshy instead.";
                break;
            case Integration.Meshy:
                if (key == MeshyClient.RetiredTestKey)
                    return "That's Meshy's old shared test key, retired in September 2026. Make a key of your own.";
                if (!key.StartsWith("msy_", StringComparison.Ordinal)) return "Meshy keys start with msy_. Check you copied the whole key.";
                break;
        }
        return null;
    }

    /// <summary>The key as it may be shown: its last four characters and nothing else.</summary>
    public static string Mask(string? key)
    {
        var trimmed = (key ?? "").Trim();
        if (trimmed.Length == 0) return "";
        return trimmed.Length > 8 ? "••••" + trimmed[^4..] : "••••";
    }
}

/// <summary>The integrations' keys, in Windows Credential Manager (<c>Vision/integrations/&lt;id&gt;</c>) — or in a store of
/// the caller's own (tests).</summary>
/// <param name="store">Null = <see cref="SecretStore"/> (Credential Manager on Windows, memory elsewhere).</param>
public sealed class IntegrationKeys(ICredentialStore? store = null)
{
    /// <summary>The Credential Manager entry a key lives in: "Vision/integrations/elevenlabs", "Vision/integrations/meshy".</summary>
    public static string Target(Integration integration) => SecretStore.Prefix + "integrations/" + integration.Id();

    /// <summary>The saved key, trimmed; null when there is none (or it couldn't be read).</summary>
    public string? Key(Integration integration)
    {
        try
        {
            var target = Target(integration);
            var value = (store is null ? SecretStore.Read(target) : store.Read(target)?.Secret)?.Trim();
            return string.IsNullOrEmpty(value) ? null : value;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or ExternalException)
        {
            return null;
        }
    }

    public bool HasKey(Integration integration) => Key(integration) is not null;

    /// <summary>Save a key, or remove it when <paramref name="key"/> is null or blank. Throws when Credential Manager
    /// refuses the write.</summary>
    public void SetKey(string? key, Integration integration)
    {
        var target = Target(integration);
        var trimmed = key?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            if (store is null) SecretStore.Delete(target);
            else store.Delete(target);
        }
        else if (store is null)
        {
            SecretStore.Write(target, trimmed);
        }
        else
        {
            store.Write(target, trimmed, Environment.UserName);
        }
    }

    /// <summary>The integrations whose key is saved.</summary>
    public IReadOnlySet<Integration> Configured => Integrations.All.Where(HasKey).ToHashSet();
}

/// <summary>What testing a key came to: whether it works, and what to show (the account's quota, or what went wrong).</summary>
public sealed record IntegrationCheck(bool Ok, string Message)
{
    /// <summary>Ask the service whether <paramref name="key"/> works, with its cheapest call: ElevenLabs' subscription
    /// (characters left), Meshy's balance (free). Never throws; never puts the key in the message.</summary>
    public static async Task<IntegrationCheck> RunAsync(Integration integration, string key, HttpMessageHandler? handler = null,
                                                        CancellationToken cancellationToken = default)
    {
        if (Integrations.KeyProblem(key, integration) is { } problem) return new IntegrationCheck(false, problem);
        try
        {
            switch (integration)
            {
                case Integration.ElevenLabs:
                    var account = await new ElevenLabsClient(key, handler).CheckAsync(cancellationToken).ConfigureAwait(false);
                    return new IntegrationCheck(true, account.Summary);
                default:
                    var balance = await new MeshyClient(key, handler).BalanceAsync(cancellationToken).ConfigureAwait(false);
                    return new IntegrationCheck(true, balance.Summary);
            }
        }
        catch (OperationCanceledException)
        {
            return new IntegrationCheck(false, "Cancelled.");
        }
        catch (Exception ex)
        {
            return new IntegrationCheck(false, ex.Message);
        }
    }
}
