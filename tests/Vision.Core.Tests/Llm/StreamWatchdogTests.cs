using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using static Vision.Core.Tests.EventStreamFrames;

namespace Vision.Core.Tests;

/// <summary>A reply that arrives in pieces, each after its own pause — and, at the end, either finishes or hangs until it is
/// cancelled.</summary>
internal sealed class TrickleStream(IReadOnlyList<(TimeSpan Delay, byte[] Data)> pieces, bool hangAtEnd = false) : Stream
{
    private int _piece;
    private int _offset;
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
        if (_piece >= pieces.Count)
        {
            if (hangAtEnd) await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        var (delay, data) = pieces[_piece];
        if (!_waited)
        {
            if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellationToken);
            _waited = true;
        }
        var n = Math.Min(buffer.Length, data.Length - _offset);
        data.AsMemory(_offset, n).CopyTo(buffer);
        _offset += n;
        if (_offset >= data.Length)
        {
            _piece++;
            _offset = 0;
            _waited = false;
        }
        return n;
    }
}

/// <summary>Ported from BedrockClientTests.swift (and its Anthropic analogue, which only Vision for Windows has): once a reply
/// has started, a stream that goes quiet for the shorter mid-reply limit is cut and retried, on the wall clock; the next try on
/// the same model gets twice as long. Static limits are changed, so these run apart from the parallel tests.</summary>
[Collection(SerialStaticState.Name)]
public sealed class StreamWatchdogTests : IDisposable
{
    public void Dispose()
    {
        BedrockClient.IdleTimeout = TimeSpan.FromSeconds(600);
        BedrockClient.StreamingIdleTimeout = TimeSpan.FromSeconds(150);
        BedrockClient.IdleLimits.Reset();
        AnthropicClient.IdleTimeout = TimeSpan.FromSeconds(600);
        AnthropicClient.StreamingIdleTimeout = TimeSpan.FromSeconds(150);
        AnthropicClient.IdleLimits.Reset();
        RouteCooldown.Shared.Reset();
    }

    private static readonly TimeSpan Soon = TimeSpan.FromMilliseconds(10);

    // MARK: Bedrock

    private static FakeHttpHandler Bedrock(IReadOnlyList<(TimeSpan, byte[])> pieces, bool hangAtEnd = false) => new(_ =>
    {
        var content = new StreamContent(new TrickleStream(pieces, hangAtEnd));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.amazon.eventstream");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    });

    private static BedrockClient MakeBedrock(FakeHttpHandler handler, string model = "us.anthropic.claude-sonnet-4-5-20250929-v1:0") =>
        new(new ProviderProfile(ProviderKind.Bedrock, "Bedrock", "https://bedrock-runtime.us-east-1.amazonaws.com", model)
            { AwsProfile = "vision-bedrock", AwsRegion = "us-east-1" },
            new StaticAwsCredentialSource(SigV4Tests.WithToken), handler, new ManualClock(SigV4Tests.Now));

    private static async Task<string> TextOf(ILlmClient client)
    {
        var text = new StringBuilder();
        await foreach (var ev in client.StreamAsync(new LlmRequest("You are Vision.", [LlmMessage.User("hi")], [], "")))
            if (ev is LlmStreamEvent.Text t) text.Append(t.Delta);
        return text.ToString();
    }

    [Fact]
    public async Task ABedrockModelThatPausesLongMidReplyGetsLongerOnTheNextTry()
    {
        // A reply that starts, then goes quiet longer than the mid-reply limit (a model that sends its tool call only once it
        // is whole): the first try is cut, the next one on the same model is given twice as long.
        BedrockClient.StreamingIdleTimeout = TimeSpan.FromSeconds(1);
        (TimeSpan, byte[])[] pieces =
        [
            (Soon, [.. MessageStart(), .. TextDelta(0, "a")]),
            (TimeSpan.FromSeconds(1.5), [.. TextDelta(0, "b"), .. Stop("end_turn")]),
        ];
        var error = await Assert.ThrowsAsync<LlmException>(() => TextOf(MakeBedrock(Bedrock(pieces))));
        Assert.Equal(LlmErrorKind.Sse, error.Kind);
        Assert.Contains("(no data from Bedrock for 1 s)", error.Message);
        Assert.True(FailoverClient.IsTimeout(error));
        Assert.Equal("ab", await TextOf(MakeBedrock(Bedrock(pieces))));
    }

    [Fact]
    public async Task TheBedrockIdleLimitIsReportedInWholeSeconds()
    {
        BedrockClient.IdleTimeout = TimeSpan.FromSeconds(1.2);
        var error = await Assert.ThrowsAsync<LlmException>(() => TextOf(MakeBedrock(Bedrock([(Soon, MessageStart())], hangAtEnd: true))));
        Assert.Contains("(no data from Bedrock for 1 s)", error.Message);
        Assert.IsType<RetryDisposition.UntilAvailable>(RequestRetry.Disposition(error));
    }

    [Fact]
    public async Task BedrockThinkingBeforeTheFirstWordIsNotCutShort()
    {
        // The long silence before the first delta is the prefill (or hidden thinking): the mid-reply limit doesn't apply yet.
        BedrockClient.StreamingIdleTimeout = TimeSpan.FromSeconds(0.3);
        (TimeSpan, byte[])[] pieces =
        [
            (Soon, MessageStart()),
            (TimeSpan.FromSeconds(1), [.. TextDelta(0, "ok"), .. Stop("end_turn")]),
        ];
        Assert.Equal("ok", await TextOf(MakeBedrock(Bedrock(pieces))));
    }

    // MARK: Anthropic

    private static byte[] Events(params string[] events) =>
        Encoding.UTF8.GetBytes(string.Concat(events.Select(e => $"event: {JsonNode.Parse(e)!["type"]!.GetValue<string>()}\ndata: {e}\n\n")));

    private static readonly string Start =
        """{"type":"message_start","message":{"id":"msg_1","type":"message","role":"assistant","model":"claude-opus-5-5","content":[],"stop_reason":null,"usage":{"input_tokens":20,"output_tokens":1}}}""";
    private static readonly string Block = """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""";
    private static readonly string Ping = """{"type":"ping"}""";
    private static string Delta(string text) => $$$"""{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"{{{text}}}"}}""";
    private static readonly string[] End =
    [
        """{"type":"content_block_stop","index":0}""",
        """{"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":3}}""",
        """{"type":"message_stop"}""",
    ];

    private static FakeHttpHandler Anthropic(IReadOnlyList<(TimeSpan, byte[])> pieces) => new(_ =>
    {
        var content = new StreamContent(new TrickleStream(pieces));
        content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    });

    private static AnthropicClient MakeAnthropic(FakeHttpHandler handler) =>
        new(new ProviderProfile(ProviderKind.Anthropic, "Anthropic API (key)", AnthropicClient.DefaultBaseUrl, "claude-opus-5-5")
            { ApiKey = "sk-ant-api03-test" }, handler);

    [Fact]
    public async Task AnAnthropicReplyThatPausesLongMidReplyGetsLongerOnTheNextTry()
    {
        AnthropicClient.StreamingIdleTimeout = TimeSpan.FromSeconds(1);
        (TimeSpan, byte[])[] pieces =
        [
            (Soon, Events(Start, Block, Delta("a"))),
            (TimeSpan.FromSeconds(1.5), Events([Delta("b"), .. End])),
        ];
        var error = await Assert.ThrowsAsync<LlmException>(() => TextOf(MakeAnthropic(Anthropic(pieces))));
        Assert.Contains("(no data from Anthropic for 1 s)", error.Message);
        Assert.True(FailoverClient.IsTimeout(error));
        Assert.Equal("ab", await TextOf(MakeAnthropic(Anthropic(pieces))));
    }

    [Fact]
    public async Task AnthropicPingsKeepAReplyAlive()
    {
        // Claude thinking with its text hidden sends pings: bytes arriving, so the reply is alive.
        AnthropicClient.StreamingIdleTimeout = TimeSpan.FromSeconds(0.6);
        var pause = TimeSpan.FromSeconds(0.3);
        (TimeSpan, byte[])[] pieces =
        [
            (Soon, Events(Start, Block, Delta("a"))),
            (pause, Events(Ping)), (pause, Events(Ping)), (pause, Events(Ping)), (pause, Events(Ping)),
            (pause, Events([Delta("b"), .. End])),
        ];
        Assert.Equal("ab", await TextOf(MakeAnthropic(Anthropic(pieces))));
    }

    [Fact]
    public async Task AnAnthropicRateLimitWithRetryAfterHoldsTheKey()
    {
        var handler = new FakeHttpHandler(_ =>
        {
            var response = FakeHttpHandler.Json("""{"type":"error","error":{"type":"rate_limit_error","message":"Number of request tokens has exceeded your per-minute rate limit"}}""",
                (HttpStatusCode)429);
            response.Headers.TryAddWithoutValidation("retry-after", "30");
            return response;
        });
        var profile = new ProviderProfile(ProviderKind.Anthropic, "Anthropic API (key)", AnthropicClient.DefaultBaseUrl, "claude-opus-5-5")
            { ApiKey = $"sk-ant-api03-{Guid.NewGuid():N}" };
        var error = await Assert.ThrowsAsync<LlmException>(() => TextOf(new AnthropicClient(profile, handler)));
        Assert.True(error.IsThrottled);
        Assert.Equal(TimeSpan.FromSeconds(30), error.RetryAfter);
        // Anthropic's own words stay.
        Assert.Equal("Anthropic's rate limit for this key was reached (429) — Vision waits and tries again.", error.Message);
        // Another chat on the same key hears the wait without sending.
        var again = await Assert.ThrowsAsync<LlmException>(() => TextOf(new AnthropicClient(profile, handler)));
        Assert.True(again.IsThrottled);
        Assert.Single(handler.Requests);
    }
}
