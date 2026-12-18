using System.Net;
using System.Text;

namespace Vision.Core.Tests;

/// <summary>A server that answers SGLang's routes without a context length isn't asked them again for ten minutes; one that
/// couldn't be reached, or answered a server error, is (Vision for macOS's notSGLang cache, 289f88c).</summary>
public sealed class SglangProbeCacheTests : IDisposable
{
    /// <summary>Each test talks to a server of its own: the cache is shared by every client in the process.</summary>
    private readonly string _baseUrl = $"http://sglang-{Guid.NewGuid():N}.test:8000/v1";

    public SglangProbeCacheTests() => OpenAiClient.ForgetNotSglang(_baseUrl);

    public void Dispose()
    {
        OpenAiClient.SglangClock = () => DateTimeOffset.UtcNow;
        OpenAiClient.ForgetNotSglang(_baseUrl);
    }

    private ProviderProfile Profile => new(ProviderKind.OpenAICompat, "test", _baseUrl, "test-model");

    /// <summary>/models lists the model without a window; every other route gets <paramref name="other"/>.</summary>
    private static FakeHttpHandler Server(Func<HttpResponseMessage> other) => new(request => request.RequestUri!.AbsolutePath switch
    {
        "/v1/models" => FakeHttpHandler.Json("""{"data":[{"id":"test-model"}]}"""),
        _ => other(),
    });

    private static int ModelInfoAsks(FakeHttpHandler handler) =>
        handler.Requests.Count(r => r.Url.AbsolutePath.EndsWith("/get_model_info", StringComparison.Ordinal));

    private static HttpResponseMessage Status(HttpStatusCode status) =>
        new(status) { Content = new StringContent("nope", Encoding.UTF8) };

    [Fact]
    public async Task AServerAnsweringEveryRouteWithoutAWindowIsAskedOnce()
    {
        var handler = Server(() => Status(HttpStatusCode.NotFound));
        var client = new OpenAiClient(Profile, handler);

        Assert.Null((await client.ModelInfoAsync()).ContextWindow);
        Assert.Null((await client.ModelInfoAsync()).ContextWindow);

        Assert.Equal(2, ModelInfoAsks(handler)); // both get_model_info paths, the first time only
        Assert.Equal(2, handler.Requests.Count(r => r.Url.AbsolutePath == "/v1/models")); // /models is still asked every time
    }

    [Fact]
    public async Task AnotherClientForTheSameServerSharesWhatWasLearned()
    {
        var handler = Server(() => Status(HttpStatusCode.NotFound));
        await new OpenAiClient(Profile, handler).ModelInfoAsync();
        await new OpenAiClient(Profile, handler).ModelInfoAsync();

        Assert.Equal(2, ModelInfoAsks(handler));
    }

    [Fact]
    public async Task AServerErrorIsAskedAgain()
    {
        var handler = Server(() => Status(HttpStatusCode.ServiceUnavailable));
        var client = new OpenAiClient(Profile, handler);

        await client.ModelInfoAsync();
        await client.ModelInfoAsync();

        Assert.Equal(4, ModelInfoAsks(handler));
    }

    [Fact]
    public async Task AServerThatCouldNotBeReachedIsAskedAgain()
    {
        var handler = Server(() => throw new HttpRequestException("connection refused"));
        var client = new OpenAiClient(Profile, handler);

        await client.ModelInfoAsync();
        await client.ModelInfoAsync();

        Assert.Equal(4, ModelInfoAsks(handler));
    }

    [Fact]
    public async Task TenMinutesLaterTheRoutesAreAskedAgain()
    {
        var now = DateTimeOffset.UtcNow;
        OpenAiClient.SglangClock = () => now;
        var handler = Server(() => Status(HttpStatusCode.NotFound));
        var client = new OpenAiClient(Profile, handler);

        await client.ModelInfoAsync();
        now += TimeSpan.FromMinutes(9);
        await client.ModelInfoAsync();
        Assert.Equal(2, ModelInfoAsks(handler));

        now += OpenAiClient.NotSglangFor - TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(1);
        await client.ModelInfoAsync();
        Assert.Equal(4, ModelInfoAsks(handler));
    }

    [Fact]
    public async Task AServerThatReportsAWindowKeepsBeingAsked()
    {
        var handler = new FakeHttpHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/v1/models" => FakeHttpHandler.Json("""{"data":[{"id":"test-model"}]}"""),
            "/get_model_info" => FakeHttpHandler.Json("""{"context_len":131072}"""),
            _ => Status(HttpStatusCode.NotFound),
        });
        var client = new OpenAiClient(Profile, handler);

        Assert.Equal(131_072, (await client.ModelInfoAsync()).ContextWindow);
        Assert.Equal(131_072, (await client.ModelInfoAsync()).ContextWindow);
    }
}
