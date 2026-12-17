namespace Vision.Core.Tests;

/// <summary>Ported from SharedFailoverTests in ModelRequestsTests.swift: a primary that failed is tried last for a while — ten
/// minutes after a timeout, as long as a rate limit asked — and every chat on that primary shares what one learned.</summary>
public sealed class SharedFailoverTests
{
    private static readonly LlmRequest Request = new("", [LlmMessage.User("hi")], [], "m");

    /// <summary>A hand-rolled clock the rests are measured on.</summary>
    private sealed class Clock
    {
        private readonly Lock _lock = new();
        private DateTimeOffset _now = DateTimeOffset.FromUnixTimeSeconds(2_000_000);

        public DateTimeOffset Now()
        {
            lock (_lock) return _now;
        }

        public void Advance(TimeSpan by)
        {
            lock (_lock) _now += by;
        }
    }

    private static ProviderProfile Profile(string name) =>
        new(ProviderKind.OpenAICompat, name, $"http://{name.ToLowerInvariant()}.test/v1", "m");

    private static FakeProviderClient Fails(ProviderProfile profile, Exception error) =>
        new(profile, (_, _) => FakeProviderClient.Fails(error));

    private static FakeProviderClient Answers(ProviderProfile profile) =>
        new(profile, (_, _) => FakeProviderClient.Text("ok"));

    private static async Task<string> Run(FailoverClient client)
    {
        var text = "";
        await foreach (var ev in client.StreamAsync(Request))
            if (ev is LlmStreamEvent.Text t) text += t.Delta;
        return text;
    }

    [Fact]
    public async Task WhatOneChatLearnsAboutADeadPrimaryTheOthersDontPayFor()
    {
        var clock = new Clock();
        var primary = Profile($"Hung-{Guid.NewGuid():N}"[..12]);
        var key = FailoverClient.ShareKey(primary);
        var hung = Fails(primary, LlmException.Connection("the request timed out"));
        var backup = new FakeProviderClient(Profile("Backup"), (_, _) => FakeProviderClient.Text("ok"));
        FailoverClient Chat() => new(hung, [backup], shareKey: key, now: clock.Now);

        Assert.Equal("ok", await Run(Chat()));
        Assert.Single(hung.Requests);
        // A second chat (its own client) goes to the backup first.
        Assert.Equal("ok", await Run(Chat()));
        Assert.Single(hung.Requests); // the second chat didn't wait out the hung primary again
        // A timeout rests the primary much longer than the usual minute.
        clock.Advance(FailoverClient.CoolDown + TimeSpan.FromSeconds(1));
        await Run(Chat());
        Assert.Single(hung.Requests);
        clock.Advance(FailoverClient.TimeoutRest);
        await Run(Chat());
        Assert.Equal(2, hung.Requests.Count); // tried first again once the long rest is over
    }

    [Fact]
    public void RestDependsOnHowThePrimaryFailed()
    {
        Assert.Equal(FailoverClient.TimeoutRest, FailoverClient.Rest(LlmException.Connection("the request timed out")));
        Assert.Equal(FailoverClient.TimeoutRest, FailoverClient.Rest(new TimeoutException()));
        Assert.Equal(FailoverClient.TimeoutRest, FailoverClient.Rest(LlmException.Http(504, "")));
        Assert.Equal(FailoverClient.TimeoutRest, FailoverClient.Rest(LlmException.Sse("no data from Bedrock for 150 s")));
        Assert.Equal(FailoverClient.TimeoutRest, FailoverClient.Rest(LlmException.Sse($"{OpenAiClient.SilentStreamPrefix} 150 s after the reply started")));
        Assert.Equal(FailoverClient.CoolDown, FailoverClient.Rest(LlmException.Connection("connection refused")));
        Assert.Equal(FailoverClient.CoolDown, FailoverClient.Rest(LlmException.Http(503, "busy")));
        Assert.Equal(TimeSpan.FromSeconds(300), FailoverClient.Rest(LlmException.Throttled(429, TimeSpan.FromSeconds(300), "")));
        Assert.Equal(FailoverClient.CoolDown, FailoverClient.Rest(LlmException.Throttled(429, TimeSpan.FromSeconds(5), "")));
        Assert.Equal(RequestRetry.QuotaWait, FailoverClient.Rest(LlmException.Http(429, "insufficient_quota")));
    }

    [Fact]
    public async Task ClientsWithoutAShareKeyKeepTheirOwnMemory()
    {
        var primary = Fails(Profile($"Solo-{Guid.NewGuid():N}"[..12]), LlmException.Connection("down"));
        var backup = Answers(Profile("Backup"));
        await Run(new FailoverClient(primary, [backup]));
        await Run(new FailoverClient(primary, [backup]));
        Assert.Equal(2, primary.Requests.Count);
    }

    [Fact]
    public async Task OneClientPassesOverAFailedPrimaryForAMinute()
    {
        var clock = new Clock();
        var primary = Fails(Profile($"Down-{Guid.NewGuid():N}"[..12]), LlmException.Connection("connection refused"));
        var backup = new FakeProviderClient(Profile("Backup"), (_, _) => FakeProviderClient.Text("ok"));
        var notices = new List<FailoverNotice>();
        var client = new FailoverClient(primary, [backup], notices.Add, now: clock.Now);
        Assert.Equal("ok", await Run(client));
        Assert.Equal("ok", await Run(client));
        Assert.Single(primary.Requests); // the second request went to the backup first
        // Both turns say why: the second with what the primary said last time.
        Assert.Equal(2, notices.Count);
        Assert.All(notices, n => Assert.StartsWith("server unreachable (connection refused", n.Reason));
        clock.Advance(FailoverClient.CoolDown);
        await Run(client);
        Assert.Equal(2, primary.Requests.Count); // the minute is over: first again
    }

    [Fact]
    public async Task APrimaryThatAnswersAgainIsFirstAgainAtOnce()
    {
        var clock = new Clock();
        var calls = 0;
        var primary = new FakeProviderClient(Profile($"Flaky-{Guid.NewGuid():N}"[..12]), (_, index) =>
            index == 1 ? FakeProviderClient.Fails(LlmException.Http(503, "busy")) : FakeProviderClient.Text("primary"));
        var backup = new FakeProviderClient(Profile("Backup"), (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return FakeProviderClient.Text("backup");
        });
        var client = new FailoverClient(primary, [backup], now: clock.Now);
        Assert.Equal("backup", await Run(client));
        clock.Advance(FailoverClient.CoolDown);
        Assert.Equal("primary", await Run(client));
        // Answered: no rest left, even though no time passed.
        Assert.Equal("primary", await Run(client));
        Assert.Equal(1, calls);
    }
}
