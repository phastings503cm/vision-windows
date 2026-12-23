using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Vision.Core.Tests;

/// <summary>A model server that answers with headers and, optionally, some of a reply — then goes silent until the request
/// is cancelled (a server that died mid-reply, a socket left half-open by sleep), or sends the rest after a delay.</summary>
internal sealed class StallingStream(string first, string? rest, TimeSpan delay) : Stream
{
    private readonly byte[] _first = Encoding.UTF8.GetBytes(first);
    private readonly byte[]? _rest = rest is null ? null : Encoding.UTF8.GetBytes(rest);
    private int _position;
    private bool _waited;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_position < _first.Length) return Copy(_first, _position, buffer);
        if (_rest is null)
        {
            // Nothing more, ever: only a cancel ends it.
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        if (!_waited)
        {
            await Task.Delay(delay, cancellationToken);
            _waited = true;
        }
        var at = _position - _first.Length;
        return at < _rest.Length ? Copy(_rest, at, buffer) : 0;
    }

    private int Copy(byte[] source, int at, Memory<byte> buffer)
    {
        var n = Math.Min(buffer.Length, source.Length - at);
        source.AsMemory(at, n).CopyTo(buffer);
        _position += n;
        return n;
    }

    /// <summary>One SSE content delta.</summary>
    public static string Delta(string text) =>
        "data: " + new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["delta"] = new JsonObject { ["content"] = text } }) }.ToJsonString() + "\n\n";

    public const string End = "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";

    /// <summary>A server answering every request this way.</summary>
    public static FakeHttpHandler Server(string first, string? rest = null, double delaySeconds = 0, int status = 200,
                                         IReadOnlyDictionary<string, string>? headers = null) =>
        new(_ =>
        {
            var content = new StreamContent(new StallingStream(first, rest, TimeSpan.FromSeconds(delaySeconds)));
            content.Headers.ContentType = new MediaTypeHeaderValue(status == 200 ? "text/event-stream" : "application/json");
            var response = new HttpResponseMessage((HttpStatusCode)status) { Content = content };
            foreach (var (name, value) in headers ?? new Dictionary<string, string>()) response.Headers.TryAddWithoutValidation(name, value);
            return response;
        });
}

/// <summary>Ported from ModelRequestsTests.swift: model requests that hold up under many chats at once — the mid-reply stall
/// watchdog and its lengthening limit, cancelling everything after a long sleep, Retry-After and used-up quotas, the shared
/// cool-down, the retry wait's spread, and the per-host request gate. They change process-wide state (the cool-down, the
/// learned limits, the in-flight requests), so they run apart from the parallel tests.</summary>
[Collection(SerialStaticState.Name)]
public sealed class ModelRequestsTests : IDisposable
{
    public void Dispose()
    {
        OpenAiClient.StreamIdleLimit = TimeSpan.FromSeconds(150);
        OpenAiClient.IdleLimits.Reset();
        RouteCooldown.Shared.Reset();
    }

    private static ProviderProfile Route(string host, int? limit = null) =>
        new(ProviderKind.OpenAICompat, host, $"http://{host}/v1", "m") { MaxParallelRequests = limit };

    private static async Task<string> CollectAsync(ILlmClient client, CancellationToken cancellationToken = default)
    {
        var text = new StringBuilder();
        await foreach (var ev in client.StreamAsync(new LlmRequest("s", [LlmMessage.User("hi")], [], "m"), cancellationToken))
            if (ev is LlmStreamEvent.Text t) text.Append(t.Delta);
        return text.ToString();
    }

    private static async Task WaitUntil(string what, Func<bool> condition, double seconds = 5)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"timed out waiting for {what}");
            await Task.Delay(10);
        }
    }

    // MARK: The stream watchdog

    [Fact]
    public async Task AReplyThatStopsMidStreamIsGivenUpOnAfterTheIdleLimit()
    {
        OpenAiClient.StreamIdleLimit = TimeSpan.FromSeconds(0.4);
        var server = StallingStream.Server(StallingStream.Delta("Hel"));   // then nothing, ever
        var started = DateTime.UtcNow;
        var error = await Assert.ThrowsAsync<LlmException>(() => CollectAsync(new OpenAiClient(Route("stall.test"), server)));
        Assert.Equal(LlmErrorKind.Sse, error.Kind);
        Assert.Contains("(" + OpenAiClient.SilentStreamPrefix, error.Message);
        Assert.IsType<RetryDisposition.UntilAvailable>(RequestRetry.Disposition(error)); // retried like any cut-off stream
        Assert.True(FailoverClient.IsTimeout(error), "and rests a primary like a timeout");
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task TheSilentPrefillBeforeTheFirstOutputIsNotCutShort()
    {
        OpenAiClient.StreamIdleLimit = TimeSpan.FromSeconds(0.3);
        // Headers at once, then a second of silence (the prefill), then the reply.
        var server = StallingStream.Server("", StallingStream.Delta("Hello") + StallingStream.End, delaySeconds: 1.0);
        Assert.Equal("Hello", await CollectAsync(new OpenAiClient(Route("prefill.test"), server)));
    }

    [Fact]
    public async Task AStreamThatKeepsTalkingIsNotCutShort()
    {
        OpenAiClient.StreamIdleLimit = TimeSpan.FromSeconds(0.6);
        var server = StallingStream.Server(StallingStream.Delta("Hel"), StallingStream.Delta("lo") + StallingStream.End, delaySeconds: 0.3);
        Assert.Equal("Hello", await CollectAsync(new OpenAiClient(Route("steady.test"), server)));
    }

    [Fact]
    public async Task AServerThatHoldsBackALongToolCallStillGetsThroughOnALaterTry()
    {
        // Ollama and LM Studio hold a tool call back until it is complete: after "I'll write it" nothing arrives while a big
        // write is generated. The first try may be cut by the watchdog; the next one on the same server must be given longer,
        // or the same reply is cut for ever.
        OpenAiClient.StreamIdleLimit = TimeSpan.FromSeconds(1);
        var server = StallingStream.Server(StallingStream.Delta("I'll write it"), StallingStream.Delta(" now") + StallingStream.End, delaySeconds: 1.5);
        var client = new OpenAiClient(Route("buffered.test"), server);
        var error = await Assert.ThrowsAsync<LlmException>(() => CollectAsync(client));
        Assert.Contains("(" + OpenAiClient.SilentStreamPrefix + " 1 s after the reply started)", error.Message);
        Assert.Equal("I'll write it now", await CollectAsync(client)); // the retry waits longer on a server that pauses this long

        // Never longer than the prefill timer, which bounded every silence before the watchdog.
        var key = OpenAiClient.IdleKey(Route("buffered.test"));
        for (var i = 0; i < 20; i++) OpenAiClient.IdleLimits.Lengthen(key, TimeSpan.FromSeconds(1000));
        Assert.Equal(OpenAiClient.IdleTimeout, OpenAiClient.IdleLimits.Limit(key, TimeSpan.FromSeconds(0.3)));
        // Another server keeps the short limit.
        Assert.Equal(TimeSpan.FromSeconds(0.3), OpenAiClient.IdleLimits.Limit(OpenAiClient.IdleKey(Route("other-buffered.test")), TimeSpan.FromSeconds(0.3)));
    }

    // MARK: Connections

    [Theory]
    [InlineData(typeof(OpenAiClient))]
    [InlineData(typeof(BedrockClient))]
    [InlineData(typeof(AnthropicClient))]
    public void ModelHandlersDontCapConnectionsPerServer(Type client)
    {
        // Twenty chats (and their subagents) on one local HTTP/1.1 server each hold a connection for a whole streamed reply:
        // a low per-server cap would queue the rest silently with their timers running. Servers that can only run a few
        // requests at a time are queued in the app instead (ModelRequestGate).
        var handler = client.GetField("SharedHandler", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)?.GetValue(null);
        var sockets = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.True(sockets.MaxConnectionsPerServer >= 64, $"{client.Name}: {sockets.MaxConnectionsPerServer}");
    }

    // MARK: Cancelling everything after a sleep

    [Fact]
    public async Task CancelAllInFlightTurnsStreamsIntoARetryableError()
    {
        var server = StallingStream.Server(StallingStream.Delta("Hel"));
        var run = CollectAsync(new OpenAiClient(Route("wake.test"), server));
        await WaitUntil("the request to start", () => server.Requests.Count == 1 && ModelRequests.InFlightCount > 0);
        await Task.Delay(100);
        Assert.True(ModelRequests.CancelAllInFlight(TimeSpan.Zero) >= 1);
        var error = await Assert.ThrowsAsync<LlmException>(() => run); // not an OperationCanceledException: the chat didn't press Stop
        Assert.Equal(LlmErrorKind.Connection, error.Kind);
        Assert.Contains(ModelRequests.WakeReason, error.Message);
        Assert.IsType<RetryDisposition.UntilAvailable>(RequestRetry.Disposition(error));
        await WaitUntil("the request to be let go", () => ModelRequests.InFlightCount == 0);
    }

    [Fact]
    public async Task TheChatsOwnStopIsStillAStop()
    {
        var server = StallingStream.Server(StallingStream.Delta("Hel"));
        using var stop = new CancellationTokenSource();
        var run = CollectAsync(new OpenAiClient(Route("stop.test"), server), stop.Token);
        await WaitUntil("the request to start", () => server.Requests.Count == 1);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task ARequestWaitingForAModelSlotIsNotCutAfterASleep()
    {
        var profile = Route("slot-wake.test", limit: 1);
        using var blocker = await ModelRequestGate.Shared.AcquireAsync(profile);
        var server = StallingStream.Server(StallingStream.Delta("ok") + StallingStream.End, "");
        var run = CollectAsync(new OpenAiClient(profile, server));
        await WaitUntil("the request to queue", () => ModelRequestGate.Shared.Load(ModelRequestGate.Key(profile)).Waiting == 1);
        Assert.Equal(0, ModelRequests.CancelAllInFlight(TimeSpan.Zero)); // nothing was sent yet
        blocker.Dispose();
        Assert.Equal("ok", await run);
    }

    // MARK: Retry-After and jitter

    [Fact]
    public void RetryAfterIsReadAsSecondsOrAnHttpDate()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        Assert.Equal(TimeSpan.FromSeconds(30), RequestRetry.RetryAfter("30", now));
        Assert.Equal(TimeSpan.FromSeconds(2.5), RequestRetry.RetryAfter(" 2.5 ", now));
        Assert.Equal(TimeSpan.FromSeconds(90), RequestRetry.RetryAfter(now.AddSeconds(90).ToString("r", CultureInfo.InvariantCulture), now));
        Assert.Equal(TimeSpan.Zero, RequestRetry.RetryAfter(now.AddSeconds(-90).ToString("r", CultureInfo.InvariantCulture), now)); // in the past means now
        Assert.Null(RequestRetry.RetryAfter((string?)null, now));
        Assert.Null(RequestRetry.RetryAfter("soon", now));
        Assert.Null(RequestRetry.RetryAfter("-5", now));
    }

    [Fact]
    public void RateLimitHeadersNameTheWait()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(TimeSpan.FromSeconds(12), RequestRetry.RetryAfter(new Dictionary<string, string> { ["Retry-After"] = "12" }, now));
        Assert.Equal(TimeSpan.FromSeconds(1.5), RequestRetry.RetryAfter(new Dictionary<string, string> { ["retry-after-ms"] = "1500", ["Retry-After"] = "9" }, now));
        // The reset of whichever limit is used up.
        Assert.Equal(TimeSpan.FromSeconds(360), RequestRetry.RetryAfter(new Dictionary<string, string>
        {
            ["x-ratelimit-remaining-requests"] = "0", ["x-ratelimit-reset-requests"] = "6m0s",
            ["x-ratelimit-remaining-tokens"] = "100", ["x-ratelimit-reset-tokens"] = "1s",
        }, now));
        Assert.Null(RequestRetry.RetryAfter(new Dictionary<string, string> { ["x-ratelimit-remaining-requests"] = "5", ["x-ratelimit-reset-requests"] = "6m0s" }, now));
        Assert.Null(RequestRetry.RetryAfter(new Dictionary<string, string>(), now));
        Assert.Equal(TimeSpan.FromSeconds(0.02), RequestRetry.Duration("20ms"));
        Assert.Equal(TimeSpan.FromSeconds(1.5), RequestRetry.Duration("1.5s"));
        Assert.Equal(TimeSpan.FromSeconds(360), RequestRetry.Duration("6m0s"));
        Assert.Equal(TimeSpan.FromSeconds(3_723), RequestRetry.Duration("1h2m3s"));
        Assert.Equal(TimeSpan.FromSeconds(7), RequestRetry.Duration("7"));
        Assert.Null(RequestRetry.Duration("3 days"));
    }

    private static Dictionary<string, string> Headers(params (string Name, string Value)[] pairs) =>
        pairs.ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase);

    private const string Gemini =
        """{"error":{"code":429,"message":"You exceeded your current quota, please check your plan and billing details. Quota exceeded for metric: generativelanguage.googleapis.com/generate_content_free_tier_requests, limit: 10\nPlease retry in 41.37s.","status":"RESOURCE_EXHAUSTED","details":[{"@type":"type.googleapis.com/google.rpc.RetryInfo","retryDelay":"41s"}]}}""";

    [Fact]
    public void ARefusalWithAWaitBecomesAThrottle()
    {
        var now = DateTimeOffset.UtcNow;
        var slow = OpenAiClient.Throttle(429, Headers(("Retry-After", "7")), "slow down", now);
        Assert.NotNull(slow);
        Assert.True(slow.IsThrottled);
        Assert.Equal(429, slow.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(7), slow.RetryAfter);
        Assert.Equal("The model server is limiting requests (429, try again in 7 s): slow down", slow.Message);
        Assert.Equal(TimeSpan.FromSeconds(20), OpenAiClient.Throttle(503, Headers(("Retry-After", "20")), "loading", now)?.RetryAfter);
        Assert.Null(OpenAiClient.Throttle(503, Headers(), "overloaded", now)); // no wait named: an ordinary HTTP error
        Assert.Null(OpenAiClient.Throttle(400, Headers(("Retry-After", "7")), "bad", now));
        // A used-up quota: a long fixed wait, or the server's if it names a longer one.
        const string quota = """{"error":{"code":"insufficient_quota","message":"You exceeded your current quota"}}""";
        Assert.Equal(RequestRetry.QuotaWait, OpenAiClient.Throttle(429, Headers(), quota, now)?.RetryAfter);
        // A used-up quota is a plan's usage limit, waited out (Vision for macOS 0.24): the chat says it is paused and why.
        Assert.Equal("the plan's usage limit is used up (HTTP 429) — waiting for it to reset; the chat carries on by itself",
            RequestRetry.Reason(OpenAiClient.Throttle(429, Headers(), quota, now)!));
        Assert.Equal("the server is limiting requests (HTTP 429)", RequestRetry.Reason(slow));
    }

    [Theory]
    [InlineData("Usage limit reached for the 5-hour window. Resets at 14:00.", true)]
    [InlineData("Rate limit exceeded: too many requests per minute", false)]
    [InlineData("Quota exceeded for tokens per minute; resets in 20 s", false)] // a per-minute quota heals in seconds
    [InlineData("Bedrock is throttling requests (Too many tokens, please wait)", false)]
    [InlineData(Gemini, false)] // a limit that says to retry in seconds heals in seconds
    [InlineData("""{"error":{"message":"You exceeded your current quota, please check your plan and billing details.","type":"insufficient_quota"}}""", true)]
    public void AUsedUpQuotaIsToldFromAPerMinuteLimit(string body, bool usedUp) =>
        Assert.Equal(usedUp, RequestRetry.IsQuotaExhausted(body));

    [Fact]
    public void GeminisPerMinuteLimitDoesNotParkEveryChatForAQuarterHour()
    {
        var error = OpenAiClient.Throttle(429, Headers(), Gemini, DateTimeOffset.UtcNow) ?? LlmException.Http(429, Gemini);
        Assert.True((RequestRetry.Hint(error) ?? TimeSpan.Zero) < RequestRetry.QuotaWait);
    }

    [Fact]
    public void TheRetryWaitHonoursTheServerAndStaysWithinTheJitter()
    {
        static TimeSpan seconds(double value) => TimeSpan.FromSeconds(value);
        // The backoff, spread ±20%.
        Assert.Equal(8, RequestRetry.Wait(seconds(10), LlmException.Http(503, ""), 0.8).TotalSeconds, 9);
        Assert.Equal(12, RequestRetry.Wait(seconds(10), LlmException.Http(503, ""), 1.2).TotalSeconds, 9);
        Assert.Equal(12, RequestRetry.Wait(seconds(10), LlmException.Http(503, ""), 5).TotalSeconds, 9); // the spread is clamped
        // The server's wait wins when it is longer.
        Assert.Equal(seconds(30), RequestRetry.Wait(seconds(2), LlmException.Throttled(429, seconds(30), ""), 1));
        Assert.Equal(seconds(16), RequestRetry.Wait(seconds(16), LlmException.Throttled(429, seconds(3), ""), 1));
        // A spread never goes below what the server asked for: retrying early only earns another refusal.
        Assert.Equal(seconds(30), RequestRetry.Wait(seconds(2), LlmException.Throttled(429, seconds(30), ""), 0.8));
        Assert.Equal(36, RequestRetry.Wait(seconds(2), LlmException.Throttled(429, seconds(30), ""), 1.2).TotalSeconds, 9);
        // A quota error that named no time: the long wait.
        Assert.Equal(RequestRetry.QuotaWait, RequestRetry.Wait(seconds(2), LlmException.Http(429, "insufficient_quota"), 1));
        // An absurd Retry-After is capped.
        Assert.Equal(RequestRetry.LongestHint, RequestRetry.Wait(seconds(2), LlmException.Throttled(429, seconds(86_400), ""), 1));
        // Instant policies (tests) stay instant.
        Assert.Equal(TimeSpan.Zero, RequestRetry.Wait(TimeSpan.Zero, new TimeoutException()));
        // Random spread: always within bounds, and not all the same.
        var waits = Enumerable.Range(0, 500).Select(_ => RequestRetry.Wait(seconds(4), new TimeoutException()).TotalSeconds).ToList();
        Assert.All(waits, w => Assert.InRange(w, 3.2 - 1e-9, 4.8 + 1e-9));
        Assert.True(waits.Distinct().Count() > 10);
    }

    // MARK: The shared cool-down

    [Fact]
    public async Task AThrottledRouteMakesEveryChatOnItWait()
    {
        var server = new FakeHttpHandler(_ =>
        {
            var response = FakeHttpHandler.Json("""{"error":{"message":"slow down"}}""", (HttpStatusCode)429);
            response.Headers.TryAddWithoutValidation("Retry-After", "5");
            return response;
        });
        var profile = Route("throttle.test");
        var first = await Assert.ThrowsAsync<LlmException>(() => CollectAsync(new OpenAiClient(profile, server)));
        Assert.True(first.IsThrottled);
        Assert.Equal(429, first.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(5), first.RetryAfter);
        Assert.Single(server.Requests);

        // Another chat's request on the same route doesn't reach the server: it hears the wait at once.
        var second = await Assert.ThrowsAsync<LlmException>(() => CollectAsync(new OpenAiClient(profile, server)));
        Assert.True(second.IsThrottled);
        Assert.Equal(429, second.StatusCode);
        Assert.InRange(second.RetryAfter!.Value.TotalSeconds, 3, 5);
        Assert.Contains("slow down", second.Body);
        Assert.True(FailoverClient.ShouldFailOver(second), "a backup can take the turn meanwhile");
        Assert.Single(server.Requests); // no extra request into the limit

        // Another server is not affected.
        var other = new FakeHttpHandler(_ => FakeHttpHandler.Sse("""{"choices":[{"delta":{"content":"ok"},"finish_reason":"stop"}]}"""));
        Assert.Equal("ok", await CollectAsync(new OpenAiClient(Route("other-throttle.test"), other)));
    }

    [Fact]
    public async Task AUsedUpQuotaHoldsTheOtherChatsOnlyBriefly()
    {
        const string quota = """{"error":{"code":"insufficient_quota","message":"You exceeded your current quota"}}""";
        var server = new FakeHttpHandler(_ => FakeHttpHandler.Json(quota, (HttpStatusCode)429));
        var profile = Route("quota.test");
        var error = await Assert.ThrowsAsync<LlmException>(() => CollectAsync(new OpenAiClient(profile, server)));
        Assert.Equal(RequestRetry.QuotaWait, RequestRetry.Hint(error)); // this chat waits the long wait

        // The others pause a minute, not fifteen: a resend after the account is topped up must get through.
        var hold = RouteCooldown.Shared.Active(RouteCooldown.Key(profile));
        Assert.NotNull(hold);
        Assert.True(hold.Until - DateTimeOffset.UtcNow <= OpenAiClient.QuotaHold + TimeSpan.FromSeconds(1));
        // A wait the server named holds everyone that long.
        var headers = Headers(("Retry-After", "120"));
        var named = OpenAiClient.Throttle(429, headers, quota, DateTimeOffset.UtcNow)!;
        Assert.Equal(TimeSpan.FromSeconds(120), OpenAiClient.SharedHold(named, headers, DateTimeOffset.UtcNow));
        Assert.Equal(RequestRetry.QuotaWait, RequestRetry.Hint(named));
    }

    [Fact]
    public void TheCooldownKeyNamesTheServerAndKeyButNeverHoldsTheKey()
    {
        var profile = Route("Key.test") with { ApiKey = "sk-secret-1234" };
        var key = RouteCooldown.Key(profile);
        Assert.StartsWith("http://key.test/v1|", key);
        Assert.DoesNotContain("sk-secret", key);
        Assert.NotEqual(key, RouteCooldown.Key(profile with { ApiKey = "sk-other" }));
        Assert.Equal("http://key.test/v1", RouteCooldown.Key(profile with { ApiKey = null, BaseUrl = "http://key.test/v1/" }));
    }

    // MARK: The per-host gate

    [Fact]
    public async Task TheGateAdmitsInOrderAndAStoppedWaiterLeavesTheQueue()
    {
        var gate = new ModelRequestGate();
        const string key = "fifo.test:80";
        var first = await gate.AcquireAsync(key, 1);
        var order = new List<string>();
        var positions = new List<string>();

        Task Waiter(string name, CancellationToken cancellationToken) => Task.Run(async () =>
        {
            using var slot = await gate.AcquireAsync(key, 1, ahead =>
            {
                lock (positions) positions.Add($"{name}:{ahead?.ToString(CultureInfo.InvariantCulture) ?? "go"}");
            }, cancellationToken);
            lock (order) order.Add(name);
            await Task.Delay(20, CancellationToken.None);
        }, CancellationToken.None);

        var b = Waiter("b", CancellationToken.None);
        await WaitUntil("b to queue", () => gate.Load(key).Waiting == 1);
        using var stopC = new CancellationTokenSource();
        var c = Waiter("c", stopC.Token);
        await WaitUntil("c to queue", () => gate.Load(key).Waiting == 2);
        var d = Waiter("d", CancellationToken.None);
        await WaitUntil("d to queue", () => gate.Load(key).Waiting == 3);
        Assert.Equal(1, gate.Load(key).Running);

        // Stop c while it waits: it leaves at once, and d moves up.
        stopC.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => c);
        Assert.Equal(2, gate.Load(key).Waiting);
        lock (positions) Assert.Contains("d:1", positions);

        first.Dispose();
        await b;
        await d;
        Assert.Equal(["b", "d"], order); // first come, first served; the stopped one never ran
        lock (positions)
        {
            Assert.Contains("b:go", positions);
            Assert.Contains("d:go", positions);
        }
        Assert.Equal((0, 0), gate.Load(key));
        first.Dispose(); // a second release does nothing
        Assert.Equal((0, 0), gate.Load(key));
    }

    [Fact]
    public async Task ARouteWithoutALimitNeverWaits()
    {
        var gate = new ModelRequestGate();
        for (var i = 0; i < 100; i++) _ = await gate.AcquireAsync("open.test:80", null);
        Assert.Equal((0, 0), gate.Load("open.test:80")); // no bookkeeping without a limit
        using (await gate.AcquireAsync("held.test:80", 1)) Assert.Equal((1, 0), gate.Load("held.test:80"));
        Assert.Equal((0, 0), gate.Load("held.test:80"));
    }

    [Fact]
    public void APositionAnnouncedLateNeverOverwritesTheSlotBeingFree()
    {
        // Positions are announced from whichever chat released a slot, outside the gate's lock: one can land after the waiter
        // already has its slot, and must not leave "waiting for a slot" on screen for the whole reply.
        var heard = new List<int?>();
        var reporter = new ModelRequestGate.WaitReporter(heard.Add);
        reporter.Report(2, 1);
        reporter.Report(0, 3);
        reporter.Report(1, 2);   // older news, arriving late
        reporter.Finish();
        reporter.Report(0, 4);   // after the slot was given: dropped
        reporter.Finish();       // once
        Assert.Equal([2, 0, null], heard);
    }

    [Fact]
    public void TheGateKeyIsTheServer()
    {
        Assert.Equal("spark.local:8002", ModelRequestGate.Key(Route("Spark.local:8002")));
        Assert.Equal("api.openai.com:443", ModelRequestGate.Key(new ProviderProfile(ProviderKind.OpenAI, "o", "https://api.openai.com/v1", "x")));
        Assert.Equal("localhost:80", ModelRequestGate.Key(Route("localhost")));
    }

    /// <summary>A client whose request takes a slot on a one-slot queue, the way the real clients do.</summary>
    private sealed class GatedClient(string key) : ILlmClient
    {
        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(LlmRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            using var slot = await ModelRequestGate.Shared.AcquireAsync(key, 1, request.OnSlotWait, cancellationToken);
            yield return new LlmStreamEvent.Text("answered");
            yield return new LlmStreamEvent.Done([], "stop", null);
        }

        public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }

    [Fact]
    public async Task TheEngineSaysWhenACallWaitsForAModelSlot()
    {
        var key = $"engine-slot-{Guid.NewGuid():N}:80";
        var blocker = await ModelRequestGate.Shared.AcquireAsync(key, 1);
        using var root = new TempDirectory("vision-slot");
        var engine = Engine.AutoApproving(new GatedClient(key), new ToolRegistry([]), "s", new EngineConfig("m") { MaxIterations = 2 },
            root.Path, new PermissionPolicy(PermissionPreset.FullAccess, root.Path));
        var slots = new List<int?>();
        var run = Task.Run(() => engine.RunAsync([], "hi", sink: e =>
        {
            if (e is EngineEvent.WaitingForModelSlot wait) lock (slots) slots.Add(wait.Ahead);
        }));
        await WaitUntil("the call to queue", () => { lock (slots) return slots.Count == 1; });
        lock (slots) Assert.Equal(0, slots[0]); // next in line
        blocker.Dispose();
        var result = await run;
        Assert.Equal("answered", result.FinalText);
        lock (slots) Assert.Equal([0, null], slots); // then it has its slot
    }

    [Fact]
    public async Task StopEndsAWaitForAModelSlot()
    {
        var profile = Route("stop-slot.test", limit: 1);
        using var blocker = await ModelRequestGate.Shared.AcquireAsync(profile);
        var server = new FakeHttpHandler(_ => FakeHttpHandler.Sse("""{"choices":[{"delta":{"content":"x"},"finish_reason":"stop"}]}"""));
        using var stop = new CancellationTokenSource();
        var run = CollectAsync(new OpenAiClient(profile, server), stop.Token);
        var key = ModelRequestGate.Key(profile);
        await WaitUntil("the request to queue", () => ModelRequestGate.Shared.Load(key).Waiting == 1);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        await WaitUntil("the waiter to leave", () => ModelRequestGate.Shared.Load(key).Waiting == 0);
        Assert.Empty(server.Requests); // nothing was sent
    }

    [Fact]
    public async Task ARouteWithARequestLimitSendsOneAtATime()
    {
        var profile = Route("one-at-a-time.test", limit: 1);
        var server = StallingStream.Server(StallingStream.Delta("a"), StallingStream.Delta("b") + StallingStream.End, delaySeconds: 0.3);
        var waits = new List<int?>();
        var firstRun = CollectAsync(new OpenAiClient(profile, server));
        await WaitUntil("the first request to go out", () => server.Requests.Count == 1);
        var request = new LlmRequest("s", [LlmMessage.User("hi")], [], "m") { OnSlotWait = ahead => { lock (waits) waits.Add(ahead); } };
        var second = Task.Run(async () =>
        {
            var text = new StringBuilder();
            await foreach (var ev in new OpenAiClient(profile, server).StreamAsync(request))
                if (ev is LlmStreamEvent.Text t) text.Append(t.Delta);
            return text.ToString();
        });
        await WaitUntil("the second to queue", () => ModelRequestGate.Shared.Load(ModelRequestGate.Key(profile)).Waiting == 1);
        Assert.Single(server.Requests); // the second waits in the app, not on the network
        Assert.Equal("ab", await firstRun);
        Assert.Equal("ab", await second);
        Assert.Equal(2, server.Requests.Count);
        lock (waits) Assert.Equal([0, null], waits);
    }
}
