using System.Diagnostics;

namespace Vision.Core.Tests.Soak;

// MARK: - How long the UI thread takes to answer
//
// Ten times a second, from a thread of its own, the monitor posts an empty action to the thread it watches and times how long
// it takes to run: exactly what a click waits for, and what a frozen window is made of. Like the app's UiWatchdog it is handed
// the posting (the soak: the Dispatcher's BeginInvoke at Input priority — AgentHost delivers engine events at Normal, which
// runs first, so a flood of deltas shows up here as it would to the person clicking). The Mac's MainLagMonitor
// (SoakProbes.swift), with its percentiles.

/// <summary>Counts of a run's pings (milliseconds): the Mac's pct(p) = sorted[min(n - 1, Int(n * p))].</summary>
public sealed record LagSummary(int Count, double P50, double P99, double P999, double Max, int Over100, int Over250, int Over1000,
                                int Over2000);

/// <summary>Times the round trip of an action posted to another thread (see the file comment).</summary>
/// <param name="post">Runs an action on the thread watched.</param>
public sealed class LagMonitor(Action<Action> post) : IDisposable
{
    private readonly Lock _lock = new();
    private readonly List<double> _lags = [];
    private double _windowMax;
    private double _overallMax;
    /// <summary>When the ping still waiting was posted (Stopwatch timestamp).</summary>
    private long? _outstandingSince;
    private volatile bool _stopped;
    private Thread? _thread;

    /// <summary>The pause between one answer and the next ping.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromMilliseconds(100);

    public void Start()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "soak-ui-lag", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public void Stop() => _stopped = true;

    public void Dispose() => Stop();

    private void Loop()
    {
        while (!_stopped)
        {
            var posted = Stopwatch.GetTimestamp();
            lock (_lock) _outstandingSince = posted;
            // A ping that never comes back (the thread watched has gone) must not keep this thread waiting: it looks again now
            // and then whether it was stopped. Not disposed then, since the action may still run later.
            var answered = new ManualResetEventSlim(false);
            try
            {
                post(answered.Set);
            }
            catch (Exception)
            {
                // The thread watched no longer takes work.
                return;
            }
            while (!answered.Wait(250))
            {
                if (_stopped) return;
            }
            answered.Dispose();
            Record(Stopwatch.GetElapsedTime(posted).TotalMilliseconds);
            Thread.Sleep(Interval);
        }
    }

    /// <summary>One ping's round trip (the loop; tests feed it directly).</summary>
    public void Record(double lagMs)
    {
        lock (_lock)
        {
            _outstandingSince = null;
            _lags.Add(lagMs);
            _windowMax = Math.Max(_windowMax, lagMs);
            _overallMax = Math.Max(_overallMax, lagMs);
        }
    }

    /// <summary>The longest round trip (ms) since the last call, counting a ping still waiting for its answer.</summary>
    public double TakeWindowMax()
    {
        lock (_lock)
        {
            var max = _windowMax;
            if (_outstandingSince is { } since) max = Math.Max(max, Stopwatch.GetElapsedTime(since).TotalMilliseconds);
            _windowMax = 0;
            return max;
        }
    }

    public LagSummary Summary()
    {
        lock (_lock) return Summarize(_lags, _overallMax);
    }

    /// <summary>The summary of <paramref name="lags"/> (ms).</summary>
    public static LagSummary Summarize(IReadOnlyList<double> lags, double? max = null)
    {
        var sorted = lags.Order().ToList();
        double Pct(double p) => sorted.Count == 0 ? 0 : sorted[Math.Min(sorted.Count - 1, (int)(sorted.Count * p))];
        return new LagSummary(sorted.Count, Pct(0.5), Pct(0.99), Pct(0.999), max ?? (sorted.Count == 0 ? 0 : sorted[^1]),
                              sorted.Count(l => l > 100), sorted.Count(l => l > 250), sorted.Count(l => l > 1000), sorted.Count(l => l > 2000));
    }
}
