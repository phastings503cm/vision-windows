using System.Text.Json;

namespace Vision.Core.Tests;

/// <summary>The routes a fresh install's list starts with: places to fill in, until the user changes one.</summary>
public sealed class PresetRoutesTests
{
    [Fact]
    public void APresetIsUntouchedUntilSomethingOnItChanges()
    {
        Assert.All(ProviderProfile.Presets, p => Assert.True(p.IsUntouchedPreset));
        // Saved and loaded again, or with its key filled in for a request, it is the same preset.
        Assert.All(ProviderProfile.Presets, p => Assert.True(JsonSerializer.Deserialize<ProviderProfile>(JsonSerializer.Serialize(p))!.IsUntouchedPreset));
        var openAi = ProviderProfile.Presets.Single(p => p.Kind == ProviderKind.OpenAI);
        Assert.True((openAi with { ApiKey = "sk-1" }).IsUntouchedPreset);

        Assert.False((openAi with { BaseUrl = "https://proxy.example.com/v1" }).IsUntouchedPreset);
        Assert.False((openAi with { Model = "gpt-5" }).IsUntouchedPreset);
        Assert.False((openAi with { Backup = true }).IsUntouchedPreset);
        Assert.False((openAi with { CustomHeaders = new() { ["X-Org"] = "acme" } }).IsUntouchedPreset);
        Assert.False(new ProviderProfile(ProviderKind.OpenAICompat, "Spark", "http://10.0.0.5:8002/v1", "glm-5.3").IsUntouchedPreset);
    }
}
