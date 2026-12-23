using System.Diagnostics;
using System.Globalization;

namespace Vision.Core.Tests;

/// <summary>Ported from UsageLimitTests.swift (Vision for macOS 0.24): a plan's used-up usage window (Kimi Code's five-hour
/// limit and its weekly twin) is waited out until it resets, and the turn carries on by itself — rather than failing, or
/// polling every 30 seconds for five hours.</summary>
public sealed class UsageLimitTests
{
    /// <summary>Kimi Code's wording, as its CLI and other tools log it.</summary>
    private const string KimiFiveHour =
        """{"error":{"type":"rate_limit_error","message":"You've reached your 5-hour usage limit. Your quota will reset when the current 5-hour window ends. Check https://www.kimi.com/settings/subscription?tab=quota"}}""";

    private const string KimiWeekly = """{"error":{"message":"You've reached your weekly (7-day) usage limit."}}""";

    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_797_800_000);

    private static Dictionary<string, string> NoHeaders() => new(StringComparer.OrdinalIgnoreCase);

    private static string Iso(DateTimeOffset date) => date.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    [Fact]
    public void KimiFiveHourLimitIsRecognisedAndProbedEveryFewMinutes()
    {
        var limit = RequestRetry.UsageLimitIn(KimiFiveHour, Now);
        Assert.Equal(new UsageLimit(UsageWindow.FiveHour), limit);
        Assert.Equal(RequestRetry.FiveHourProbe, limit!.Wait);
        // As the client turns it into a throttle, and as the engine waits on it.
        var throttled = OpenAiClient.Throttle(429, NoHeaders(), KimiFiveHour, Now);
        Assert.NotNull(throttled);
        Assert.True(throttled.IsThrottled);
        Assert.Equal(429, throttled.StatusCode);
        Assert.Equal(RequestRetry.FiveHourProbe, throttled.RetryAfter);
        var error = LlmException.Throttled(429, throttled.RetryAfter, KimiFiveHour);
        Assert.IsType<RetryDisposition.UntilAvailable>(RequestRetry.Disposition(error));
        Assert.Equal(RequestRetry.FiveHourProbe, RequestRetry.Hint(error));
        Assert.True(RetryPolicy.Standard.ShouldRetry(error, 500), "waited out for as long as it takes");
    }

    [Fact]
    public void KimiWeeklyLimit()
    {
        var limit = RequestRetry.UsageLimitOf(LlmException.Http(429, KimiWeekly), Now);
        Assert.Equal(UsageWindow.Weekly, limit?.Window);
        Assert.Equal(RequestRetry.WeeklyProbe, limit?.Wait);
    }

    /// <summary>Kimi Code sends some of these as a 403, which used to end the turn at once.</summary>
    [Fact]
    public void AUsageLimitSentAs403IsWaitedOutToo()
    {
        var error = LlmException.Http(403, KimiFiveHour);
        Assert.IsType<RetryDisposition.UntilAvailable>(RequestRetry.Disposition(error));
        Assert.True(RetryPolicy.Standard.ShouldRetry(error, 1));
        // Also when the provider's explanation marked it permanent (Windows explains Kimi Code's 403 in plain words).
        var explained = LlmException.Rejected(403, "The Kimi Code usage limit for this window is used up.", KimiFiveHour, permanent: true);
        Assert.IsType<RetryDisposition.UntilAvailable>(RequestRetry.Disposition(explained));
        Assert.Equal(RequestRetry.FiveHourProbe, RequestRetry.Hint(explained));
        // An ordinary 403 still fails.
        Assert.IsType<RetryDisposition.Fail>(RequestRetry.Disposition(LlmException.Http(403, "only available for Coding Agents")));
        Assert.IsType<RetryDisposition.Fail>(RequestRetry.Disposition(LlmException.Http(403, "forbidden")));
    }

    [Fact]
    public void ANamedResetTimeIsWaitedForPastTheHourCap()
    {
        // Three hours off, as a JSON field…
        var body = $$$"""{"error":{"message":"5-hour usage limit reached","reset_at":"{{{Iso(Now.AddHours(3))}}}"}}""";
        var limit = RequestRetry.UsageLimitIn(body, Now);
        Assert.Equal(3 * 3_600, limit?.ResetsIn?.TotalSeconds ?? 0, 0);
        Assert.Equal(3 * 3_600 + RequestRetry.ResetGrace.TotalSeconds, limit?.Wait.TotalSeconds ?? 0, 0);
        var throttled = OpenAiClient.Throttle(429, NoHeaders(), body, Now);
        Assert.NotNull(throttled?.RetryAfter);
        Assert.True(throttled.RetryAfter > RequestRetry.LongestHint, "not cut to an hour");
        var hint = RequestRetry.Hint(LlmException.Throttled(429, throttled.RetryAfter, body));
        Assert.InRange(hint?.TotalSeconds ?? 0, 3 * 3_600 + RequestRetry.ResetGrace.TotalSeconds - 2, 3 * 3_600 + RequestRetry.ResetGrace.TotalSeconds + 2);
        // …as epoch seconds and milliseconds…
        var epoch = Now.AddSeconds(600).ToUnixTimeSeconds();
        Assert.Equal(600, RequestRetry.ResetTime($$"""{"resets_at": {{epoch}}}""", Now)?.TotalSeconds ?? 0, 0);
        Assert.Equal(600, RequestRetry.ResetTime($$$"""{"error":{"resetAt": {{{epoch * 1000}}}}}""", Now)?.TotalSeconds ?? 0, 0);
        // …as seconds to wait…
        Assert.Equal(TimeSpan.FromSeconds(7_200), RequestRetry.ResetTime("""{"retry_after": 7200}""", Now));
        // …and in the prose.
        Assert.Equal(TimeSpan.FromSeconds(3 * 3_600 + 12 * 60), RequestRetry.ResetTime("Usage limit reached. Resets in 3h 12m.", Now));
        Assert.Equal(TimeSpan.FromSeconds(2 * 3_600 + 5 * 60), RequestRetry.ResetTime("quota used up, try again in 2 hours 5 minutes", Now));
        Assert.Equal(1_800, RequestRetry.ResetTime($"Your quota resets at {Iso(Now.AddSeconds(1_800))}", Now)?.TotalSeconds ?? 0, 0);
        // A zone given as an offset, and a provider's own JSON carried as a string.
        var beijing = Now.AddSeconds(1_800).ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        Assert.Equal(1_800, RequestRetry.ResetTime($"resets at {beijing}+0800", Now)?.TotalSeconds ?? 0, 0);
        Assert.Equal(TimeSpan.FromSeconds(90), RequestRetry.ResetTime("""{"error":{"message":"{\"reset_in\": 90}"}}""", Now));
        Assert.Null(RequestRetry.ResetTime("Your quota will reset when the current 5-hour window ends.", Now)); // "5-hour" is the window's length, not the time left
    }

    /// <summary>A reset time that doesn't say its zone could be in any of them (Z.ai's is most likely Beijing time): it isn't taken
    /// as UTC, which could be hours late — the window's probe applies, so the chat carries on within minutes of the real reset.</summary>
    [Fact]
    public void AResetTimeWithoutAZoneIsCheckedOnTheWindowsProbe()
    {
        var at = Now.AddHours(3).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        Assert.Null(RequestRetry.ResetTime($"Your limit will reset at {at}", Now));
        Assert.Null(RequestRetry.ResetTime($$"""{"reset_at":"{{at}}"}""", Now));
        // With its zone it is waited for.
        Assert.Equal(3 * 3_600, RequestRetry.ResetTime($"Your limit will reset at {at} UTC", Now)?.TotalSeconds ?? 0, 0);
        Assert.Equal(3 * 3_600, RequestRetry.ResetTime($$"""{"reset_at":"{{at}}Z"}""", Now)?.TotalSeconds ?? 0, 0);
    }

    /// <summary>Z.ai's GLM Coding Plan: its usage-limit codes are waited out, even after its explanation marked them permanent and
    /// whatever the message beside them says. Its "no balance" code is not one.</summary>
    [Fact]
    public void ZaisUsageLimitCodesAreWaitedOut()
    {
        var at = Now.AddHours(3).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var fiveHour = $$$"""{"error":{"code":"1308","message":"Usage limit reached for 5 hour. Your limit will reset at {{{at}}}"}}""";
        var explained = LlmException.Rejected(429, ZaiErrors.Explain(429, fiveHour, ZaiEndpoint.Coding, "glm-5.4")!.Message, fiveHour, permanent: true);
        Assert.IsType<RetryDisposition.UntilAvailable>(RequestRetry.Disposition(explained));
        Assert.Equal(new UsageLimit(UsageWindow.FiveHour), RequestRetry.UsageLimitOf(explained, Now));
        Assert.Equal(RequestRetry.FiveHourProbe, RequestRetry.Hint(explained));
        Assert.StartsWith("the 5-hour usage limit is used up (HTTP 429)", RequestRetry.Reason(explained));

        var weekly = $$$"""{"error":{"code":1310,"message":"Weekly/Monthly Limit Exhausted. Your limit will reset at {{{at}}}"}}""";
        Assert.Equal(new UsageLimit(UsageWindow.Weekly), RequestRetry.UsageLimitOf(LlmException.Http(429, weekly), Now));
        Assert.Null(RequestRetry.UsageLimitOf(LlmException.Http(429,
            """{"error":{"code":"1113","message":"Insufficient balance or no resource package. Please recharge."}}""")));
    }

    /// <summary>A reset stamp no date can hold (microseconds, nanoseconds, a nonsense number) is no reset time: the window's own
    /// probe applies, and nothing throws out of the retry path (the turn used to end on an ArgumentOutOfRangeException).</summary>
    [Theory]
    [InlineData("1797810800000000")] // microseconds
    [InlineData("1797810800000000000")] // nanoseconds
    [InlineData("1e300")]
    [InlineData("\"Infinity\"")]
    public void AResetStampNoDateCanHoldFallsBackToTheProbe(string stamp)
    {
        var body = $$$"""{"error":{"message":"You've reached your 5-hour usage limit.","reset_at":{{{stamp}}}}}""";
        Assert.Null(RequestRetry.ResetTime(body, Now));
        var limit = RequestRetry.UsageLimitIn(body, Now);
        Assert.Equal(new UsageLimit(UsageWindow.FiveHour), limit);
        var error = OpenAiClient.Throttle(429, NoHeaders(), body, Now)!;
        Assert.Equal(RequestRetry.FiveHourProbe, error.RetryAfter);
        Assert.IsType<RetryDisposition.UntilAvailable>(RequestRetry.Disposition(LlmException.Http(403, body)));
        Assert.Equal(RequestRetry.FiveHourProbe, RequestRetry.Hint(LlmException.Http(403, body)));
        Assert.True(RequestRetry.IsUsageReason(RequestRetry.Reason(error)));
    }

    [Fact]
    public void AMonthOffResetIsCappedAtAWeek() =>
        Assert.Equal(RequestRetry.LongestUsageWait, new UsageLimit(UsageWindow.Weekly, TimeSpan.FromDays(40)).Wait);

    [Fact]
    public void PerMinuteLimitsAreNotUsageWindows()
    {
        Assert.Null(RequestRetry.UsageLimitIn("Rate limit exceeded: too many requests per minute"));
        Assert.Null(RequestRetry.UsageLimitIn("""{"error":{"message":"Your account request reached max request: 3, please try again after 1 seconds","type":"rate_limit_reached_error"}}"""));
        Assert.Null(RequestRetry.UsageLimitOf(LlmException.Http(500, KimiFiveHour))); // only refusals count
        // A context overflow is never one, whatever it says.
        Assert.Null(RequestRetry.UsageLimitOf(LlmException.Overflow(0, "5-hour usage limit window")));
    }

    [Fact]
    public void TheSettingOffEndsTheTurnAtOnce()
    {
        var policy = RetryPolicy.Standard with { WaitsOutUsageLimits = false };
        Assert.False(policy.ShouldRetry(LlmException.Http(429, KimiFiveHour), 1));
        Assert.True(policy.ShouldRetry(LlmException.Http(503, ""), 1)); // other failures still retry
        Assert.True(RetryPolicy.Standard.WaitsOutUsageLimits);
    }

    [Fact]
    public void TheStatusLineSaysItIsPausedAndWhy()
    {
        var reason = RequestRetry.Reason(LlmException.Http(429, KimiFiveHour));
        Assert.Contains("5-hour usage limit", reason);
        Assert.True(RequestRetry.IsUsageReason(reason));
        Assert.False(RequestRetry.IsUsageReason(RequestRetry.Reason(LlmException.Http(503, ""))));
        var named = RequestRetry.UsageReason(new UsageLimit(UsageWindow.FiveHour, TimeSpan.FromSeconds(3 * 3_600 + 60)), 429);
        Assert.Contains("resets in 3h 1m", named);
        Assert.Equal("42s", RequestRetry.Spoken(TimeSpan.FromSeconds(42)));
        Assert.Equal("12m", RequestRetry.Spoken(TimeSpan.FromSeconds(12 * 60 + 5)));
        Assert.Equal("2d 3h", RequestRetry.Spoken(TimeSpan.FromSeconds(2 * 86_400 + 3 * 3_600)));
    }

    /// <summary>The engine waits the usage window out and then finishes the turn by itself.</summary>
    [Fact]
    public async Task TheEngineWaitsAndCarriesOn()
    {
        var client = new FlakyClient(() => LlmException.Throttled(429, RequestRetry.FiveHourProbe, KimiFiveHour), failures: 2,
            then: new ScriptedClient(new Turn("picked up again")));
        using var root = new TempDirectory("vision-usage-limit");
        var engine = new Engine(client, new ToolRegistry([]), "system",
            new EngineConfig("kimi-for-coding") { MaxIterations = 3, ToolTimeout = TimeSpan.FromSeconds(5), Retry = new RetryPolicy { Delay = _ => TimeSpan.Zero } },
            root.Path, new PermissionPolicy(PermissionPreset.WorkspaceWrite, root.Path), Gates.Allow);
        var waits = new List<TimeSpan>();
        var reasons = new List<string>();
        // The real wait is minutes; the test only checks what the engine asked for, so it waits no time.
        RequestRetry.SleepOverride = wait =>
        {
            lock (waits) waits.Add(wait);
        };
        try
        {
            var result = await engine.RunAsync([], "go", sink: e =>
            {
                if (e is EngineEvent.Retrying retrying) lock (reasons) reasons.Add(retrying.Reason);
            });
            Assert.Equal("picked up again", result.FinalText);
        }
        finally
        {
            RequestRetry.SleepOverride = null;
        }
        Assert.Equal(3, client.Requests.Count);
        Assert.Equal(2, waits.Count);
        Assert.All(waits, wait => Assert.True(wait >= RequestRetry.FiveHourProbe, wait.ToString()));
        Assert.All(reasons, reason => Assert.True(RequestRetry.IsUsageReason(reason), reason));
    }

    /// <summary>With the setting off, the refusal ends the turn at once.</summary>
    [Fact]
    public async Task WithTheSettingOffTheEngineStopsAtOnce()
    {
        var client = new FlakyClient(() => LlmException.Throttled(429, RequestRetry.FiveHourProbe, KimiFiveHour), failures: 1,
            then: new ScriptedClient(new Turn("never")));
        using var root = new TempDirectory("vision-usage-limit-off");
        var engine = new Engine(client, new ToolRegistry([]), "system",
            new EngineConfig("kimi-for-coding")
            {
                MaxIterations = 3, ToolTimeout = TimeSpan.FromSeconds(5),
                Retry = new RetryPolicy { Delay = _ => TimeSpan.Zero, WaitsOutUsageLimits = false },
            },
            root.Path, new PermissionPolicy(PermissionPreset.WorkspaceWrite, root.Path), Gates.Allow);
        var error = await Assert.ThrowsAsync<LlmException>(() => engine.RunAsync([], "go"));
        Assert.Equal(429, error.StatusCode);
        Assert.Single(client.Requests);
    }

    /// <summary>The wait between retries runs by the wall clock and ends at once on Stop.</summary>
    [Fact]
    public async Task TheWaitEndsOnTimeAndOnStop()
    {
        var watch = Stopwatch.StartNew();
        await RequestRetry.SleepAsync(TimeSpan.FromMilliseconds(120), CancellationToken.None);
        // Timers tick in ~15.6 ms steps on Windows: allow one step early.
        Assert.True(watch.ElapsedMilliseconds >= 100, watch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture));

        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        watch.Restart();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RequestRetry.SleepAsync(RequestRetry.FiveHourProbe, stop.Token));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30));
    }
}
