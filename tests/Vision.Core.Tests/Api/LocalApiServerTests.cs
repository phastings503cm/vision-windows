using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Vision.Core;
using Xunit;

namespace Vision.Core.Tests.Api;

/// <summary>The local API server: an OpenAI-shaped endpoint over the harness's primary model, bound to loopback only. It is
/// exercised here over a real socket on a free port, with a scripted model behind it.</summary>
public sealed class LocalApiServerTests
{
    private static LocalApiServer Server(ScriptedClient? client = null, string model = "glm-5.3") =>
        new(0, () => client ?? new ScriptedClient(new Turn("hello there")), () => model);

    private static async Task<(int Status, string Body, string ContentType)> SendAsync(int port, string request)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        using var stream = tcp.GetStream();
        var bytes = Encoding.UTF8.GetBytes(request);
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var response = await reader.ReadToEndAsync();
        var split = response.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var head = split > 0 ? response[..split] : response;
        var body = split > 0 ? response[(split + 4)..] : "";
        var status = head.Split(' ').ElementAtOrDefault(1) ?? "";
        var type = head.Split("\r\n").FirstOrDefault(l => l.StartsWith("Content-Type:", StringComparison.OrdinalIgnoreCase))?[13..].Trim() ?? "";
        return (int.TryParse(status, out var code) ? code : 0, body, type);
    }

    private static string Get(string path) => $"GET {path} HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n";

    private static string Post(string path, string json) =>
        $"POST {path} HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(json)}\r\nConnection: close\r\n\r\n{json}";

    [Fact]
    public async Task HealthSaysOKAndTheModel()
    {
        var server = Server();
        var port = server.Start();
        try
        {
            var (status, body, type) = await SendAsync(port, Get("/health"));
            Assert.Equal(200, status);
            Assert.Contains("application/json", type);
            using var doc = JsonDocument.Parse(body);
            Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal("glm-5.3", doc.RootElement.GetProperty("model").GetString());
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task ModelsListsTheOneDefault()
    {
        var server = Server();
        var port = server.Start();
        try
        {
            var (status, body, _) = await SendAsync(port, Get("/v1/models"));
            Assert.Equal(200, status);
            using var doc = JsonDocument.Parse(body);
            Assert.Equal("list", doc.RootElement.GetProperty("object").GetString());
            var data = doc.RootElement.GetProperty("data");
            Assert.Equal(1, data.GetArrayLength());
            Assert.Equal("glm-5.3", data[0].GetProperty("id").GetString());
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task ACompletionAnswersInTheOpenAiShape()
    {
        var server = Server(new ScriptedClient(new Turn("hello there")));
        var port = server.Start();
        try
        {
            var (status, body, _) = await SendAsync(port,
                Post("/v1/chat/completions", """{"model":"x","messages":[{"role":"user","content":"hi"}]}"""));
            Assert.Equal(200, status);
            using var doc = JsonDocument.Parse(body);
            Assert.Equal("chat.completion", doc.RootElement.GetProperty("object").GetString());
            Assert.Equal("hello there", doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());
            Assert.Equal("stop", doc.RootElement.GetProperty("choices")[0].GetProperty("finish_reason").GetString());
            Assert.True(doc.RootElement.GetProperty("usage").GetProperty("total_tokens").GetInt32() > 0);
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task ContentAsPartsIsFlattened()
    {
        Assert.Equal("one\ntwo", LocalApiServer.Flatten(
            System.Text.Json.Nodes.JsonNode.Parse("""[{"type":"text","text":"one"},{"type":"text","text":"two"}]""")));
        Assert.Equal("plain", LocalApiServer.Flatten(System.Text.Json.Nodes.JsonNode.Parse("\"plain\"")));
        Assert.Equal("", LocalApiServer.Flatten(null));
    }

    [Fact]
    public async Task StreamingSendsServerSentEvents()
    {
        var server = Server(new ScriptedClient(new Turn("streamed answer")));
        var port = server.Start();
        try
        {
            var (status, body, type) = await SendAsync(port,
                Post("/v1/chat/completions", """{"stream":true,"messages":[{"role":"user","content":"hi"}]}"""));
            Assert.Equal(200, status);
            Assert.Contains("text/event-stream", type);
            Assert.Contains("chat.completion.chunk", body);
            Assert.Contains("streamed answer", body);
            Assert.EndsWith("data: [DONE]\n\n", body);
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task WithNoModelConfiguredItSaysSo()
    {
        var server = new LocalApiServer(0, () => null, () => "");
        var port = server.Start();
        try
        {
            var (status, body, _) = await SendAsync(port, Get("/v1/models"));
            Assert.Equal(503, status);
            using var doc = JsonDocument.Parse(body);
            Assert.Contains("No model is configured", doc.RootElement.GetProperty("error").GetProperty("message").GetString());
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task AnUnknownPathIsA404AndAWrongMethodA405()
    {
        var server = Server();
        var port = server.Start();
        try
        {
            Assert.Equal(404, (await SendAsync(port, Get("/nope"))).Status);
            Assert.Equal(405, (await SendAsync(port, Get("/v1/chat/completions"))).Status);
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task ABodyThatIsNotACompletionIsA400()
    {
        var server = Server();
        var port = server.Start();
        try
        {
            var (status, _, _) = await SendAsync(port, Post("/v1/chat/completions", "not json"));
            Assert.Equal(400, status);
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Fact]
    public void TheServerBindsLoopbackOnly()
    {
        var server = Server();
        var port = server.Start();
        try
        {
            // A connection from this machine's LAN address must fail: the listener is on 127.0.0.1.
            var lan = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(i => i.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
            if (lan is null) return; // no network here
            using var tcp = new TcpClient();
            var refused = false;
            try
            {
                var connect = tcp.ConnectAsync(lan, port);
                refused = !connect.Wait(TimeSpan.FromMilliseconds(700)) || !tcp.Connected;
            }
            catch (Exception error) when (error is SocketException or AggregateException)
            {
                refused = true;
            }
            Assert.True(refused, "the server answered on a LAN address");
        }
        finally
        {
            server.Stop();
        }
    }

    [Fact]
    public void StopStopsListening()
    {
        var server = Server();
        var port = server.Start();
        Assert.True(server.IsRunning);
        server.Stop();
        Assert.False(server.IsRunning);
        Assert.ThrowsAny<Exception>(() =>
        {
            using var tcp = new TcpClient();
            tcp.ConnectAsync(IPAddress.Loopback, port).Wait(TimeSpan.FromMilliseconds(500));
            if (!tcp.Connected) throw new SocketException();
        });
    }
}
