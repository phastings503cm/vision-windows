using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Vision.Core.Tests.Api;

/// <summary>The local API server serves every route set up in Vision by name, so another program (Periscope's teacher) can use
/// a big hosted model while the app chats with a small private one. Ported from APIGatewayTests.swift.</summary>
public sealed class ApiGatewayTests
{
    private static readonly ProviderProfile Main = new(ProviderKind.OpenAICompat, "Spark", "http://192.168.1.20:8443/v1", "qwen4-35b-a3b");
    private static readonly ProviderProfile Big = new(ProviderKind.OpenAICompat, "Frontier", "http://127.0.0.1:1/v1", "big-model-1");
    private static readonly ProviderProfile Kimi = new(ProviderKind.OpenAICompat, "Kimi Code", "https://api.kimi.ai/coding/v1", "kimi-for-coding");

    private static LocalApiServer.HttpRequest Request(string method, string path, string body = "")
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var head = Encoding.UTF8.GetBytes($"{method} {path} HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: {bytes.Length}");
        return LocalApiServer.HttpRequest.Parse(head, bytes);
    }

    private static JsonDocument Body(byte[] response)
    {
        var text = Encoding.UTF8.GetString(response);
        return JsonDocument.Parse(text[(text.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..]);
    }

    [Fact]
    public void ARequestNamingARouteGoesToThatRoute()
    {
        ProviderProfile[] routes = [Main, Big, Kimi];
        Assert.Equal("Frontier", LocalApiServer.Resolve("big-model-1", Main, routes)?.Name); // by model id
        Assert.Equal("Kimi Code", LocalApiServer.Resolve("kimi code", Main, routes)?.Name); // by route name, any case
        Assert.Equal("Frontier", LocalApiServer.Resolve(Big.RouteId, Main, routes)?.Name); // by route id
        // No model, "default", or a name Vision doesn't know: the main model, as before.
        Assert.Equal("Spark", LocalApiServer.Resolve(null, Main, routes)?.Name);
        Assert.Equal("Spark", LocalApiServer.Resolve("default", Main, routes)?.Name);
        Assert.Equal("Spark", LocalApiServer.Resolve("gpt-4", Main, routes)?.Name);
        Assert.Null(LocalApiServer.Resolve(null, null, []));
        // With no main model a named route still works.
        Assert.Equal("Frontier", LocalApiServer.Resolve("big-model-1", null, routes)?.Name);
    }

    [Fact]
    public async Task ModelsListsEveryRouteMainFirst()
    {
        var server = new LocalApiServer(0, () => Main, () => [Big, Main, Kimi], _ => new ScriptedClient());
        using var doc = Body(await server.RouteAsync(Request("GET", "/v1/models"), CancellationToken.None));
        var list = doc.RootElement.GetProperty("data").EnumerateArray().ToList();
        Assert.Equal(["qwen4-35b-a3b", "big-model-1", "kimi-for-coding"], list.Select(m => m.GetProperty("id").GetString())); // main first, each once
        Assert.True(list[0].GetProperty("main").GetBoolean());
        Assert.Equal("Frontier", list[1].GetProperty("name").GetString());
        Assert.True(list[0].GetProperty("private").GetBoolean()); // a LAN server is private
        Assert.False(list[2].GetProperty("private").GetBoolean());
        using var health = Body(await server.RouteAsync(Request("GET", "/health"), CancellationToken.None));
        Assert.Equal("qwen4-35b-a3b", health.RootElement.GetProperty("model").GetString());
        Assert.Equal(3, health.RootElement.GetProperty("routes").GetInt32());
    }

    [Fact]
    public void ImagesInDataUrlsBecomeAttachments()
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        var image = LocalApiServer.ImageFromDataUrl("data:image/png;base64," + Convert.ToBase64String(png), 1);
        Assert.Equal(AttachmentKind.Image, image?.Kind);
        Assert.Equal(png, image?.Data);
        Assert.Equal("image-1.png", image?.Name);
        Assert.Null(LocalApiServer.ImageFromDataUrl("https://example.com/cat.png", 2)); // the server fetches nothing
        Assert.Null(LocalApiServer.ImageFromDataUrl("data:image/png,notbase64", 3));
    }

    [Fact]
    public async Task ACompletionGoesToTheNamedRouteWithItsPictures()
    {
        var mainClient = new ScriptedClient(new Turn("from the Spark"));
        var bigClient = new ScriptedClient(new Turn("from the frontier model"));
        var server = new LocalApiServer(0, () => Main, () => [Big], p => p.Model == "big-model-1" ? bigClient : mainClient);
        var png = Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47]);
        var body = $$$"""{"model":"big-model-1","messages":[{"role":"user","content":[{"type":"text","text":"what is this?"},{"type":"image_url","image_url":{"url":"data:image/png;base64,{{{png}}}"}}]}]}""";
        using var doc = Body(await server.RouteAsync(Request("POST", "/v1/chat/completions", body), CancellationToken.None));
        Assert.Equal("from the frontier model", doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());
        Assert.Equal("big-model-1", doc.RootElement.GetProperty("model").GetString());
        Assert.Empty(mainClient.Requests);
        var sent = Assert.Single(bigClient.Requests);
        Assert.Equal("big-model-1", sent.Model);
        var message = Assert.Single(sent.Messages);
        Assert.Equal("what is this?", message.Content);
        Assert.Equal("image-1.png", Assert.Single(message.Attachments!).Name);
        // No model named: the main model, as before.
        using var plain = Body(await server.RouteAsync(Request("POST", "/v1/chat/completions", """{"messages":[{"role":"user","content":"hi"}]}"""), CancellationToken.None));
        Assert.Equal("from the Spark", plain.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());
    }

    [Fact]
    public async Task CompletionForAnUnreachableNamedRouteSaysSo()
    {
        // The named route is served (and fails to connect), rather than silently answering from the main model.
        var main = new ScriptedClient(new Turn("from the Spark"));
        var server = new LocalApiServer(0, () => Main, () => [Big],
            p => p.Model == "big-model-1" ? new FlakyClient(() => new HttpRequestException("Connection refused (127.0.0.1:1)")) : main);
        var text = Encoding.UTF8.GetString(await server.RouteAsync(
            Request("POST", "/v1/chat/completions", """{"model":"big-model-1","messages":[{"role":"user","content":[{"type":"text","text":"hi"}]}]}"""),
            CancellationToken.None));
        Assert.Contains("502", text);
        Assert.Empty(main.Requests);
    }

    [Fact]
    public async Task WithNoRoutesTheGatewaySaysSo()
    {
        var server = new LocalApiServer(0, () => null, () => [], _ => null);
        Assert.Contains("503", Encoding.UTF8.GetString(await server.RouteAsync(Request("GET", "/v1/models"), CancellationToken.None)));
        Assert.Contains("503", Encoding.UTF8.GetString(await server.RouteAsync(Request("POST", "/v1/chat/completions", "{}"), CancellationToken.None)));
    }
}
