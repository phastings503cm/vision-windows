using System.Collections.Concurrent;
using Vision.App.Infrastructure;

namespace Vision.App.Tests;

/// <summary>Vision for macOS 0.23's main-thread watchdog (testTheWatchdogReportsAStuckQueueOnceAndHowLongItLasted): a thread
/// that stops answering is reported once, and how long it lasted when it answers again.</summary>
public sealed class UiWatchdogTests
{
    /// <summary>Hand an action to the watched worker; a tick already under way when the test winds the worker down posts into
    /// nothing (the app's dispatcher never refuses one).</summary>
    private static void Post(BlockingCollection<Action> work, Action action)
    {
        try
        {
            work.Add(action);
        }
        catch (InvalidOperationException)
        {
            // Completed or disposed: the test is over.
        }
    }

    [Fact]
    public void AStuckThreadIsReportedOnceAndHowLongItLasted()
    {
        // The watched "UI thread": a worker taking actions from a queue, blocked for 0.8 s by the first one.
        using var work = new BlockingCollection<Action>();
        var worker = new Thread(() =>
        {
            foreach (var action in work.GetConsumingEnumerable()) action();
        }) { IsBackground = true };
        worker.Start();
        var events = new ConcurrentQueue<(string Kind, TimeSpan Length)>();
        using var recovered = new ManualResetEventSlim();
        using var watchdog = new UiWatchdog(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(50), a => Post(work, a),
            onHang: blocked => events.Enqueue(("hang", blocked)),
            onRecover: total =>
            {
                events.Enqueue(("recover", total));
                recovered.Set();
            });
        work.Add(() => Thread.Sleep(800));
        watchdog.Start();
        Assert.True(recovered.Wait(TimeSpan.FromSeconds(10)), "the recovery was never reported");
        Thread.Sleep(300); // a healthy thread afterwards reports nothing more
        watchdog.Stop();
        work.CompleteAdding();

        var seen = events.ToArray();
        Assert.Equal(["hang", "recover"], seen.Select(e => e.Kind));
        Assert.True(seen[0].Length >= TimeSpan.FromMilliseconds(300), $"hang reported at {seen[0].Length}");
        Assert.True(seen[1].Length >= TimeSpan.FromMilliseconds(300), $"recovered after {seen[1].Length}");
    }

    [Fact]
    public void AHealthyThreadIsNeverReported()
    {
        using var work = new BlockingCollection<Action>();
        var worker = new Thread(() =>
        {
            foreach (var action in work.GetConsumingEnumerable()) action();
        }) { IsBackground = true };
        worker.Start();
        var reports = 0;
        using var watchdog = new UiWatchdog(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(20), a => Post(work, a),
            onHang: _ => Interlocked.Increment(ref reports), onRecover: _ => Interlocked.Increment(ref reports));
        watchdog.Start();
        Thread.Sleep(500);
        watchdog.Stop();
        work.CompleteAdding();
        Assert.Equal(0, reports);
    }

    [Fact]
    public void ASleepIsNotAHang()
    {
        // Time is the awake clock, and the wake forgets the ping sent just before the sleep.
        var clock = TimeSpan.Zero;
        var posted = new List<Action>();
        var hangs = new List<TimeSpan>();
        var watchdog = new UiWatchdog(TimeSpan.FromSeconds(2), TimeSpan.FromHours(1), posted.Add,
            onHang: hangs.Add, onRecover: _ => { }, clock: () => clock);
        watchdog.Start();
        watchdog.Tick(); // a ping goes out
        Assert.Single(posted);
        clock += TimeSpan.FromMinutes(30); // (a wall clock would have moved on while asleep)
        watchdog.Reset(); // the PC woke
        watchdog.Tick(); // a fresh ping, not a 30-minute hang
        Assert.Empty(hangs);
        Assert.Equal(2, posted.Count);

        // Without the wake, the same wait is a hang, reported once.
        clock += TimeSpan.FromSeconds(3);
        watchdog.Tick();
        watchdog.Tick();
        Assert.Equal([TimeSpan.FromSeconds(3)], hangs);
        watchdog.Stop();
        Assert.Equal(TimeSpan.FromSeconds(2), UiWatchdog.HangThreshold);
    }
}
