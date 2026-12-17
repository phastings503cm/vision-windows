using System.Diagnostics;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Vision.App.Infrastructure;

/// <summary>Watches what happens to the app as a whole, and says when it matters.
///
/// Wake after a long sleep: a stream open when the PC went to sleep may sit on a socket the server gave up on, which nothing
/// reports for up to ten minutes. After a sleep of at least <see cref="LongSleep"/> (measured from the sleep notification, on
/// the wall clock, which keeps counting while asleep), the app cancels the model requests in flight and each chat retries at
/// once. Network changes alone are deliberately not a reason: they fire for VPNs and virtual adapters too, and would cut
/// healthy streams.</summary>
public sealed class AppHealth(Dispatcher dispatcher)
{
    /// <summary>A sleep at least this long cancels the model requests in flight on wake.</summary>
    public static readonly TimeSpan LongSleep = TimeSpan.FromSeconds(60);

    private readonly Lock _lock = new();
    private DateTimeOffset? _sleptAt;
    private Action<TimeSpan>? _onLongWake;
    private bool _started;

    /// <summary>Start watching (on the UI thread). <paramref name="onLongWake"/> gets how long the PC slept, on the UI
    /// thread.</summary>
    public void Start(Action<TimeSpan> onLongWake)
    {
        if (_started) return;
        _started = true;
        _onLongWake = onLongWake;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    /// <summary>Stop watching (app exit): SystemEvents is static, so a handler left on it outlives the app's model.</summary>
    public void Stop()
    {
        if (!_started) return;
        _started = false;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _onLongWake = null;
    }

    /// <summary>How long the PC slept, when it slept long enough to cut the streams open before it; null otherwise (or when
    /// the sleep wasn't seen starting).</summary>
    public static TimeSpan? LongSleepDuration(DateTimeOffset? sleptAt, DateTimeOffset wokeAt, TimeSpan? threshold = null)
    {
        if (sleptAt is not { } at) return null;
        var slept = wokeAt - at;
        return slept >= (threshold ?? LongSleep) ? slept : null;
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        switch (e.Mode)
        {
            case PowerModes.Suspend:
                lock (_lock) _sleptAt = DateTimeOffset.UtcNow;
                Trace.TraceInformation("going to sleep");
                break;
            case PowerModes.Resume:
            {
                var woke = DateTimeOffset.UtcNow;
                DateTimeOffset? sleptAt;
                lock (_lock)
                {
                    sleptAt = _sleptAt;
                    _sleptAt = null;
                }
                if (LongSleepDuration(sleptAt, woke) is not { } slept)
                {
                    Trace.TraceInformation("woke after a short sleep");
                    return;
                }
                dispatcher.BeginInvoke(DispatcherPriority.Normal, () => _onLongWake?.Invoke(slept));
                break;
            }
        }
    }
}
