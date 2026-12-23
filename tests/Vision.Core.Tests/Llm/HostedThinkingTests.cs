using System.Net;
using System.Text.Json.Nodes;

namespace Vision.Core.Tests;

/// <summary>How Kimi K3.1 Pro, Fireworks and Z.ai are asked to think, and how the hosted services' reasoning goes back to
/// them on the turns that follow. The same cases as HostedThinkingTests.swift (and the GLM thinking case of
/// PlanCatalogTests.swift) in Vision for macOS.</summary>
public sealed class HostedThinkingTests
{
    private const string DeepSeek = "https://api.deepseek.com";
    private const string Moonshot = "https://api.moonshot.ai/v1";
    private const string KimiCode = "https://api.kimi.ai/coding/v1";
    private const string Fireworks = "https://api.fireworks.ai/inference/v1";
    private const string ZaiCoding = "https://api.z.ai/api/coding/paas/v4";

    private static readonly ToolSpec ReadFile = new("read_file", "Read a file", """{"type":"object","properties":{"path":{"type":"string"}}}""");

    private static ProviderProfile Route(string baseUrl, string model, double? temperature = null) =>
        new(ProviderKind.OpenAICompat, "r", baseUrl, model) { Temperature = temperature };

    private static JsonObject Body(ProviderProfile route, ThinkingLevel? level, IReadOnlyList<LlmMessage>? messages = null,
                                   IReadOnlyList<ToolSpec>? tools = null, RequestAdaptationStore? store = null) =>
        JsonNode.Parse(new OpenAiClient(route, adaptations: store ?? new RequestAdaptationStore())
            .MakeBody(new LlmRequest("", messages ?? [LlmMessage.User("hi")], tools ?? [], route.Model, Thinking: level)))!.AsObject();

    private static string? Effort(JsonObject body) => body["reasoning_effort"]?.GetValue<string>();

    private static List<JsonNode> Assistants(JsonObject body) =>
        body["messages"]!.AsArray().Where(m => m!["role"]!.GetValue<string>() == "assistant").Select(m => m!).ToList();

    // MARK: Asking

    /// <summary>K3.1 Pro (Moonshot's kimi-k3.1-pro, Kimi Code's k3.1-pro and its high-speed version) can't stop thinking and
    /// fixes its own temperature: only how hard goes on the wire.</summary>
    [Theory]
    [InlineData(Moonshot, "kimi-k3.1-pro")]
    [InlineData(Moonshot, "kimi-k3.1-pro-highspeed")]
    [InlineData(KimiCode, "k3.1-pro")]
    [InlineData(KimiCode, "k3.1-pro-highspeed")]
    public void KimiK31ProAlwaysThinksAndKeepsItsOwnTemperature(string baseUrl, string model)
    {
        var route = Route(baseUrl, model, temperature: 0.3);
        var expected = new Dictionary<ThinkingLevel, string>
        {
            [ThinkingLevel.Off] = "low", [ThinkingLevel.Low] = "low", [ThinkingLevel.Medium] = "high",
            [ThinkingLevel.High] = "high", [ThinkingLevel.Max] = "max",
        };
        foreach (var (level, word) in expected)
        {
            var body = Body(route, level);
            Assert.Equal(word, Effort(body));
            Assert.Null(body["temperature"]); // K3.1 Pro fixes its temperature
            Assert.Null(body["thinking"]);
        }
        var rules = ModelRequestRules.For(route);
        Assert.True(rules.AlwaysThinks);
        Assert.Equal([ThinkingLevel.Low, ThinkingLevel.High, ThinkingLevel.Max], rules.ThinkingLevels);
        Assert.True(rules.EchoReasoning);
    }

    /// <summary>Kimi Code's other models keep their words: kimi-for-coding can stop thinking ("none"), and still gets no
    /// temperature, as before.</summary>
    [Fact]
    public void KimiForCodingKeepsItsOwnWords()
    {
        var k28 = Route(KimiCode, "kimi-for-coding", temperature: 0.3);
        Assert.Equal("none", Effort(Body(k28, ThinkingLevel.Off)));
        Assert.Equal("high", Effort(Body(k28, ThinkingLevel.Medium)));
        Assert.Null(Body(k28, ThinkingLevel.High)["temperature"]);
        Assert.False(ModelRequestRules.For(k28).AlwaysThinks);
        // K2.7 Code HighSpeed always thinks and takes no setting at all.
        var fast = Route(KimiCode, "kimi-for-coding-highspeed");
        Assert.Empty(ModelRequestRules.For(fast).ThinkingLevels);
        Assert.Null(Effort(Body(fast, ThinkingLevel.Max)));
    }

    /// <summary>Fireworks: low, medium or high — Max asks for high — nothing for Off, and never a thinking object (Fireworks
    /// refuses both together). Its GLMs too: Fireworks' words, not Z.ai's.</summary>
    [Theory]
    [InlineData("accounts/fireworks/models/kimi-k3")]
    [InlineData("accounts/fireworks/models/glm-5p3")]
    [InlineData("accounts/fireworks/models/deepseek-v4p1-flash-1214")]
    public void FireworksTopsOutAtHigh(string model)
    {
        var route = Route(Fireworks, model);
        var expected = new Dictionary<ThinkingLevel, string>
        {
            [ThinkingLevel.Low] = "low", [ThinkingLevel.Medium] = "medium", [ThinkingLevel.High] = "high", [ThinkingLevel.Max] = "high",
        };
        foreach (var (level, word) in expected)
        {
            var body = Body(route, level);
            Assert.Equal(word, Effort(body));
            Assert.Null(body["thinking"]);
            Assert.Null(body["chat_template_kwargs"]);
        }
        var off = Body(route, ThinkingLevel.Off);
        Assert.Null(off["reasoning_effort"]);
        Assert.Null(off["thinking"]);
        var rules = ModelRequestRules.For(route);
        Assert.Equal(KnownProvider.Fireworks, rules.Provider);
        Assert.Equal([ThinkingLevel.Off, ThinkingLevel.Low, ThinkingLevel.Medium, ThinkingLevel.High], rules.ThinkingLevels);
        Assert.False(rules.AlwaysThinks);
        Assert.Contains("so it gets High", rules.Caveat(ThinkingLevel.Max));
        Assert.Equal("Fireworks AI", KnownProvider.Fireworks.Label());
    }

    /// <summary>K3.1 Pro on Fireworks: Fireworks' own words, still topping out at high, but no Off — it always thinks, and a
    /// request that says nothing gets its default, the deepest. Off asks for the least instead.</summary>
    [Theory]
    [InlineData("accounts/fireworks/models/kimi-k3p1-pro")]
    [InlineData("accounts/fireworks/models/kimi-k3p1-pro#accounts/me/deployments/fast")]
    public void KimiK31ProOnFireworksNeverOffersOff(string model)
    {
        var route = Route(Fireworks, model);
        var expected = new Dictionary<ThinkingLevel, string>
        {
            [ThinkingLevel.Off] = "low", [ThinkingLevel.Low] = "low", [ThinkingLevel.Medium] = "medium",
            [ThinkingLevel.High] = "high", [ThinkingLevel.Max] = "high",
        };
        foreach (var (level, word) in expected)
        {
            var body = Body(route, level);
            Assert.Equal(word, Effort(body));
            Assert.Null(body["thinking"]);
            Assert.Null(body["chat_template_kwargs"]);
        }
        var rules = ModelRequestRules.For(route);
        Assert.Equal(KnownProvider.Fireworks, rules.Provider);
        Assert.Equal([ThinkingLevel.Low, ThinkingLevel.Medium, ThinkingLevel.High], rules.ThinkingLevels);
        Assert.True(rules.AlwaysThinks);
        Assert.True(rules.EchoReasoning); // the rest of Fireworks' rules stand
        Assert.Contains("so it gets Low", rules.Caveat(ThinkingLevel.Off));
        // The model a request names counts, not only the route's own (a subagent on the same key).
        Assert.True(ModelRequestRules.For(Route(Fireworks, "accounts/fireworks/models/glm-5p3"), model).AlwaysThinks);
    }

    /// <summary>K3.1 Pro on any other host, or on a server you run: low, high or max, never a word that switches thinking off —
    /// a self-hosted one reads the effort in its chat template too, and isn't sent enable_thinking.</summary>
    [Theory]
    [InlineData(ProviderKind.OpenAICompat, "https://inference.do-ai.run/v1", "kimi-k3.1-pro", false)]
    [InlineData(ProviderKind.OpenRouter, "https://openrouter.ai/api/v1", "moonshotai/kimi-k3.1-pro", false)]
    [InlineData(ProviderKind.OpenAICompat, "http://spark.local:8002/v1", "moonshotai/Kimi-K3.1-Pro-FP8", true)]
    [InlineData(ProviderKind.OpenAICompat, "http://spark.local:8002/v1", "kimi-k3p1-pro", true)]
    [InlineData(ProviderKind.Ollama, "http://127.0.0.1:11434/v1", "kimi-k3.1-pro:cloud", false)]
    public void KimiK31ProNeverOffersOffOnAnyHost(ProviderKind kind, string baseUrl, string model, bool inTemplate)
    {
        var route = new ProviderProfile(kind, "r", baseUrl, model);
        var expected = new Dictionary<ThinkingLevel, string>
        {
            [ThinkingLevel.Off] = "low", [ThinkingLevel.Low] = "low", [ThinkingLevel.Medium] = "high",
            [ThinkingLevel.High] = "high", [ThinkingLevel.Max] = "max",
        };
        foreach (var (level, word) in expected)
        {
            var body = Body(route, level);
            Assert.Equal(word, Effort(body));
            Assert.Null(body["thinking"]);
            Assert.Equal(inTemplate ? word : null, body["chat_template_kwargs"]?["reasoning_effort"]?.GetValue<string>());
            Assert.Null(body["chat_template_kwargs"]?["enable_thinking"]);
        }
        var rules = ModelRequestRules.For(route);
        Assert.True(rules.AlwaysThinks);
        Assert.Equal([ThinkingLevel.Low, ThinkingLevel.High, ThinkingLevel.Max], rules.ThinkingLevels);
    }

    /// <summary>The family is told by the name, whatever a host does to it — and its neighbours aren't taken for it.</summary>
    [Theory]
    [InlineData("k3.1-pro", true)]
    [InlineData("k3.1-pro-highspeed", true)]
    [InlineData("Kimi-K3.1-Pro", true)]
    [InlineData("moonshot.kimi-k3-1-pro-v1:0", true)]
    [InlineData("moonshotai_Kimi-K3.1-Pro-GGUF", true)]
    [InlineData("hf.co/unsloth/Kimi-K3.1-Pro-GGUF:Q4_K_M", true)]
    [InlineData("C:\\models\\Kimi-K3.1-Pro.gguf", true)]
    [InlineData("/hub/models--moonshotai--Kimi-K3.1-Pro/snapshots/0a1b2c", true)]
    // Another model, trained on what it wrote: that one's thinking switches off as its base model's does.
    [InlineData("TeichAI/Qwen3-14B-Kimi-K3.1-Pro-Distill-GGUF", false)]
    [InlineData("qwen3-8b-kimi-k3.1-pro-reasoning", false)]
    [InlineData("kimi-k3.1-pro-distill-llama-8b", false)]
    [InlineData("someone/Kimi-K3.1-Pro-Distilled-8B", false)]
    [InlineData("k3", false)]
    [InlineData("kimi-k3", false)]
    [InlineData("kimi-k3.1", false)]
    [InlineData("kimi-k3.2-flash", false)]
    [InlineData("kimi-k31-pro", false)]
    [InlineData("qwen3.1-pro", false)]
    [InlineData("deepseek-v4-pro", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void KimiK31ProIsToldByItsName(string? model, bool expected) => Assert.Equal(expected, ModelRequestRules.IsKimiK31Pro(model));

    /// <summary>GLM is never told not to think, gets its own words, and on Z.ai's own API the request also keeps the earlier
    /// reasoning in play (thinking enabled, clear_thinking false). A GLM on your own server gets no Z.ai thinking object.</summary>
    [Theory]
    [InlineData("glm-5.3")]
    [InlineData("glm-5.4")]
    public void GlmOnZaiKeepsTheEarlierReasoning(string model)
    {
        var zai = Route(ZaiCoding, model);
        var expected = new Dictionary<ThinkingLevel, string>
        {
            [ThinkingLevel.Off] = "low", [ThinkingLevel.Low] = "low", [ThinkingLevel.Medium] = "high",
            [ThinkingLevel.High] = "high", [ThinkingLevel.Max] = "max",
        };
        foreach (var (level, word) in expected)
        {
            var body = Body(zai, level);
            Assert.Equal(word, Effort(body));
            Assert.Null(body["chat_template_kwargs"]); // a hosted API gets no template arguments
            Assert.Equal("enabled", body["thinking"]!["type"]!.GetValue<string>());
            Assert.False(body["thinking"]!["clear_thinking"]!.GetValue<bool>());
        }
        var local = Body(new ProviderProfile(ProviderKind.OpenAICompat, "Spark", "http://spark.local:8002/v1", "glm-5.3-fp8"), ThinkingLevel.Off);
        Assert.Equal("low", Effort(local));
        Assert.Null(local["thinking"]); // only Z.ai's own API gets Z.ai's thinking object
        Assert.Null(local["chat_template_kwargs"]!["enable_thinking"]);
    }

    /// <summary>OpenAI and other hosted APIs are unchanged: every level, Max as "xhigh", no thinking object.</summary>
    [Fact]
    public void OtherHostedApisAreUnchanged()
    {
        var openai = Route("https://api.openai.com/v1", "gpt-5.2");
        Assert.Equal("xhigh", Effort(Body(openai, ThinkingLevel.Max)));
        Assert.Null(Body(openai, ThinkingLevel.Max)["thinking"]);
        Assert.False(ModelRequestRules.For(openai).EchoReasoning);
        Assert.False(ModelRequestRules.For(Route("http://spark.local:8002/v1", "deepseek-v4-flash")).EchoReasoning);
    }

    // MARK: Giving it back

    /// <summary>Each assistant turn's kept reasoning goes back on every later request to the services that want it — tool
    /// call or not.</summary>
    [Theory]
    [InlineData(DeepSeek, "deepseek-v4-pro")]
    [InlineData(Moonshot, "kimi-k3.1-pro")]
    [InlineData(Fireworks, "accounts/fireworks/models/glm-5p3")]
    [InlineData(ZaiCoding, "glm-5.4")]
    public void ReasoningGoesBackOnEveryAssistantTurn(string baseUrl, string model)
    {
        var first = LlmMessage.Assistant("", [new ToolCall("c1", "read_file", """{"path":"a"}""")]) with { ProviderState = ReasoningEcho.State("Read a first.") };
        var second = LlmMessage.Assistant("Done.") with { ProviderState = ReasoningEcho.State("That answers it.") };
        LlmMessage[] messages = [LlmMessage.User("go"), first, LlmMessage.ToolOutput("c1", "read_file", "x"), second, LlmMessage.User("again")];
        var wire = Body(Route(baseUrl, model), ThinkingLevel.High, messages, [ReadFile]);
        Assert.Equal(["Read a first.", "That answers it."], Assistants(wire).Select(a => a["reasoning_content"]?.GetValue<string>()));
        // A server that never asked for it doesn't get it.
        var openai = Body(Route("https://api.openai.com/v1", "gpt-5.2"), ThinkingLevel.High, messages, [ReadFile]);
        Assert.All(Assistants(openai), a => Assert.Null(a["reasoning_content"]));
    }

    /// <summary>Z.ai and Fireworks get back only reasoning that was kept: a turn rebuilt from text goes without it (no
    /// stand-in, as Vision for macOS sends it). DeepSeek and Kimi still get the stand-in they need.</summary>
    [Theory]
    [InlineData(ZaiCoding, "glm-5.4", false)]
    [InlineData(Fireworks, "accounts/fireworks/models/kimi-k3p1-pro", false)]
    [InlineData(DeepSeek, "deepseek-flash", true)]
    [InlineData(Moonshot, "kimi-k3.1-pro", true)]
    public void ALostTurnGoesWithoutReasoningWhereNoneIsNeeded(string baseUrl, string model, bool standIn)
    {
        var lost = LlmMessage.Assistant("", [new ToolCall("c1", "read_file", "{}")]);
        var wire = Body(Route(baseUrl, model), ThinkingLevel.High, [LlmMessage.User("go"), lost, LlmMessage.ToolOutput("c1", "read_file", "x")], [ReadFile]);
        var reasoning = Assistants(wire).Single()["reasoning_content"]?.GetValue<string>();
        Assert.Equal(standIn ? ReasoningEcho.Placeholder : null, reasoning);
    }

    /// <summary>Should Fireworks (or Z.ai) ever ask for reasoning a turn no longer has, its refusal teaches the stand-in, and
    /// the request goes again with it.</summary>
    [Fact]
    public async Task AFireworksRefusalForMissingReasoningTeachesTheStandIn()
    {
        var store = new RequestAdaptationStore();
        var calls = 0;
        var handler = new FakeHttpHandler(_ => Interlocked.Increment(ref calls) == 1
            ? FakeHttpHandler.Json("""{"error":{"message":"thinking is enabled but reasoning_content is missing in assistant tool call message at index 1"}}""", HttpStatusCode.BadRequest)
            : FakeHttpHandler.Sse("""{"choices":[{"delta":{"content":"ok"},"finish_reason":"stop"}]}"""));
        const string model = "accounts/fireworks/models/kimi-k3p1-pro";
        var profile = Route(Fireworks, model);
        var request = new LlmRequest("", [LlmMessage.User("go"), LlmMessage.Assistant("", [new ToolCall("c1", "read_file", "{}")]),
            LlmMessage.ToolOutput("c1", "read_file", "x")], [], model);
        await foreach (var _ in new OpenAiClient(profile, handler, store).StreamAsync(request)) { }
        Assert.Null(JsonNode.Parse(handler.Requests[0].Body)!["messages"]![1]!["reasoning_content"]);
        Assert.Equal(ReasoningEcho.Placeholder, JsonNode.Parse(handler.Requests[1].Body)!["messages"]![1]!["reasoning_content"]!.GetValue<string>());
        Assert.True(store.Adaptation(RequestAdaptationStore.Key(profile.BaseUrl, model))!.EchoReasoning);
    }

    /// <summary>A server that answers with plain JSON instead of a stream: its reasoning is still kept for the next request, and
    /// shown under Thinking….</summary>
    [Fact]
    public async Task APlainJsonReplyKeepsItsReasoningToo()
    {
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Json(
            """{"choices":[{"message":{"role":"assistant","reasoning_content":"Hmm.","content":"Hi"},"finish_reason":"stop"}]}"""));
        var client = new OpenAiClient(Route(Moonshot, "kimi-k3.1-pro"), handler, new RequestAdaptationStore());
        var text = "";
        var thinking = "";
        LlmStreamEvent.Done? done = null;
        await foreach (var e in client.StreamAsync(new LlmRequest("", [LlmMessage.User("hi")], [], "kimi-k3.1-pro")))
        {
            switch (e)
            {
                case LlmStreamEvent.Text t: text += t.Delta; break;
                case LlmStreamEvent.Reasoning r: thinking += r.Delta; break;
                case LlmStreamEvent.Done d: done = d; break;
            }
        }
        Assert.Equal("Hi", text);
        Assert.Equal("Hmm.", thinking);
        Assert.Equal("Hmm.", ReasoningEcho.Reasoning(done!.ProviderState));
    }

    /// <summary>A server that doesn't want reasoning back keeps none, plain JSON or not.</summary>
    [Fact]
    public async Task AServiceThatDoesntWantItBackKeepsNoState()
    {
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Json(
            """{"choices":[{"message":{"role":"assistant","reasoning_content":"thinking","content":"Hi"},"finish_reason":"stop"}]}"""));
        var client = new OpenAiClient(Route("http://spark.local:8002/v1", "qwen3.8"), handler, new RequestAdaptationStore());
        LlmStreamEvent.Done? done = null;
        await foreach (var e in client.StreamAsync(new LlmRequest("", [LlmMessage.User("hi")], [], "qwen3.8")))
            if (e is LlmStreamEvent.Done d) done = d;
        Assert.Null(done!.ProviderState);
    }
}
