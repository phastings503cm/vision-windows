using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Vision.Core;

namespace Vision.Core.Tests.Soak;

// MARK: - A real streaming model server on 127.0.0.1
//
// Unlike the app tests' FakeModelServer (an HttpMessageHandler, no socket at all), this is a real TCP listener speaking
// HTTP/1.1 with keep-alive and chunked server-sent events, so the client's connection pool, its socket teardown, the SSE line
// assembly and the per-host request rules are exercised the way a local llama.cpp, vLLM or LM Studio server exercises them.
// Loopback only, so Windows Firewall never asks. Async sockets on the thread pool rather than a thread per connection: the
// server runs inside the process the soak measures, and should add as few threads and handles as it can.
//
// Faults are injected per request (only on requests that carry tools, the chats' own turns): HTTP 429 with Retry-After, HTTP
// 500, a connection dropped mid-stream, a stall mid-stream, a 200 KB answer, and a tool that prints 200 KB. The same server as
// Vision for macOS's SoakModelServer.swift.

/// <summary>How often each fault is injected, per request.</summary>
public sealed record SoakFaults
{
    public double Rate429 { get; init; } = 0.015;
    public double Rate500 { get; init; } = 0.01;
    public double RateDrop { get; init; } = 0.015;
    public double RateStall { get; init; } = 0.004;
    /// <summary>How long a stalled stream hangs.</summary>
    public double StallSeconds { get; init; } = 90;
    public double RateBigText { get; init; } = 0.02;
    public double RateBigToolOutput { get; init; } = 0.05;

    /// <summary>No faults at all.</summary>
    public static SoakFaults None => new() { Rate429 = 0, Rate500 = 0, RateDrop = 0, RateStall = 0, RateBigText = 0, RateBigToolOutput = 0 };
}

/// <summary>What the server has seen and sent (a copy; see <see cref="SoakModelServer.Stats"/>).</summary>
public sealed class SoakServerStats
{
    public int ConnectionsAccepted;
    public int ActiveConnections;
    public int MaxActiveConnections;
    /// <summary>Chat requests being answered right now (headers read, reply not finished).</summary>
    public int ActiveStreams;
    public int MaxActiveStreams;
    public int ChatRequests;
    public int OtherRequests;
    public int ToolCallsSent;
    public int AnswersSent;
    /// <summary>Requests that offered no tools: chat naming, compaction summaries.</summary>
    public int SideRequests;
    public int Injected429;
    public int Injected500;
    public int InjectedDrops;
    public int InjectedStalls;
    public int BigTexts;
    public int BigToolOutputs;
    /// <summary>PTY script: process_start calls sent, and of them how many start a program meant to keep running.</summary>
    public int ProcessStarts;
    public int ProcessLeftRunning;
    public int ProcessReads;
    public int ProcessStops;
    public int LargestRequestBytes;
    public int LastRequestBytes;
    public long BytesOut;
    public int ClientGoneMidStream;
    /// <summary>Of those, requests without tools (naming, summaries) the app cancelled.</summary>
    public int ClientGoneSide;

    public SoakServerStats Copy() => (SoakServerStats)MemberwiseClone();
}

/// <summary>An OpenAI-compatible streaming model server on a real loopback socket (see the file comment).</summary>
public sealed class SoakModelServer : IDisposable
{
    private static readonly byte[] HeaderEnd = "\r\n\r\n"u8.ToArray();

    private readonly Lock _lock = new();
    private readonly SoakServerStats _stats = new();
    private readonly ConcurrentDictionary<long, Socket> _connections = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly CancellationToken _stopped;
    private readonly SoakCommands _commands;
    private TcpListener? _listener;
    private long _nextConnection;
    private volatile bool _isStopped;

    /// <param name="tokensPerSecond">Answer speed per stream; 0 = as fast as the socket takes it.</param>
    /// <param name="contextWindow">The context window GET /v1/models reports.</param>
    /// <param name="shell">The shell the chats' commands run in (the default agent shell's when null).</param>
    public SoakModelServer(SoakFaults? faults = null, SoakScript script = SoakScript.Mixed, double tokensPerSecond = 150,
                           int contextWindow = 64_000, ShellKind? shell = null)
    {
        Faults = faults ?? new SoakFaults();
        Script = script;
        TokensPerSecond = tokensPerSecond;
        ContextWindow = contextWindow;
        Shell = shell ?? AgentShell.Default.Kind;
        _commands = SoakCommands.For(Shell);
        _stopped = _stopping.Token;
    }

    public SoakFaults Faults { get; }
    public SoakScript Script { get; }
    public double TokensPerSecond { get; }
    public int ContextWindow { get; }
    public ShellKind Shell { get; }
    public int Port { get; private set; }
    public string BaseUrl => $"http://127.0.0.1:{Port}/v1";

    public SoakServerStats Stats
    {
        get
        {
            lock (_lock) return _stats.Copy();
        }
    }

    public void Start()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(256);
        _listener = listener;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(() => AcceptLoopAsync(listener));
    }

    /// <summary>Close the listener and every open connection (a stream in flight sees its socket go).</summary>
    public void Stop()
    {
        if (_isStopped) return;
        _isStopped = true;
        _stopping.Cancel();
        try
        {
            _listener?.Stop();
        }
        catch (SocketException)
        {
            // Already closed.
        }
        foreach (var socket in _connections.Values) Shut(socket);
    }

    public void Dispose() => Stop();

    private async Task AcceptLoopAsync(TcpListener listener)
    {
        while (!_isStopped)
        {
            Socket socket;
            try
            {
                socket = await listener.AcceptSocketAsync(_stopped).ConfigureAwait(false);
            }
            catch (SocketException) when (!_isStopped)
            {
                continue;
            }
            catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or SocketException or InvalidOperationException)
            {
                return;
            }
            socket.NoDelay = true;
            var id = Interlocked.Increment(ref _nextConnection);
            _connections[id] = socket;
            lock (_lock)
            {
                _stats.ConnectionsAccepted++;
                _stats.ActiveConnections++;
                _stats.MaxActiveConnections = Math.Max(_stats.MaxActiveConnections, _stats.ActiveConnections);
            }
            // Stopped while it was accepted: it goes with the rest.
            if (_isStopped) Shut(socket);
            _ = Task.Run(() => ServeAsync(id, socket));
        }
    }

    // MARK: HTTP

    private sealed record Request(string Method, string Path, byte[] Body);

    /// <summary>What has been read off a keep-alive connection and not used yet.</summary>
    private sealed class Pending
    {
        public byte[] Bytes = new byte[64 * 1024];
        public int Count;

        public Memory<byte> Free(int atLeast)
        {
            if (Bytes.Length - Count < atLeast) Array.Resize(ref Bytes, Math.Max(Bytes.Length * 2, Count + atLeast));
            return Bytes.AsMemory(Count);
        }

        public void Consume(int count)
        {
            Buffer.BlockCopy(Bytes, count, Bytes, 0, Count - count);
            Count -= count;
            // A long chat's request is megabytes: the buffer doesn't keep that size for the connection's life.
            if (Count == 0 && Bytes.Length > 1024 * 1024) Bytes = new byte[64 * 1024];
        }
    }

    private async Task ServeAsync(long id, Socket socket)
    {
        var pending = new Pending();
        try
        {
            while (!_isStopped && await ReadRequestAsync(socket, pending).ConfigureAwait(false) is { } request)
            {
                if (_isStopped) return;
                if (request.Path.EndsWith("/models", StringComparison.Ordinal))
                {
                    lock (_lock) _stats.OtherRequests++;
                    var models = $$"""{"object":"list","data":[{"id":"soak-model","object":"model","max_model_len":{{ContextWindow}}}]}""";
                    if (!await RespondAsync(socket, 200, "OK", models).ConfigureAwait(false)) return;
                    continue;
                }
                if (request.Method != "POST" || !request.Path.EndsWith("/chat/completions", StringComparison.Ordinal))
                {
                    lock (_lock) _stats.OtherRequests++;
                    if (!await RespondAsync(socket, 404, "Not Found", """{"error":"not found"}""").ConfigureAwait(false)) return;
                    continue;
                }
                lock (_lock)
                {
                    _stats.ActiveStreams++;
                    _stats.MaxActiveStreams = Math.Max(_stats.MaxActiveStreams, _stats.ActiveStreams);
                }
                bool keepOpen;
                try
                {
                    keepOpen = await AnswerChatAsync(socket, request.Body).ConfigureAwait(false);
                }
                finally
                {
                    lock (_lock) _stats.ActiveStreams--;
                }
                if (!keepOpen) return;
            }
        }
        catch (Exception error) when (error is SocketException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The client went, or the server is stopping.
        }
        finally
        {
            _connections.TryRemove(id, out _);
            Shut(socket);
            socket.Dispose();
            lock (_lock) _stats.ActiveConnections--;
        }
    }

    /// <summary>One request off a keep-alive connection (headers up to the blank line, then Content-Length bytes); null when
    /// the client closed it.</summary>
    private async Task<Request?> ReadRequestAsync(Socket socket, Pending pending)
    {
        int headerEnd;
        while ((headerEnd = pending.Bytes.AsSpan(0, pending.Count).IndexOf(HeaderEnd)) < 0)
        {
            if (!await ReceiveAsync(socket, pending).ConfigureAwait(false)) return null;
        }
        var lines = Encoding.Latin1.GetString(pending.Bytes, 0, headerEnd).Split("\r\n");
        var requestLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (requestLine.Length < 2) return null;
        var length = 0;
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0 && line[..colon].Trim().Equals("content-length", StringComparison.OrdinalIgnoreCase))
                _ = int.TryParse(line[(colon + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out length);
        }
        var bodyStart = headerEnd + HeaderEnd.Length;
        while (pending.Count - bodyStart < length)
        {
            if (!await ReceiveAsync(socket, pending).ConfigureAwait(false)) return null;
        }
        var body = pending.Bytes.AsSpan(bodyStart, length).ToArray();
        pending.Consume(bodyStart + length);
        var target = requestLine[1];
        var query = target.IndexOf('?');
        return new Request(requestLine[0], query < 0 ? target : target[..query], body);
    }

    private async Task<bool> ReceiveAsync(Socket socket, Pending pending)
    {
        var read = await socket.ReceiveAsync(pending.Free(64 * 1024), SocketFlags.None, _stopped).ConfigureAwait(false);
        if (read <= 0) return false;
        pending.Count += read;
        return true;
    }

    private async Task<bool> SendAllAsync(Socket socket, ReadOnlyMemory<byte> data)
    {
        var sent = 0;
        try
        {
            while (sent < data.Length)
            {
                var n = await socket.SendAsync(data[sent..], SocketFlags.None, _stopped).ConfigureAwait(false);
                if (n <= 0) return false;
                sent += n;
            }
            return true;
        }
        catch (Exception error) when (error is SocketException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            return false;
        }
        finally
        {
            lock (_lock) _stats.BytesOut += sent;
        }
    }

    private Task<bool> RespondAsync(Socket socket, int status, string reason, string body, string contentType = "application/json",
                                    string extra = "")
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {bytes.Length}\r\n{extra}Connection: keep-alive\r\n\r\n";
        byte[] reply = [.. Encoding.ASCII.GetBytes(head), .. bytes];
        return SendAllAsync(socket, reply);
    }

    /// <summary>One SSE event: "data: " + the JSON + a blank line.</summary>
    private static byte[] SseLine(JsonNode json) => Encoding.UTF8.GetBytes("data: " + json.ToJsonString() + "\n\n");

    /// <summary>One HTTP/1.1 chunk: its length in hex, the bytes, CRLF.</summary>
    private static byte[] Chunk(byte[] payload) =>
        [.. Encoding.ASCII.GetBytes(payload.Length.ToString("x", CultureInfo.InvariantCulture) + "\r\n"), .. payload, .. "\r\n"u8];

    private static void Shut(Socket socket)
    {
        try
        {
            socket.Shutdown(SocketShutdown.Both);
        }
        catch (Exception error) when (error is SocketException or ObjectDisposedException)
        {
            // Already gone.
        }
    }

    // MARK: Answering

    /// <summary>Answers one chat request. False when the connection must close.</summary>
    private async Task<bool> AnswerChatAsync(Socket socket, byte[] body)
    {
        var seen = SoakScripts.Look(body);
        lock (_lock)
        {
            _stats.ChatRequests++;
            _stats.LastRequestBytes = body.Length;
            _stats.LargestRequestBytes = Math.Max(_stats.LargestRequestBytes, body.Length);
        }
        var roll = Random.Shared.NextDouble();
        // HTTP-level faults, only on requests carrying tools (the chats' own turns).
        if (seen.HasTools)
        {
            if (roll < Faults.Rate429)
            {
                lock (_lock) _stats.Injected429++;
                return await RespondAsync(socket, 429, "Too Many Requests",
                    """{"error":{"message":"Rate limit reached, please retry","type":"rate_limit"}}""",
                    extra: "Retry-After: 1\r\n").ConfigureAwait(false);
            }
            if (roll < Faults.Rate429 + Faults.Rate500)
            {
                lock (_lock) _stats.Injected500++;
                return await RespondAsync(socket, 500, "Internal Server Error",
                    """{"error":{"message":"upstream exploded","type":"server_error"}}""").ConfigureAwait(false);
            }
        }
        var dropRoll = Random.Shared.NextDouble();
        var stallRoll = Random.Shared.NextDouble();
        var willDrop = seen.HasTools && dropRoll < Faults.RateDrop;
        var willStall = seen.HasTools && !willDrop && stallRoll < Faults.RateStall;

        const string head = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-cache\r\n"
                            + "Transfer-Encoding: chunked\r\nConnection: keep-alive\r\n\r\n";
        if (!await SendAllAsync(socket, Encoding.ASCII.GetBytes(head)).ConfigureAwait(false)) return false;

        var turnSeed = SoakScripts.Fnv(seen.LastUser);
        var plan = Script == SoakScript.Pty ? SoakScripts.PtyPlan(seen, turnSeed >> 11, _commands) : [];
        var wantedRounds = Script == SoakScript.Pty ? plan.Count : (int)(turnSeed % 5);   // 0…4 tool rounds this turn
        var reqSeed = SoakScripts.RequestSeed(turnSeed, seen.RoundsThisTurn);
        var callTools = seen.HasTools && seen.RoundsThisTurn < wantedRounds;
        List<string> tokens;
        var big = false;
        if (!seen.HasTools)
        {
            lock (_lock) _stats.SideRequests++;
            tokens = SoakScripts.Text(12, reqSeed);
        }
        else if (callTools)
        {
            tokens = SoakScripts.Text(30, reqSeed);
        }
        else if (Random.Shared.NextDouble() < Faults.RateBigText)
        {
            big = true;
            lock (_lock) _stats.BigTexts++;
            tokens = SoakScripts.Text(50_000, reqSeed);   // ~200 KB
        }
        else
        {
            tokens = SoakScripts.Text(150 + (int)(reqSeed % 250), reqSeed);
        }

        // The text: one token per delta at TokensPerSecond (a big answer goes in 500-token deltas, 20 a second: a flood of
        // text, not a five-minute stream). Paced against the clock, so the rate holds however long a send took — and with
        // Windows' 15.6 ms timer, two or three deltas go per tick at 150 tokens a second.
        var perDelta = big ? 500 : 1;
        var interval = TokensPerSecond > 0 ? (big ? 0.05 : perDelta / TokensPerSecond) : 0;
        var deltas = Math.Max(1, tokens.Count / perDelta);
        var dropAt = willDrop ? Random.Shared.Next(1, deltas + 1) : -1;
        var stallAt = willStall ? Random.Shared.Next(1, deltas + 1) : -1;
        var index = 0;
        var deltaNumber = 0;
        var clock = Stopwatch.StartNew();
        var piece = new StringBuilder();
        while (index < tokens.Count)
        {
            piece.Clear();
            for (var i = index; i < Math.Min(tokens.Count, index + perDelta); i++) piece.Append(tokens[i]);
            index += perDelta;
            deltaNumber++;
            var line = SseLine(new JsonObject
            {
                ["id"] = "soak",
                ["object"] = "chat.completion.chunk",
                ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = new JsonObject { ["content"] = piece.ToString() } }),
            });
            if (!await SendAllAsync(socket, Chunk(line)).ConfigureAwait(false))
            {
                lock (_lock)
                {
                    _stats.ClientGoneMidStream++;
                    if (!seen.HasTools) _stats.ClientGoneSide++;
                }
                return false;
            }
            if (deltaNumber == dropAt)
            {
                lock (_lock) _stats.InjectedDrops++;
                Shut(socket);
                return false;
            }
            try
            {
                if (deltaNumber == stallAt)
                {
                    lock (_lock) _stats.InjectedStalls++;
                    await Task.Delay(TimeSpan.FromSeconds(Faults.StallSeconds), _stopped).ConfigureAwait(false);
                }
                if (interval > 0)
                {
                    var wait = deltaNumber * interval - clock.Elapsed.TotalSeconds;
                    if (wait > 0) await Task.Delay(TimeSpan.FromSeconds(wait), _stopped).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            if (_isStopped) return false;
        }

        var tail = new List<byte>();
        var usage = new JsonObject { ["prompt_tokens"] = body.Length / 4, ["completion_tokens"] = tokens.Count };
        if (callTools)
        {
            List<SoakCall> calls;
            if (Script == SoakScript.Pty)
            {
                var call = plan[seen.RoundsThisTurn];
                calls = [call];
                lock (_lock)
                {
                    switch (call.Name)
                    {
                        case "process_start":
                            _stats.ProcessStarts++;
                            if (call.Description == "watcher") _stats.ProcessLeftRunning++;
                            break;
                        case "process_read": _stats.ProcessReads++; break;
                        case "process_stop": _stats.ProcessStops++; break;
                    }
                }
            }
            else
            {
                calls = [ToolCall(seen.RoundsThisTurn, reqSeed)];
                // Now and then two calls in one reply.
                if (SoakScripts.Parallel(reqSeed)) calls.Add(ToolCall(seen.RoundsThisTurn + 1, reqSeed >> 3));
            }
            for (var i = 0; i < calls.Count; i++)
            {
                var arguments = calls[i].Arguments.ToJsonString();
                tail.AddRange(Chunk(SseLine(ToolDelta(new JsonObject
                {
                    ["index"] = i,
                    ["id"] = $"call_{reqSeed % 1_000_000}_{i}",
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = calls[i].Name, ["arguments"] = "" },
                }))));
                // The arguments in three pieces, as real servers split them.
                var third = Math.Max(1, arguments.Length / 3);
                for (var at = 0; at < arguments.Length; at += third)
                {
                    tail.AddRange(Chunk(SseLine(ToolDelta(new JsonObject
                    {
                        ["index"] = i,
                        ["function"] = new JsonObject { ["arguments"] = arguments.Substring(at, Math.Min(third, arguments.Length - at)) },
                    }))));
                }
            }
            lock (_lock) _stats.ToolCallsSent += calls.Count;
            tail.AddRange(Chunk(SseLine(Finish("tool_calls", usage))));
        }
        else
        {
            lock (_lock) _stats.AnswersSent++;
            tail.AddRange(Chunk(SseLine(Finish("stop", usage))));
        }
        tail.AddRange(Chunk("data: [DONE]\n\n"u8.ToArray()));
        tail.AddRange("0\r\n\r\n"u8.ToArray());
        return await SendAllAsync(socket, tail.ToArray()).ConfigureAwait(false);
    }

    /// <summary>The mixed script's call for a round, counting a big-output one.</summary>
    private SoakCall ToolCall(int round, ulong seed)
    {
        var (call, big) = SoakScripts.ToolCall(round, seed, Faults.RateBigToolOutput, _commands);
        if (big) lock (_lock) _stats.BigToolOutputs++;
        return call;
    }

    private static JsonObject ToolDelta(JsonObject call) => new()
    {
        ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = new JsonObject { ["tool_calls"] = new JsonArray(call) } }),
    };

    private static JsonObject Finish(string reason, JsonObject usage) => new()
    {
        ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = new JsonObject(), ["finish_reason"] = reason }),
        ["usage"] = usage.DeepClone(),
    };
}
