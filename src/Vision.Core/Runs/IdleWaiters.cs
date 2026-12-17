namespace Vision.Core;

// MARK: - Waiting for a chat to be idle, without polling
//
// Work that must never run beside a chat's own turn (its naming request) waits until the chat's run ends. A wait sleeps until
// the host says a run ended (ResumeAll), the wait is cancelled, or a long safety timeout passes — never looking every fraction
// of a second (twenty busy chats would otherwise wake the UI thread dozens of times a second for hours). Its timeout goes with
// it when the wait ends another way. The same as Vision for macOS (AppHealth.swift, IdleWaiters).

/// <summary>Waits keyed by chat id, woken together when that chat's run ends. Safe to use from any thread.</summary>
public sealed class IdleWaiters
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Dictionary<Guid, TaskCompletionSource>> _waiters = new(StringComparer.Ordinal);
    private int _timers;

    public bool IsEmpty
    {
        get
        {
            lock (_lock) return _waiters.Count == 0;
        }
    }

    /// <summary>The chats something is waiting on.</summary>
    public IReadOnlyList<string> WaitingIds
    {
        get
        {
            lock (_lock) return [.. _waiters.Keys];
        }
    }

    /// <summary>How many waits are open (tests).</summary>
    public int Count
    {
        get
        {
            lock (_lock) return _waiters.Values.Sum(w => w.Count);
        }
    }

    /// <summary>How many timeouts are still armed (tests: a wait that ended takes its timeout with it).</summary>
    public int Timers => Volatile.Read(ref _timers);

    /// <summary>Wait until <see cref="ResumeAll"/> for <paramref name="id"/>, cancellation, or <paramref name="timeout"/>, whichever
    /// comes first. Never throws for cancellation: the caller looks at its token.</summary>
    public async Task WaitAsync(string id, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return;
        var token = Guid.NewGuid();
        var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            if (!_waiters.TryGetValue(id, out var list)) _waiters[id] = list = [];
            list[token] = waiter;
        }
        Interlocked.Increment(ref _timers);
        var timer = new CancellationTokenSource(timeout < TimeSpan.FromMilliseconds(10) ? TimeSpan.FromMilliseconds(10) : timeout);
        var timedOut = timer.Token.Register(() => Resume(id, token));
        var cancelled = cancellationToken.Register(() => Resume(id, token));
        try
        {
            await waiter.Task.ConfigureAwait(false);
        }
        finally
        {
            cancelled.Dispose();
            timedOut.Dispose();
            timer.Dispose();
            Interlocked.Decrement(ref _timers);
            Resume(id, token);
        }
    }

    /// <summary>Wake every wait for <paramref name="id"/>.</summary>
    public void ResumeAll(string id)
    {
        Dictionary<Guid, TaskCompletionSource>? list;
        lock (_lock)
        {
            if (!_waiters.Remove(id, out list)) return;
        }
        foreach (var waiter in list.Values) waiter.TrySetResult();
    }

    private void Resume(string id, Guid token)
    {
        TaskCompletionSource? waiter = null;
        lock (_lock)
        {
            if (_waiters.TryGetValue(id, out var list) && list.Remove(token, out waiter) && list.Count == 0) _waiters.Remove(id);
        }
        waiter?.TrySetResult();
    }
}
