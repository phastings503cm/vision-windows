using System.Net;

namespace Vision.Core.Tests;

/// <summary>Guardian asking Vision to slow down for a named time: the chat waits that long in Guardian's own words, and the
/// refusal counts as a throttle (so every chat on the route waits with it).</summary>
public sealed class GuardianThrottleTests
{
    [Fact]
    public void ASlowDownWithRetryAfterIsAThrottleInGuardiansWords()
    {
        using var response = new HttpResponseMessage((HttpStatusCode)429);
        response.Headers.TryAddWithoutValidation("Retry-After", "12");
        const string body = """{"error":"rate_limited","status":429,"message":"Slow down"}""";
        var error = GuardianProxyRefusals.ToLlmException(GuardianError.FromResponse(429, body, response.Headers), body);

        Assert.True(error.IsThrottled);
        Assert.Equal(TimeSpan.FromSeconds(12), error.RetryAfter);
        Assert.False(error.Permanent);
        Assert.Equal(429, error.StatusCode);
        Assert.Contains("Slow down", error.Message); // Guardian's sentence, not the generic one
        Assert.DoesNotContain("The model server is limiting requests", error.Message);
        Assert.True(RequestRetry.Wait(TimeSpan.FromSeconds(2), error, 1) >= TimeSpan.FromSeconds(12));

        // A slow-down without a time stays an ordinary retryable refusal; a budget is never a throttle.
        Assert.False(GuardianProxyRefusals.ToLlmException(GuardianError.FromResponse(429, body), body).IsThrottled);
        using var budget = new HttpResponseMessage((HttpStatusCode)429);
        budget.Headers.TryAddWithoutValidation("Retry-After", "12");
        const string tokens = """{"error":"limit_reached","status":429,"message":"Tokens"}""";
        var limit = GuardianProxyRefusals.ToLlmException(GuardianError.FromResponse(429, tokens, budget.Headers), tokens);
        Assert.False(limit.IsThrottled);
        Assert.True(limit.Permanent);
    }
}
