using Vision.Core;

namespace Vision.App.Infrastructure;

/// <summary>Pings the UI thread from a background timer and reports when it stops answering. Each tick either sends a ping
/// (none outstanding) or, when the last one hasn't come back for <c>threshold</c>, reports the hang once; the UI thread
/// answering reports how long it lasted, so a "Not responding" moment can be matched to a time in the diagnostic log. Time is
/// <see cref="AwakeClock"/>, which stops while the PC sleeps, so a sleep is never mistaken for a hang. Costs one tiny
/// dispatcher call a second. The same as Vision for macOS's MainThreadWatchdog.</summary>
/// <param name="post">Runs an action on the thread watched (the app: the dispatcher's BeginInvoke).</param>
/// <param name="onHang">How long the thread has been blocked, reported once per hang (on the timer's thread).</param>
/// <param name="onRecover">How long it was blocked in all, once it answers after a reported hang (on the watched thread).</param>
public sealed class UiWatchdog(TimeSpan threshold, TimeSpan interval, Action<Action> post, Action<TimeSpan> onHang,
                               Action<TimeSpan> onRecover, Func<TimeSpan>? clock = null) : IDisposable
{
    /// <summary>The UI thread not answering for this long is logged.</summary>
    public static readonly TimeSpan HangThreshold = TimeSpan.FromSeconds(2);

    private readonly Func<TimeSpan> _clock = clock ?? (() => AwakeClock.Now);
    private readonly Lock _lock = new();
    private Timer? _timer;
    /// <summary>When the ping still waiting for an answer was sent.</summary>
    private TimeSpan? _pingSentAt;
    private bool _reported;

    public void Start()
    {
        lock (_lock)
        {
            _timer ??= new Timer(_ => Tick(), null, interval, interval);
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            _timer?.Dispose();
            _timer = null;
            _pingSentAt = null;
            _reported = false;
        }
    }

    public void Dispose() => Stop();

    /// <summary>Forget the ping outstanding (the PC woke: a ping sent just before the sleep isn't a hang).</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _pingSentAt = null;
            _reported = false;
        }
    }

    /// <summary>One tick of the timer (tests drive it by hand).</summary>
    internal void Tick()
    {
        var now = _clock();
        TimeSpan? hang = null;
        bool send;
        lock (_lock)
        {
            if (_timer is null) return;
            if (_pingSentAt is { } sent)
            {
                var blocked = now - sent;
                if (blocked >= threshold && !_reported)
                {
                    _reported = true;
                    hang = blocked;
                }
                send = false;
            }
            else
            {
                _pingSentAt = now;
                send = true;
            }
        }
        if (hang is { } blockedFor) onHang(blockedFor);
        if (send) post(Answered);
    }

    private void Answered()
    {
        var now = _clock();
        TimeSpan? recovered = null;
        lock (_lock)
        {
            if (_reported && _pingSentAt is { } sent) recovered = now - sent;
            _pingSentAt = null;
            _reported = false;
        }
        if (recovered is { } total) onRecover(total);
    }
}
