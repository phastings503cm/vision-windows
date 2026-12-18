using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using Vision.Core;
using Xunit;

namespace Vision.Core.Tests.Api;

/// <summary>Ported from APIServerSocketTests (APIServerTests.swift): a silent or stalled client gives up its connection after
/// the socket timeout, idle clients don't hold up other requests, and past the connection cap a new one is closed at once.</summary>
public sealed class LocalApiServerConnectionTests
{
    private static LocalApiServer Server(TimeSpan? socketTimeout = null, int maxConnections = 128, ILlmClient? client = null) =>
        new(0, () => client ?? new ScriptedClient(new Turn("hello there")), () => "glm-5.3")
        {
            SocketTimeout = socketTimeout ?? TimeSpan.FromSeconds(30),
            MaxConnections = maxConnections,
        };

    private static async Task<TcpClient> ConnectAsync(int port)
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        return tcp;
    }

    private static async Task<(int Status, string Body)> GetAsync(int port, string path, TimeSpan within)
    {
        using var tcp = await ConnectAsync(port);
        using var stream = tcp.GetStream();
        var request = Encoding.UTF8.GetBytes($"GET {path} HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(request);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var response = await reader.ReadToEndAsync().WaitAsync(within);
        var split = response.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var status = response.Split(' ').ElementAtOrDefault(1) ?? "";
        return (int.TryParse(status, out var code) ? code : 0, split > 0 ? response[(split + 4)..] : "");
    }

    /// <summary>True when the server closed (or reset) <paramref name="tcp"/> within <paramref name="within"/>.</summary>
    private static async Task<bool> ClosedByServer(TcpClient tcp, TimeSpan within)
    {
        var stream = tcp.GetStream();
        var buffer = new byte[64];
        try
        {
            var read = await stream.ReadAsync(buffer).AsTask().WaitAsync(within);
            return read == 0;
        }
        catch (IOException)
        {
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private static async Task WaitUntil(Func<bool> condition, double seconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(20);
    }

    [Fact]
    public async Task ASilentClientIsDisconnectedAfterTheSocketTimeout()
    {
        await using var server = Server(TimeSpan.FromSeconds(1));
        var port = server.Start();
        using var silent = await ConnectAsync(port);
        Assert.True(await ClosedByServer(silent, TimeSpan.FromSeconds(5)), "a client that sends nothing keeps its connection");
        await WaitUntil(() => server.OpenConnections == 0, 5);
        Assert.Equal(0, server.OpenConnections);
    }

    [Fact]
    public async Task AClientThatStopsMidBodyIsDisconnected()
    {
        await using var server = Server(TimeSpan.FromSeconds(1));
        var port = server.Start();
        using var stalled = await ConnectAsync(port);
        var head = Encoding.UTF8.GetBytes(
            "POST /v1/chat/completions HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Type: application/json\r\nContent-Length: 500\r\n\r\n{\"model\":");
        await stalled.GetStream().WriteAsync(head);
        Assert.True(await ClosedByServer(stalled, TimeSpan.FromSeconds(5)), "a client that stops mid-body keeps its connection");
    }

    [Fact]
    public async Task ASlowModelIsNotCutOffByTheSocketTimeout()
    {
        // The clock is off while the answer is made: only the client's own silence counts.
        await using var server = Server(TimeSpan.FromSeconds(1), client: new SlowClient(TimeSpan.FromSeconds(1.6), "took a while"));
        var port = server.Start();
        using var tcp = await ConnectAsync(port);
        using var stream = tcp.GetStream();
        const string json = """{"model":"x","messages":[{"role":"user","content":"hi"}]}""";
        var request = Encoding.UTF8.GetBytes(
            $"POST /v1/chat/completions HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Type: application/json\r\nContent-Length: {json.Length}\r\nConnection: close\r\n\r\n{json}");
        await stream.WriteAsync(request);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var response = await reader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.StartsWith("HTTP/1.1 200", response);
        Assert.Contains("took a while", response);
    }

    [Fact]
    public async Task IdleConnectionsDoNotBlockOtherRequests()
    {
        await using var server = Server();
        var port = server.Start();
        var idle = new List<TcpClient>();
        try
        {
            for (var i = 0; i < 12; i++) idle.Add(await ConnectAsync(port));
            var (status, body) = await GetAsync(port, "/health", TimeSpan.FromSeconds(5));
            Assert.Equal(200, status);
            Assert.Contains("ok", body);
        }
        finally
        {
            foreach (var tcp in idle) tcp.Dispose();
        }
    }

    [Fact]
    public async Task ManyIdleConnectionsDoNotStarveTheServer()
    {
        await using var server = Server();
        var port = server.Start();
        var idle = new List<TcpClient>();
        try
        {
            for (var i = 0; i < 80; i++) idle.Add(await ConnectAsync(port));
            await Task.Delay(500);
            var (status, _) = await GetAsync(port, "/health", TimeSpan.FromSeconds(5));
            Assert.Equal(200, status);
        }
        finally
        {
            foreach (var tcp in idle) tcp.Dispose();
        }
        // Clients that hang up give their place back.
        await WaitUntil(() => server.OpenConnections == 0, 5);
        Assert.Equal(0, server.OpenConnections);
    }

    [Fact]
    public async Task AConnectionPastTheLimitIsClosedAtOnce()
    {
        await using var server = Server(maxConnections: 2);
        var port = server.Start();
        using var first = await ConnectAsync(port);
        using var second = await ConnectAsync(port);
        await WaitUntil(() => server.OpenConnections == 2, 5);
        Assert.Equal(2, server.OpenConnections);
        using var third = await ConnectAsync(port);
        Assert.True(await ClosedByServer(third, TimeSpan.FromSeconds(2)), "the connection past the cap was served");
        Assert.Equal(2, server.OpenConnections);
    }

    /// <summary>Answers after a delay, as a busy model server does.</summary>
    private sealed class SlowClient(TimeSpan delay, string text) : ILlmClient
    {
        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(LlmRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(delay, cancellationToken);
            yield return new LlmStreamEvent.Text(text);
            yield return new LlmStreamEvent.Done([], "stop", null);
        }

        public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(["slow"]);
    }
}
