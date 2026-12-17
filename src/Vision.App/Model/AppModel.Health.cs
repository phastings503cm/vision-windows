using System.Windows.Threading;
using Vision.App.Infrastructure;

namespace Vision.App.Model;

// MARK: - Watching the app as a whole (sleep and wake)

public sealed partial class AppModel
{
    private AppHealth? _health;

    /// <summary>Start watching for sleep and wake (from <see cref="Start"/>, on the UI thread; the self-test never starts it).</summary>
    private void StartHealth()
    {
        _health ??= new AppHealth(Dispatcher.CurrentDispatcher);
        _health.Start(onLongWake: slept => Host.DidWakeFromLongSleep(slept));
    }

    private void StopHealth() => _health?.Stop();
}
