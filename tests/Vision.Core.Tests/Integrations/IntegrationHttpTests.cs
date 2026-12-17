using System.Net;
using System.Text;

namespace Vision.Core.Tests.IntegrationTests;

/// <summary>How the integration calls say what went wrong: a sentence per HTTP status with the service's own words when it
/// gave any, and never the key.</summary>
public sealed class IntegrationHttpTests
{
    private static byte[] B(string text) => Encoding.UTF8.GetBytes(text);

    [Fact]
    public void EachStatusSaysWhatToDoNext()
    {
        var none = Array.Empty<byte>();
        Assert.Equal("Meshy didn't accept the API key. Check it in Settings › Integrations.", IntegrationHttp.Failure(401, none, "Meshy"));
        Assert.Equal("Meshy says the account is out of credits or needs a paid plan.", IntegrationHttp.Failure(402, none, "Meshy"));
        Assert.Equal("ElevenLabs refused this request. The key may be limited to some endpoints or IP addresses.", IntegrationHttp.Failure(403, none, "ElevenLabs"));
        Assert.Equal("Meshy has no such thing.", IntegrationHttp.Failure(404, none, "Meshy"));
        Assert.Equal("Meshy didn't accept the request.", IntegrationHttp.Failure(400, none, "Meshy"));
        Assert.Equal("Meshy didn't accept the request.", IntegrationHttp.Failure(422, none, "Meshy"));
        Assert.Equal("Meshy is rate limiting this key. Wait a moment and try again.", IntegrationHttp.Failure(429, none, "Meshy"));
        Assert.Equal("Meshy answered HTTP 503.", IntegrationHttp.Failure(503, none, "Meshy"));
    }

    [Fact]
    public void TheServicesOwnWordsAreQuoted()
    {
        Assert.Equal("ElevenLabs didn't accept the API key (Invalid API key). Check it in Settings › Integrations.",
            IntegrationHttp.Failure(401, B("""{"detail":{"message":"Invalid API key"}}"""), "ElevenLabs"));
        Assert.Equal("x", IntegrationHttp.ServiceMessage(B("""{"detail":"x"}""")));
        Assert.Equal("y", IntegrationHttp.ServiceMessage(B("""{"error":{"message":"y"}}""")));
        Assert.Equal("z", IntegrationHttp.ServiceMessage(B("""{"error":"z"}""")));
        Assert.Equal("first", IntegrationHttp.ServiceMessage(B("""{"message":"first","detail":"second"}""")));
        Assert.Equal("Service Unavailable", IntegrationHttp.ServiceMessage(B("  Service Unavailable\n")));
        Assert.Null(IntegrationHttp.ServiceMessage(B("<html><body>502 Bad Gateway</body></html>"))); // an HTML page says nothing useful
        Assert.Null(IntegrationHttp.ServiceMessage(B("""{"code":7}""")));
        Assert.Null(IntegrationHttp.ServiceMessage([]));
        Assert.Equal(300, IntegrationHttp.ServiceMessage(B(new string('a', 1_000)))!.Length);
    }

    [Fact]
    public async Task ATransportFailureNamesTheService()
    {
        var handler = new FakeHttpHandler(_ => throw new HttpRequestException("No such host is known."));
        var error = await Assert.ThrowsAsync<IntegrationException>(() => new MeshyClient(IntegrationTesting.MeshyKey, handler).BalanceAsync());
        Assert.Equal("Couldn't reach Meshy: No such host is known.", error.Message);
        Assert.Null(error.Status);
        Assert.False(error.IsBadKey);
    }

    [Fact]
    public async Task ABadKeyIsTold()
    {
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Json("""{"message":"Invalid API key"}""", HttpStatusCode.Unauthorized));
        var error = await Assert.ThrowsAsync<IntegrationException>(() => new MeshyClient(IntegrationTesting.MeshyKey, handler).BalanceAsync());
        Assert.True(error.IsBadKey);
        Assert.Equal(401, error.Status);
        IntegrationTesting.NoKeyAnywhere(error.Message);
    }

    [Fact]
    public async Task StoppingPassesThroughAsCancellation()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Json("""{"balance":1}"""));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new MeshyClient(IntegrationTesting.MeshyKey, handler).BalanceAsync(cts.Token));
    }
}
