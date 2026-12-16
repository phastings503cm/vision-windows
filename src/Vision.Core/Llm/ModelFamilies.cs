using System.Text.RegularExpressions;

namespace Vision.Core;

// MARK: - Model families, whoever serves them
//
// The same model goes by different ids on different hosts: Z.ai's "glm-5.3" is Fireworks AI's
// "accounts/fireworks/models/glm-5p3" (a "p" for the dot, the host's path in front) and DigitalOcean's "glm-5.3"; Kimi K3.1
// Pro is "kimi-k3p1-pro" on Fireworks. Rules that belong to the model rather than to the host (it always thinks; a request
// with thinking switched off fails) key on the id normalised here, so every host and every provider's own rules agree.

public static partial class ModelFamilies
{
    /// <summary>The model's own name, lowercased: the last path segment, without an Ollama-style ":tag", with a "p" between
    /// digits read as a dot. "accounts/fireworks/models/glm-5p3" → "glm-5.3"; "moonshotai/Kimi-K2.6" → "kimi-k2.6";
    /// "glm-5.3:latest" → "glm-5.3".</summary>
    public static string Normalize(string? model)
    {
        var last = (model ?? "").Split('/')[^1].ToLowerInvariant().Split(':')[0];
        return HostVersionDot().Replace(last, ".");
    }

    /// <summary>Kimi K3.1 Pro (Moonshot's "kimi-k3.1-pro", Fireworks' "kimi-k3p1-pro", and "k3.1-pro" in the short form the
    /// Kimi Code API uses for its models, as "k3"): always thinks and takes reasoning_effort low/high/max; a request with
    /// thinking disabled fails with HTTP 400, so it is never sent one.</summary>
    public static bool IsKimiK31Pro(string? model)
    {
        var id = Normalize(model);
        return id.StartsWith("kimi-k3.1-pro", StringComparison.Ordinal) || id.StartsWith("k3.1-pro", StringComparison.Ordinal);
    }

    /// <summary>GLM-5 and later (GLM-5.3, GLM-5.3 Flash, Fireworks' glm-5p3): always thinks, reasoning_effort low/high/max.</summary>
    public static bool IsGlm5(string? model) => Normalize(model).StartsWith("glm-5", StringComparison.Ordinal);

    [GeneratedRegex(@"(?<=\d)p(?=\d)", RegexOptions.CultureInvariant)]
    private static partial Regex HostVersionDot();
}
