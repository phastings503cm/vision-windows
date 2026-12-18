using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Vision.Windows;

// MARK: - Memory pressure
//
// Windows' own low-memory signal: CreateMemoryResourceNotification(LowMemoryResourceNotification) gives an event the memory
// manager sets when available physical memory runs low (and clears when it recovers) — the same moment macOS's memory-pressure
// warning marks. A thread-pool wait on it costs nothing until it fires; no polling. The event stays set for as long as memory
// is low, so after each signal the wait is re-armed only after Cooldown, and the app is told at most that often.

/// <summary>Raises <see cref="Low"/> (on a pool thread) when Windows says available memory is low, at most once per
/// <see cref="Cooldown"/>. Dispose to stop.</summary>
public sealed class MemoryPressure : IDisposable
{
    /// <summary>After a signal, how long before the next can come (memory stays low for a while; the relief isn't repeated).</summary>
    public static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(60);

    /// <summary>Memory is low. Raised on a pool thread.</summary>
    public event Action? Low;

    private readonly NotificationHandle _event;
    private readonly Lock _lock = new();
    private RegisteredWaitHandle? _wait;
    private Timer? _rearm;
    private bool _disposed;

    private MemoryPressure(SafeWaitHandle handle) => _event = new NotificationHandle(handle);

    /// <summary>The notification's handle as something the thread pool can wait on (disposing it closes the handle).</summary>
    private sealed class NotificationHandle : WaitHandle
    {
        public NotificationHandle(SafeWaitHandle handle) => SafeWaitHandle = handle;
    }

    /// <summary>Start listening; null when the signal isn't available (not Windows, or the call failed).</summary>
    public static MemoryPressure? Start()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var handle = CreateMemoryResourceNotification(LowMemoryResourceNotification);
            if (handle.IsInvalid)
            {
                handle.Dispose();
                return null;
            }
            var pressure = new MemoryPressure(handle);
            pressure.Arm();
            return pressure;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    private void Arm()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _wait?.Unregister(null);
            _wait = ThreadPool.RegisterWaitForSingleObject(_event, (_, timedOut) => Signalled(timedOut), null,
                Timeout.Infinite, executeOnlyOnce: true);
        }
    }

    private void Signalled(bool timedOut)
    {
        if (timedOut) return;
        lock (_lock)
        {
            if (_disposed) return;
            // The event stays set while memory is low: look again only after the cool-down.
            _rearm ??= new Timer(_ => Arm(), null, Timeout.Infinite, Timeout.Infinite);
            _rearm.Change(Cooldown, Timeout.InfiniteTimeSpan);
        }
        try
        {
            Low?.Invoke();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // A listener's failure must not end the watch.
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _wait?.Unregister(null);
            _wait = null;
            _rearm?.Dispose();
            _rearm = null;
        }
        _event.Dispose();
    }

    private const int LowMemoryResourceNotification = 0;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeWaitHandle CreateMemoryResourceNotification(int notificationType);
}
