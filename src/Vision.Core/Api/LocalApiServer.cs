using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Vision.Core;

// MARK: - The local API server
//
// Other programs on this PC may want the harness's models — a script, an editor plugin, a scheduled job, Periscope's teacher —
// without each configuring its own provider. This server exposes a small, OpenAI-shaped endpoint on 127.0.0.1. A request with
// no `model` (or one the server doesn't know) goes to whatever the harness currently has as its main model, live: change the
// model in the app and the next request follows. A request whose `model` names any route set up in Vision — by route name,
// model id or route id — goes to that route (LocalApiServer.Routes.cs), so a program can use a big hosted model as a teacher
// while the app chats with a small private one.
//
//   GET  /health               → {"status":"ok","model":"…"}
//   GET  /v1/models            → OpenAI-style list: the main model first, then every other route
//   POST /v1/chat/completions  → OpenAI-style completion (text and image_url parts)
//
// The socket is bound to loopback only with TcpListener — nothing off this PC can even reach the port — and it needs no
// authentication. The same endpoints, the same shapes and the same words as Vision for macOS (APIServer.swift).

/// <summary>An OpenAI-compatible endpoint over the harness's models.</summary>
public sealed partial class LocalApiServer : IAsyncDisposable
{
    private readonly Lock _lock = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _stop;
    private Task? _accept;

    /// <summary>The port to bind; 0 picks a free one.</summary>
    public int RequestedPort { get; }
    /// <summary>The profile to serve per request — the app hands in a closure that reads the live configuration, so model
    /// changes apply at once.</summary>
    public Func<ILlmClient?> Client { get; }
    /// <summary>The model id to serve, read live with <see cref="Client"/>.</summary>
    public Func<string> Model { get; }

    public int? BoundPort { get; private set; }

    private bool _running;

    public bool IsRunning
    {
        get { lock (_lock) return _running; }
    }

    public string? LastError { get; private set; }

    /// <param name="port">The port to bind (0 = any free one).</param>
    /// <param name="client">The client for the model that is primary right now (null when none is configured).</param>
    /// <param name="model">The model id that client serves, read at request time.</param>
    public LocalApiServer(int port, Func<ILlmClient?> client, Func<string> model)
    {
        RequestedPort = port;
        Client = client;
        Model = model;
    }

    public const string Product = "Vision for Windows";

    /// <summary>How long a client may stay silent mid-request (or not take the response) before its connection is dropped.
    /// Re-armed for every read and every write, like a socket's receive and send timeouts.</summary>
    public TimeSpan SocketTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The most connections served at once; past it, a newly accepted one is closed straight away, so local
    /// clients that connect and never finish can't pile up sockets and request buffers.</summary>
    public int MaxConnections { get; init; } = 128;

    private int _open;

    /// <summary>Connections being served right now.</summary>
    public int OpenConnections => Volatile.Read(ref _open);

    // MARK: Lifecycle

    /// <summary>Start listening on loopback. Returns the bound port.</summary>
    public int Start()
    {
        lock (_lock)
        {
            if (_running && BoundPort is { } bound) return bound;
            var listener = new TcpListener(IPAddress.Loopback, RequestedPort);
            try
            {
                listener.Start();
            }
            catch (SocketException error)
            {
                LastError = $"could not bind 127.0.0.1:{RequestedPort} — {error.Message}";
                throw new InvalidOperationException("The local API server couldn't start: " + LastError, error);
            }
            _listener = listener;
            BoundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            _running = true;
            LastError = null;
            _stop = new CancellationTokenSource();
            var token = _stop.Token;
            _accept = Task.Run(() => AcceptLoopAsync(listener, token), CancellationToken.None);
            return BoundPort.Value;
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            _running = false;
            try { _listener?.Stop(); } catch (SocketException) { }
            _listener = null;
            BoundPort = null;
            _stop?.Cancel();
            _stop = null;
            _accept = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        var accept = _accept;
        Stop();
        if (accept is not null)
        {
            try { await accept.ConfigureAwait(false); }
            catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException) { }
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException or InvalidOperationException)
            {
                break;
            }
            if (Interlocked.Increment(ref _open) > MaxConnections)
            {
                Interlocked.Decrement(ref _open);
                client.Dispose();
                continue;
            }
            _ = Task.Run(() => HandleAsync(client, token), CancellationToken.None);
        }
    }

    // MARK: One connection

    private const int MaxRequestBytes = 10 * 1024 * 1024;

    private async Task HandleAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        {
            // A silent or stalled client (connects and sends nothing, stops mid-body, never reads the answer) gives up its
            // connection after the socket timeout; it holds no thread meanwhile, the I/O is asynchronous.
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
            try
            {
                // Loopback only: the listener is bound to 127.0.0.1, so anything accepted is from this PC. (A socket bound
                // that way cannot be reached from another machine at all.)
                using var stream = client.GetStream();
                var buffer = new List<byte>();
                var chunk = new byte[64 * 1024];
                HttpRequest? request = null;
                while (true)
                {
                    idle.CancelAfter(SocketTimeout);
                    var read = await stream.ReadAsync(chunk, idle.Token).ConfigureAwait(false);
                    if (read <= 0) break;
                    buffer.AddRange(chunk.AsSpan(0, read).ToArray());
                    if (buffer.Count > MaxRequestBytes) return;
                    if (SplitHttp(buffer) is not var (head, body)) continue;
                    request = HttpRequest.Parse(head, body);
                    // Drain the declared body when it arrives across reads.
                    while (request is not null && request.Body.Length < request.ContentLength)
                    {
                        if (buffer.Count > MaxRequestBytes) return;
                        idle.CancelAfter(SocketTimeout);
                        var more = await stream.ReadAsync(chunk, idle.Token).ConfigureAwait(false);
                        if (more <= 0) return;
                        buffer.AddRange(chunk.AsSpan(0, more).ToArray());
                        if (SplitHttp(buffer) is not var (newHead, newBody)) return;
                        request = HttpRequest.Parse(newHead, newBody);
                    }
                    break;
                }
                if (request is null) return;
                // The model may take as long as it takes: the clock is off while the answer is made.
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
                var response = await RouteAsync(request, token).ConfigureAwait(false);
                idle.CancelAfter(SocketTimeout);
                await stream.WriteAsync(response, idle.Token).ConfigureAwait(false);
                await stream.FlushAsync(idle.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // A client that hung up (or went silent) is ordinary.
            }
            finally
            {
                Interlocked.Decrement(ref _open);
            }
        }
    }

    /// <summary>Split a buffered request into head + body once the full header block has arrived. Null = keep buffering.</summary>
    internal static (byte[] Head, byte[] Body)? SplitHttp(List<byte> buffer)
    {
        for (var i = 0; i + 3 < buffer.Count; i++)
        {
            if (buffer[i] != (byte)'\r' || buffer[i + 1] != (byte)'\n' || buffer[i + 2] != (byte)'\r' || buffer[i + 3] != (byte)'\n') continue;
            return (buffer.Take(i).ToArray(), buffer.Skip(i + 4).ToArray());
        }
        return null;
    }

    internal sealed record HttpRequest(string Method, string Path, IReadOnlyDictionary<string, string> Headers, byte[] Body)
    {
        public int ContentLength => Headers.TryGetValue("content-length", out var text) && int.TryParse(text, out var n) ? n : 0;

        public static HttpRequest Parse(byte[] head, byte[] body)
        {
            var text = Encoding.UTF8.GetString(head);
            var lines = text.Split("\r\n");
            var requestLine = lines.FirstOrDefault() ?? "";
            var parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var method = parts.Length > 0 ? parts[0] : "";
            var path = parts.Length > 1 ? parts[1] : "/";
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines.Skip(1))
            {
                var colon = line.IndexOf(':');
                if (colon <= 0) continue;
                headers[line[..colon].Trim().ToLowerInvariant()] = line[(colon + 1)..].Trim();
            }
            return new HttpRequest(method, path, headers, body);
        }
    }

    // MARK: Responses

    internal static byte[] Response(string status, string contentType, byte[] body)
    {
        var head = Encoding.UTF8.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        var output = new byte[head.Length + body.Length];
        head.CopyTo(output, 0);
        body.CopyTo(output, head.Length);
        return output;
    }

    internal static byte[] Json(string status, object value) =>
        Response(status, "application/json", JsonSerializer.SerializeToUtf8Bytes(value));

    internal static byte[] Error(string status, string message, string type = "invalid_request_error") =>
        Json(status, new Dictionary<string, object> { ["error"] = new Dictionary<string, object> { ["message"] = message, ["type"] = type } });

    // MARK: Routing

    /// <summary>Route one request. Separated so it is testable without a socket.</summary>
    internal async Task<byte[]> RouteAsync(HttpRequest request, CancellationToken token)
    {
        var path = request.Path.Split('?')[0];
        return (request.Method, path) switch
        {
            ("GET", "/health") => Json("200 OK", new Dictionary<string, object?>
            {
                ["status"] = "ok",
                ["model"] = HealthModel(),
                ["server"] = Product,
                ["routes"] = RouteCount(),
            }),
            ("GET", "/v1/models") when IsGateway => ModelsList(),
            ("GET", "/v1/models") => Client() is null
                ? Error("503 Service Unavailable", "No model is configured.", "server_error")
                : Json("200 OK", new Dictionary<string, object?>
                {
                    ["object"] = "list",
                    ["data"] = new object[]
                    {
                        new Dictionary<string, object?> { ["id"] = Model(), ["object"] = "model", ["owned_by"] = Product },
                    },
                }),
            ("POST", "/v1/chat/completions") => await HandleCompletionAsync(request, token).ConfigureAwait(false),
            (_, "/health") or (_, "/v1/models") or (_, "/v1/chat/completions") =>
                Error("405 Method Not Allowed", $"Wrong method for {path}"),
            _ => Error("404 Not Found", $"Unknown path {path}"),
        };
    }

    /// <summary>The completion endpoint: translate OpenAI's request shape to the harness's request and send the answer back,
    /// buffered or as SSE.</summary>
    private async Task<byte[]> HandleCompletionAsync(HttpRequest request, CancellationToken token)
    {
        System.Text.Json.Nodes.JsonObject? body;
        try
        {
            body = System.Text.Json.Nodes.JsonNode.Parse(Encoding.UTF8.GetString(request.Body)) as System.Text.Json.Nodes.JsonObject;
        }
        catch (Exception error) when (error is JsonException or ArgumentException)
        {
            body = null;
        }
        // The route the request's `model` names, or the main model (LocalApiServer.Routes.cs).
        var (client, model) = ClientFor(body?["model"] is System.Text.Json.Nodes.JsonValue named && named.TryGetValue<string>(out var name) ? name : null);
        if (client is null) return Error("503 Service Unavailable", "No model is configured.", "server_error");
        if (body is null) return Error("400 Bad Request", "Body is not a chat completion request.");

        var messages = new List<LlmMessage>();
        var imageCount = 0;
        if (body["messages"] is System.Text.Json.Nodes.JsonArray incoming)
        {
            foreach (var node in incoming.OfType<System.Text.Json.Nodes.JsonObject>())
            {
                var role = node["role"]?.GetValue<string>() ?? "user";
                var said = Flatten(node["content"]);
                messages.Add(role switch
                {
                    "assistant" => LlmMessage.Assistant(said),
                    "system" => LlmMessage.SystemText(said),
                    _ => LlmMessage.User(said, Images(node["content"], ref imageCount)),
                });
            }
        }
        // A top-level `system` (some clients send it) becomes the system prompt.
        var systemPrompt = body["system"]?.GetValue<string>() ?? "";
        if (messages.Count > 0 && messages[0].Role == MessageRole.System)
        {
            if (systemPrompt.Length == 0) systemPrompt = messages[0].Content ?? "";
            messages.RemoveAt(0);
        }
        var temperature = body["temperature"] is { } temperatureNode && temperatureNode.GetValueKind() == JsonValueKind.Number
            ? temperatureNode.GetValue<double>()
            : (double?)null;
        var maxTokens = body["max_tokens"] is { } maxNode && maxNode.GetValueKind() == JsonValueKind.Number
            ? maxNode.GetValue<int>()
            : (int?)null;
        var stream = body["stream"] is { } streamNode && streamNode.GetValueKind() == JsonValueKind.True;
        var llmRequest = new LlmRequest(systemPrompt, messages, [], model, temperature, maxTokens, null);
        var id = "chatcmpl-vision-" + Guid.NewGuid().ToString("N")[..8];
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var text = new StringBuilder();
        LlmUsage? usage = null;
        try
        {
            await foreach (var ev in client.StreamAsync(llmRequest, token).ConfigureAwait(false))
            {
                if (ev is LlmStreamEvent.Text delta) text.Append(delta.Delta);
                if (ev is LlmStreamEvent.Done done) usage = done.Usage;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            return Error("502 Bad Gateway", "The model call failed: " + error.Message, "server_error");
        }
        var answer = text.ToString();

        if (stream)
        {
            var buffer = new StringBuilder("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n");
            for (var start = 0; start < answer.Length; start += 256)
            {
                var slice = answer.Substring(start, Math.Min(256, answer.Length - start));
                var chunk = new Dictionary<string, object?>
                {
                    ["id"] = id, ["object"] = "chat.completion.chunk", ["created"] = created, ["model"] = model,
                    ["choices"] = new object[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["index"] = 0,
                            ["delta"] = new Dictionary<string, object?> { ["content"] = slice },
                            ["finish_reason"] = null,
                        },
                    },
                };
                buffer.Append("data: ").Append(JsonSerializer.Serialize(chunk)).Append("\n\n");
            }
            var final = new Dictionary<string, object?>
            {
                ["id"] = id, ["object"] = "chat.completion.chunk", ["created"] = created, ["model"] = model,
                ["choices"] = new object[]
                {
                    new Dictionary<string, object?>
                    {
                        ["index"] = 0,
                        ["delta"] = new Dictionary<string, object?>(),
                        ["finish_reason"] = "stop",
                    },
                },
            };
            buffer.Append("data: ").Append(JsonSerializer.Serialize(final)).Append("\n\ndata: [DONE]\n\n");
            return Encoding.UTF8.GetBytes(buffer.ToString());
        }

        var promptTokens = usage?.PromptTokens ?? (systemPrompt.Length + messages.Sum(m => (m.Content ?? "").Length)) / 4;
        var completionTokens = usage?.CompletionTokens ?? answer.Length / 4;
        return Json("200 OK", new Dictionary<string, object?>
        {
            ["id"] = id, ["object"] = "chat.completion", ["created"] = created, ["model"] = model,
            ["choices"] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["index"] = 0,
                    ["message"] = new Dictionary<string, object?> { ["role"] = "assistant", ["content"] = answer },
                    ["finish_reason"] = "stop",
                },
            },
            ["usage"] = new Dictionary<string, object?>
            {
                ["prompt_tokens"] = promptTokens,
                ["completion_tokens"] = completionTokens,
                ["total_tokens"] = promptTokens + completionTokens,
            },
        });
    }

    /// <summary>`content` is a string or an array of typed parts.</summary>
    internal static string Flatten(System.Text.Json.Nodes.JsonNode? content) => content switch
    {
        null => "",
        System.Text.Json.Nodes.JsonValue value when value.TryGetValue<string>(out var text) => text,
        System.Text.Json.Nodes.JsonArray parts => string.Join("\n", parts.OfType<System.Text.Json.Nodes.JsonObject>()
            .Select(p => p["text"]?.GetValue<string>() ?? "")
            .Where(t => t.Length > 0)),
        _ => "",
    };
}
