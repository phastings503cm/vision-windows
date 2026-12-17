using System.Globalization;
using static Vision.Core.Tests.IntegrationTests.IntegrationTesting;
using Answer = Vision.Core.Tests.IntegrationTests.IntegrationStub.Answer;

namespace Vision.Core.Tests.IntegrationTests;

/// <summary>ElevenLabs: what each request carries (the key in its own header and nowhere else), how the account check and
/// the voice list read, and how long text is fitted. Vision for macOS's IntegrationsTests, ElevenLabs part.</summary>
public sealed class ElevenLabsClientTests
{
    /// <summary>Runs <paramref name="body"/> with numbers written the en-US way ("12,000").</summary>
    private static async Task InEnglish(Func<Task> body)
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            await body();
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public async Task RequestsCarryTheKeyInItsOwnHeader()
    {
        var client = new ElevenLabsClient(ElevenKey);
        using var subscription = client.SubscriptionRequest();
        Assert.Equal("https://api.elevenlabs.io/v1/user/subscription", subscription.RequestUri!.ToString());
        Assert.Equal(ElevenKey, subscription.Headers.GetValues("xi-api-key").Single());
        Assert.Null(subscription.Headers.Authorization); // no Bearer header

        using var speech = client.SpeechRequest("Hello there.", "6WwXjDDEMyNmFG95zycZ", "eleven_v4");
        Assert.Equal(HttpMethod.Post, speech.Method);
        Assert.Equal("https://api.elevenlabs.io/v1/text-to-speech/6WwXjDDEMyNmFG95zycZ?output_format=mp3_44100_128", speech.RequestUri!.ToString());
        Assert.Equal("audio/mpeg", speech.Headers.Accept.Single().MediaType);
        var body = System.Text.Json.Nodes.JsonNode.Parse(await speech.Content!.ReadAsStringAsync())!.AsObject();
        Assert.Equal("Hello there.", (string?)body["text"]);
        Assert.Equal("eleven_v4", (string?)body["model_id"]);
        Assert.Equal(["model_id", "text"], body.Select(p => p.Key)); // the keys in order

        using var voices = client.VoicesRequest(nextPageToken: "abc");
        Assert.Equal("/v2/voices", voices.RequestUri!.AbsolutePath);
        Assert.Contains("next_page_token=abc", voices.RequestUri.Query, StringComparison.Ordinal);
        Assert.Contains("page_size=100", voices.RequestUri.Query, StringComparison.Ordinal);
        Assert.DoesNotContain(ElevenLabsClient.Models, m => m.Id.Contains("turbo_v2", StringComparison.Ordinal)); // the deprecated turbo ids aren't offered
        Assert.Equal(40_000, ElevenLabsClient.CharacterLimit("eleven_flash_v2_5"));
        Assert.Equal(5_000, ElevenLabsClient.CharacterLimit("eleven_unknown"));
    }

    [Fact]
    public Task CheckShowsThePlanAndCharacters() => InEnglish(async () =>
    {
        var stub = new IntegrationStub(new()
        {
            ["api.elevenlabs.io/v1/user/subscription"] =
            [
                Answer.Json(200, """{"tier":"creator","character_count":12000,"character_limit":275000,"next_character_count_reset_unix":1798761600,"status":"active"}"""),
            ],
        });
        var check = await IntegrationCheck.RunAsync(Integration.ElevenLabs, ElevenKey, stub.Handler);
        Assert.True(check.Ok);
        Assert.StartsWith("Creator plan · 12,000 of 275,000 characters used · resets ", check.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("status:", check.Message, StringComparison.Ordinal);
        NoKeyAnywhere(check.Message);
        Assert.Equal(ElevenKey, stub.Requests.Single().Headers["xi-api-key"]);
        Assert.False(stub.Requests.Single().Headers.ContainsKey("Authorization"));
    });

    [Fact]
    public void AnAccountThatIsntActiveSaysSo()
    {
        var account = new ElevenLabsAccount(Status: "past_due");
        Assert.Equal("status: past_due", account.Summary);
        Assert.Equal("The key works.", new ElevenLabsAccount().Summary);
        Assert.Equal("The key works. It may not read the account, so its plan and characters aren't shown.", new ElevenLabsAccount(LimitedKey: true).Summary);
    }

    [Fact]
    public async Task AKeyLimitedToSomeEndpointsStillChecksOut()
    {
        var stub = new IntegrationStub(new()
        {
            ["api.elevenlabs.io/v1/user/subscription"] = [Answer.Json(403, """{"detail":{"message":"missing_permissions"}}""")],
            ["api.elevenlabs.io/v1/models"] = [Answer.Json(200, "[]")],
        });
        var account = await new ElevenLabsClient(ElevenKey, stub.Handler).CheckAsync();
        Assert.True(account.LimitedKey);
        Assert.Equal(["/v1/user/subscription", "/v1/models"], stub.Requests.Select(r => r.Url.AbsolutePath));
    }

    [Fact]
    public async Task ABadKeySaysSoWithoutEchoingIt()
    {
        var stub = new IntegrationStub(new()
        {
            ["api.elevenlabs.io/v1/user/subscription"] = [Answer.Json(401, """{"detail":{"message":"Invalid API key"}}""")],
        });
        var check = await IntegrationCheck.RunAsync(Integration.ElevenLabs, ElevenKey, stub.Handler);
        Assert.False(check.Ok);
        Assert.Contains("didn't accept the API key", check.Message, StringComparison.Ordinal);
        Assert.Contains("Invalid API key", check.Message, StringComparison.Ordinal);
        NoKeyAnywhere(check.Message);
    }

    [Fact]
    public async Task AKeyWithAProblemIsNotSentAnywhere()
    {
        var stub = new IntegrationStub();
        var check = await IntegrationCheck.RunAsync(Integration.ElevenLabs, IntegrationTesting.MeshyKey, stub.Handler);
        Assert.False(check.Ok);
        Assert.Equal("That looks like a Meshy key (msy_…). Paste it under Meshy instead.", check.Message);
        Assert.Empty(stub.Requests);
    }

    [Fact]
    public async Task VoicesAreReadPageByPageAndSortedByName()
    {
        var stub = new IntegrationStub(new()
        {
            ["api.elevenlabs.io/v2/voices"] =
            [
                Answer.Json(200, """{"voices":[{"voice_id":"b1","name":"Talia","category":"premade"}],"has_more":true,"next_page_token":"p2"}"""),
                Answer.Json(200, """{"voices":[{"voice_id":"a1","name":"eldrin"},{"voice_id":"b1","name":"Talia"},{"name":"no id"}],"has_more":false}"""),
            ],
        });
        var voices = await new ElevenLabsClient(ElevenKey, stub.Handler).VoicesAsync();
        Assert.Equal(["a1", "b1"], voices.Select(v => v.Id)); // sorted, duplicates and voices without an id dropped
        Assert.Equal("premade", voices[1].Category);
        Assert.Equal(2, stub.Requests.Count);
        Assert.Contains("next_page_token=p2", stub.Requests[1].Url.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SpeechFallsBackToTheDefaultsAndRefusesNothingToSay()
    {
        var stub = new IntegrationStub(new()
        {
            ["api.elevenlabs.io/v1/text-to-speech/6WwXjDDEMyNmFG95zycZ"] = [Answer.Bytes([0x49, 0x44, 0x33], "audio/mpeg")],
        });
        var client = new ElevenLabsClient(ElevenKey, stub.Handler);
        Assert.Equal([0x49, 0x44, 0x33], await client.SpeechAsync("Hi.", null, null));
        Assert.Equal("eleven_flash_v2_5", (string?)IntegrationStub.Body(stub.Requests.Single())["model_id"]);
        var nothing = await Assert.ThrowsAsync<IntegrationException>(() => client.SpeechAsync("   ", null, null));
        Assert.Equal("There's no text to speak.", nothing.Message);
        var noKey = await Assert.ThrowsAsync<IntegrationException>(() => new ElevenLabsClient(" ", stub.Handler).CheckAsync());
        Assert.Equal("No ElevenLabs key is saved.", noKey.Message);
    }

    [Fact]
    public void LongTextIsCutAtASentenceThatFits()
    {
        var text = string.Concat(Enumerable.Repeat("One sentence here. ", 10));
        var cut = ElevenLabsClient.Fit(text, 50);
        Assert.True(cut.Length <= 50);
        Assert.EndsWith(".", cut, StringComparison.Ordinal);
        Assert.Equal("short", ElevenLabsClient.Fit("  short  ", 50));
        // No sentence end in the second half: the plain prefix.
        Assert.Equal("Hi. " + new string('a', 46), ElevenLabsClient.Fit("Hi. " + new string('a', 100), 50));
    }
}
