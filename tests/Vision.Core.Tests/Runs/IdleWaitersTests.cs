using System.Diagnostics;

namespace Vision.Core.Tests;

/// <summary>Waiting for a chat to be idle without polling: a wait ends when it is woken, cancelled or timed out, and takes its
/// timeout with it (ported from Vision for macOS's IdleWaitersTests).</summary>
public sealed class IdleWaitersTests
{
    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task AWaitEndsWhenWokenCancelledOrTimedOut()
    {
        var waiters = new IdleWaiters();

        var woken = waiters.WaitAsync("a", TimeSpan.FromSeconds(30));
        await WaitUntil(() => waiters.Count == 1);
        Assert.Equal(["a"], waiters.WaitingIds);
        waiters.ResumeAll("a");
        await woken.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(waiters.IsEmpty);

        using var stop = new CancellationTokenSource();
        var cancelled = waiters.WaitAsync("b", TimeSpan.FromSeconds(30), stop.Token);
        await WaitUntil(() => waiters.Count == 1);
        stop.Cancel();
        await cancelled.WaitAsync(TimeSpan.FromSeconds(5)); // ends without throwing
        await WaitUntil(() => waiters.IsEmpty);

        // A wait that ended takes its timeout with it (it used to sleep on for the full 30 s, one per wake-up).
        await WaitUntil(() => waiters.Timers == 0);

        var started = Stopwatch.StartNew();
        await waiters.WaitAsync("c", TimeSpan.FromMilliseconds(50));
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(5), "the timeout is a safety net");
        Assert.True(waiters.IsEmpty);
        Assert.Equal(0, waiters.Timers);
    }

    [Fact]
    public async Task WakingAChatWakesEveryWaitForItAndNoOther()
    {
        var waiters = new IdleWaiters();
        var first = waiters.WaitAsync("a", TimeSpan.FromSeconds(30));
        var second = waiters.WaitAsync("a", TimeSpan.FromSeconds(30));
        var other = waiters.WaitAsync("b", TimeSpan.FromSeconds(30));
        await WaitUntil(() => waiters.Count == 3);

        waiters.ResumeAll("a");
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(other.IsCompleted);
        Assert.Equal(["b"], waiters.WaitingIds);

        waiters.ResumeAll("nobody"); // nothing waits on it: nothing happens
        waiters.ResumeAll("b");
        await other.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(waiters.IsEmpty);
    }

    [Fact]
    public async Task AnAlreadyCancelledWaitEndsAtOnce()
    {
        var waiters = new IdleWaiters();
        await waiters.WaitAsync("a", TimeSpan.FromSeconds(30), new CancellationToken(canceled: true)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(waiters.IsEmpty);
        Assert.Equal(0, waiters.Timers);
    }
}
