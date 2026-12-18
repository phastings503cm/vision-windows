using System.Windows.Threading;
using Microsoft.Win32;
using Vision.Core;

namespace Vision.App.Infrastructure;

/// <summary>Watches what happens to the app as a whole, and says when it matters.
///
/// Wake after a long sleep: a stream open when the PC went to sleep may sit on a socket the server gave up on, which nothing
/// reports for up to ten minutes. After a sleep of at least <see cref="LongSleep"/> (measured from the sleep notification, on
/// the wall clock, which keeps counting while asleep), the app cancels the model requests in flight and each chat retries at
/// once. Network changes alone are deliberately not a reason: they fire for VPNs and virtual adapters too, and would cut
/// healthy streams.
///
/// Memory pressure: Windows' low-memory signal (<see cref="Vision.Windows.MemoryPressure"/>) lets idle chats' memory go before
/// the PC starts paging. A stuck UI thread: <see cref="UiWatchdog"/> writes a marker to the diagnostic log when the window hasn't
/// answered for two seconds, and how long it lasted. Saves that didn't land, from anywhere in the app
/// (<see cref="ReportSaveFailure(string, Exception)"/>), go to the banner. The same pieces as Vision for macOS's AppHealth.</summary>
public sealed class AppHealth(Dispatcher dispatcher)
{
    /// <summary>A sleep at least this long cancels the model requests in flight on wake.</summary>
    public static readonly TimeSpan LongSleep = TimeSpan.FromSeconds(60);

    private readonly Lock _lock = new();
    private DateTimeOffset? _sleptAt;
    private Action<TimeSpan>? _onLongWake;
    private Action? _onMemoryPressure;
    private Vision.Windows.MemoryPressure? _pressure;
    private UiWatchdog? _watchdog;
    private bool _started;

    /// <summary>Start watching (on the UI thread). <paramref name="onLongWake"/> gets how long the PC slept, and
    /// <paramref name="onMemoryPressure"/> is told memory is low — both on the UI thread. Saves that fail anywhere go to
    /// <paramref name="onSaveFailure"/> (what, why), and a save that lands again to <paramref name="onSaveRecovered"/>.</summary>
    public void Start(Action<TimeSpan> onLongWake, Action? onMemoryPressure = null,
                      Action<string, string>? onSaveFailure = null, Action<string>? onSaveRecovered = null)
    {
        if (_started) return;
        _started = true;
        _onLongWake = onLongWake;
        _onMemoryPressure = onMemoryPressure;
        SaveFailureSink = onSaveFailure;
        SaveRecoveredSink = onSaveRecovered;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        if (onMemoryPressure is not null)
        {
            _pressure = Vision.Windows.MemoryPressure.Start();
            if (_pressure is not null) _pressure.Low += OnMemoryLow;
        }
        _watchdog = new UiWatchdog(UiWatchdog.HangThreshold, TimeSpan.FromSeconds(1),
            action => dispatcher.BeginInvoke(DispatcherPriority.Normal, action),
            onHang: blocked => DiagnosticLog.Fault(DiagnosticCategory.Lifecycle,
                $"main-thread-hang: the UI thread hasn't answered for {blocked.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}s (marker only, no stack)"),
            onRecover: total => DiagnosticLog.Error(DiagnosticCategory.Lifecycle,
                $"main-thread-hang ended: the UI thread was blocked for about {total.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}s"));
        _watchdog.Start();
        DiagnosticLog.Info(DiagnosticCategory.Lifecycle, "health monitoring started");
    }

    /// <summary>Stop watching (app exit): SystemEvents is static, so a handler left on it outlives the app's model.</summary>
    public void Stop()
    {
        if (!_started) return;
        _started = false;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _onLongWake = null;
        _onMemoryPressure = null;
        SaveFailureSink = null;
        SaveRecoveredSink = null;
        _pressure?.Dispose();
        _pressure = null;
        _watchdog?.Dispose();
        _watchdog = null;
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
                DiagnosticLog.Notice(DiagnosticCategory.Lifecycle, "going to sleep");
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
                // A ping sent just before the sleep is not a hang.
                _watchdog?.Reset();
                if (LongSleepDuration(sleptAt, woke) is not { } slept)
                {
                    DiagnosticLog.Notice(DiagnosticCategory.Lifecycle, "woke after a short sleep");
                    return;
                }
                dispatcher.BeginInvoke(DispatcherPriority.Normal, () => _onLongWake?.Invoke(slept));
                break;
            }
        }
    }

    private void OnMemoryLow() => dispatcher.BeginInvoke(DispatcherPriority.Background, () => _onMemoryPressure?.Invoke());

    // MARK: - Saves that didn't land, from anywhere in the app

    private static volatile Action<string, string>? SaveFailureSink;
    private static volatile Action<string>? SaveRecoveredSink;

    /// <summary>Something couldn't be saved (<paramref name="what"/> as the banner says it: "this conversation", "your
    /// automations"…): logged, and said in the banner — at most once every two minutes for the same <paramref name="what"/>.
    /// Safe from any thread. Before the app has started watching, it is only logged.</summary>
    public static void ReportSaveFailure(string what, Exception error) => ReportSaveFailure(what, error.Message);

    /// <inheritdoc cref="ReportSaveFailure(string, Exception)"/>
    public static void ReportSaveFailure(string what, string reason)
    {
        if (SaveFailureSink is { } sink) sink(what, reason);
        else DiagnosticLog.Error(DiagnosticCategory.Persistence, $"couldn't save {what}: {reason}");
    }

    /// <summary>A save of <paramref name="what"/> landed after one that failed: its next failure is said at once, and its banner
    /// comes down if it is still up. Safe from any thread.</summary>
    public static void ClearSaveFailure(string what) => SaveRecoveredSink?.Invoke(what);
}
