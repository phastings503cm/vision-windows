using System.Text.Json.Nodes;

namespace Vision.Core.Tests;

/// <summary>Models served by hosts (Fireworks AI, DigitalOcean) keep their own thinking rules: GLM-5.3 and Kimi K3.1 Pro always
/// think, take low/high/max, and are never sent thinking switched off — whatever the host calls them.</summary>
public sealed class ModelFamiliesTests
{
    private const string Fireworks = "https://api.fireworks.ai/inference/v1";

    private static ProviderProfile Route(string baseUrl, string model) => new(ProviderKind.OpenAICompat, "Route", baseUrl, model);

    private static JsonObject Body(ProviderProfile profile, ThinkingLevel? thinking) =>
        JsonNode.Parse(new OpenAiClient(profile, adaptations: new RequestAdaptationStore())
            .MakeBody(new LlmRequest("", [LlmMessage.User("hi")], [], profile.Model, Thinking: thinking)))!.AsObject();

    [Theory]
    [InlineData("accounts/fireworks/models/glm-5p3", "glm-5.3")]
    [InlineData("accounts/fireworks/models/glm-5p3-flash", "glm-5.3-flash")]
    [InlineData("accounts/fireworks/models/kimi-k3p1-pro", "kimi-k3.1-pro")]
    [InlineData("accounts/fireworks/models/llama-v3p1-8b-instruct", "llama-v3.1-8b-instruct")]
    [InlineData("moonshotai/Kimi-K2.6", "kimi-k2.6")]
    [InlineData("glm-5.3:latest", "glm-5.3")]
    [InlineData("gpt-oss-120b", "gpt-oss-120b")]
    [InlineData("deepseek-v4-pro", "deepseek-v4-pro")]
    public void HostIdsAreReadAsTheModelsTheyAre(string id, string normalized)
    {
        Assert.Equal(normalized, ModelFamilies.Normalize(id));
        Assert.Equal(normalized, ModelRequestRules.Normalized(id));
    }

    [Fact]
    public void TheFamiliesAreRecognisedOnEveryHost()
    {
        Assert.True(ModelFamilies.IsKimiK31Pro("accounts/fireworks/models/kimi-k3p1-pro"));
        Assert.True(ModelFamilies.IsKimiK31Pro("kimi-k3.1-pro"));
        Assert.False(ModelFamilies.IsKimiK31Pro("accounts/fireworks/models/kimi-k3"));
        Assert.False(ModelFamilies.IsKimiK31Pro("kimi-k3.1"));
        // Kimi Code's short ids ("k3", "k3-256k").
        Assert.True(ModelFamilies.IsKimiK31Pro("k3.1-pro"));
        Assert.False(ModelFamilies.IsKimiK31Pro("k3"));
        Assert.False(ModelFamilies.IsKimiK31Pro("k3-256k"));
        Assert.True(ModelFamilies.IsGlm5("accounts/fireworks/models/glm-5p3-flash"));
        Assert.True(ModelFamilies.IsGlm5("glm-5.3"));
        Assert.False(ModelFamilies.IsGlm5("glm-4.6"));
    }

    [Theory]
    [InlineData("accounts/fireworks/models/glm-5p3")]
    [InlineData("accounts/fireworks/models/glm-5p3-flash")]
    [InlineData("accounts/fireworks/models/kimi-k3p1-pro")]
    public void OnFireworksTheyAlwaysThinkWithLowHighMax(string model)
    {
        var route = Route(Fireworks, model);
        var rules = ModelRequestRules.For(route);
        Assert.True(rules.AlwaysThinks);
        Assert.Equal([ThinkingLevel.Low, ThinkingLevel.High, ThinkingLevel.Max], rules.ThinkingLevels);
        var off = Body(route, ThinkingLevel.Off);
        Assert.Equal("low", off["reasoning_effort"]!.GetValue<string>()); // never "thinking off": that fails with HTTP 400
        Assert.Null(off["thinking"]);
        Assert.Null(off["chat_template_kwargs"]);
        Assert.Equal("high", Body(route, ThinkingLevel.Medium)["reasoning_effort"]!.GetValue<string>());
        Assert.Equal("max", Body(route, ThinkingLevel.Max)["reasoning_effort"]!.GetValue<string>());
    }

    [Fact]
    public void KimiK31ProIsNeverSentThinkingOffByAnyProvider()
    {
        // Kimi Code turns thinking off with "none" for its other models; never for K3.1 Pro.
        var kimiCode = ModelRequestRules.For(Route("https://api.kimi.com/coding/v1", "kimi-k3.1-pro"));
        Assert.True(kimiCode.AlwaysThinks);
        Assert.Equal("low", kimiCode.EffortWord(ThinkingLevel.Off));
        Assert.Equal(ThinkingLevel.Off, ModelRequestRules.For(Route("https://api.kimi.com/coding/v1", "k3")).NearestLevel(ThinkingLevel.Off));
        Assert.Equal("low", ModelRequestRules.For(Route("https://api.kimi.com/coding/v1", "k3.1-pro")).EffortWord(ThinkingLevel.Off));
        Assert.True(ModelRequestRules.For(Route("https://api.moonshot.ai/v1", "kimi-k3.1-pro")).AlwaysThinks);
        // On a server you run, the word goes to the template too, and enable_thinking is never sent.
        var local = Body(Route("http://192.168.1.42:8000/v1", "kimi-k3.1-pro"), ThinkingLevel.Off);
        Assert.Equal("low", local["reasoning_effort"]!.GetValue<string>());
        Assert.Null(local["chat_template_kwargs"]!["enable_thinking"]);
    }

    [Fact]
    public void OtherHostedModelsKeepTheHostedDefaults()
    {
        var gptOss = ModelRequestRules.For(Route(Fireworks, "accounts/fireworks/models/gpt-oss-120b"));
        Assert.Equal(ThinkingControlKind.EffortField, gptOss.Thinking.Kind);
        Assert.False(gptOss.AlwaysThinks);
        // DigitalOcean is a hosted service: not the template controls of a server you run.
        Assert.Equal(ThinkingControlKind.EffortField, ModelRequestRules.For(Route("https://inference.do-ai.run/v1", "openai-gpt-oss-120b")).Thinking.Kind);
        Assert.Equal([ThinkingLevel.Low, ThinkingLevel.High, ThinkingLevel.Max],
            ModelRequestRules.For(Route("https://inference.do-ai.run/v1", "glm-5.3")).ThinkingLevels);
    }
}
