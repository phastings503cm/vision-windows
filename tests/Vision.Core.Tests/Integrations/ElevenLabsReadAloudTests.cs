using static Vision.Core.Tests.IntegrationTests.IntegrationTesting;
using Answer = Vision.Core.Tests.IntegrationTests.IntegrationStub.Answer;

namespace Vision.Core.Tests.IntegrationTests;

/// <summary>Read Aloud's ElevenLabs audio: the chosen voice and model, the default voice when none is chosen, where to add a key,
/// and a stop that comes back as a cancellation rather than a failure (a failure makes the Windows voice take over and says
/// so; a stop must say nothing).</summary>
public sealed class ElevenLabsReadAloudTests
{
    private static readonly byte[] Audio = [0x49, 0x44, 0x33, 0x04, 0x00];

    [Fact]
    public async Task TheChosenVoiceAndModelRead()
    {
        var stub = new IntegrationStub(new()
        {
            ["api.elevenlabs.io/v1/text-to-speech/voice-7"] = [Answer.Bytes(Audio, "audio/mpeg")],
        });
        var audio = await ElevenLabsReadAloud.FetchAsync(Keys(), "Hello there.", new SpeechDefaults("voice-7", "Aria", "eleven_v4"), handler: stub.Handler);
        Assert.Equal(Audio, audio);
        var request = stub.Requests.Single();
        Assert.Equal(ElevenKey, request.Headers["xi-api-key"]);
        Assert.Equal("eleven_v4", (string?)IntegrationStub.Body(request)["model_id"]);
        Assert.Equal("Hello there.", (string?)IntegrationStub.Body(request)["text"]);
    }

    [Fact]
    public async Task WithNothingChosenEldrinReadsWithFlash()
    {
        var stub = new IntegrationStub(new()
        {
            [$"api.elevenlabs.io/v1/text-to-speech/{ElevenLabsClient.FallbackVoice.Id}"] = [Answer.Bytes(Audio, "audio/mpeg")],
        });
        await ElevenLabsReadAloud.FetchAsync(Keys(), "Hi.", new SpeechDefaults(), handler: stub.Handler);
        Assert.Equal(ElevenLabsClient.DefaultModel, (string?)IntegrationStub.Body(stub.Requests.Single())["model_id"]);
    }

    [Fact]
    public async Task WithoutAKeyItSaysWhereToAddOne()
    {
        var error = await Assert.ThrowsAsync<IntegrationException>(() =>
            ElevenLabsReadAloud.FetchAsync(Keys(eleven: false), "Hi.", new SpeechDefaults()));
        Assert.Equal("No ElevenLabs key is saved (Settings › Integrations).", error.Message);
    }

    [Fact]
    public async Task AStopIsACancellationNotAFailure()
    {
        var stub = new IntegrationStub(new()
        {
            [$"api.elevenlabs.io/v1/text-to-speech/{ElevenLabsClient.FallbackVoice.Id}"] = [Answer.Bytes(Audio, "audio/mpeg")],
        });
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ElevenLabsReadAloud.FetchAsync(Keys(), "Hi.", new SpeechDefaults(), stopped.Token, stub.Handler));
        // The client itself, too: an already-cancelled request is a cancellation, not an IntegrationException.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ElevenLabsClient(ElevenKey, stub.Handler).SpeechAsync("Hi.", null, null, cancellationToken: stopped.Token));
        Assert.Empty(stub.Requests); // nothing was sent
    }
}
