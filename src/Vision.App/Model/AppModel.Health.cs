using System.Windows.Threading;
using Vision.App.Infrastructure;

namespace Vision.App.Model;

// MARK: - Watching the app as a whole (sleep and wake, memory pressure, a stuck window, saves that didn't land)

public sealed partial class AppModel
{
    private AppHealth? _health;

    /// <summary>Start watching for sleep and wake, low memory and a UI thread that stops answering, and send saves that fail
    /// anywhere to the banner (from <see cref="Start"/>, on the UI thread; the self-test never starts it).</summary>
    private void StartHealth()
    {
        _health ??= new AppHealth(Dispatcher.CurrentDispatcher);
        _health.Start(onLongWake: slept => Host.DidWakeFromLongSleep(slept),
            onMemoryPressure: () => Host.RelieveMemoryPressure(),
            onSaveFailure: Host.ReportSaveFailure,
            onSaveRecovered: Host.ClearSaveFailure);
    }

    private void StopHealth() => _health?.Stop();
}
