namespace Vision.Core;

// MARK: - Streamed events, batched
//
// Vision for macOS 0.22 (EventCoalescer.swift). The engine calls back from its own thread for every chunk the model sends,
// easily a hundred times a second. Handing each chunk to the UI thread as an operation of its own re-ran the transcript once
// per token (a whole-reply string copy, the Markdown throttle, the follow logic). A coalescer keeps one ordered buffer
// instead: Push adds an event (gluing a chunk onto the one before it when the two are the same kind) and says whether, and
// after how long, the caller should schedule a delivery; Drain hands over everything pending. At most one delivery is
// scheduled at a time, and two deliveries of streamed chunks are at least the interval apart. Anything that isn't a streamed
// chunk (a tool starting, the run finishing) is delivered without waiting, in order with what is pending.

/// <summary>Batches a fast stream of events into a few deliveries a second, in order. Thread-safe: pushed from the engine's
/// thread, drained on the UI thread.</summary>
public sealed class EventCoalescer<T>
{
    private readonly object _lock = new();
    private readonly List<T> _pending = [];
    private readonly Func<T, bool> _isStreamed;
    private readonly Func<T, T, T?> _merge;
    private readonly Func<DateTimeOffset> _now;
    private bool _scheduled;
    private DateTimeOffset _lastDrain = DateTimeOffset.MinValue;

    /// <param name="interval">The shortest time between two deliveries of streamed chunks.</param>
    /// <param name="isStreamed">Whether an event is a streamed chunk (worth batching).</param>
    /// <param name="merge">Two adjacent events as one, or null when they must stay apart.</param>
    /// <param name="now">The clock (tests pass their own).</param>
    public EventCoalescer(TimeSpan interval, Func<T, bool> isStreamed, Func<T, T, T?> merge, Func<DateTimeOffset>? now = null)
    {
        Interval = interval < TimeSpan.Zero ? TimeSpan.Zero : interval;
        _isStreamed = isStreamed;
        _merge = merge;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>The shortest time between two deliveries of streamed chunks.</summary>
    public TimeSpan Interval { get; }

    /// <summary>Add an event. Returns how long to wait before calling <see cref="Drain"/>, or null when a delivery is already
    /// scheduled (the event goes out with it).</summary>
    public TimeSpan? Push(T e)
    {
        lock (_lock)
        {
            if (_pending.Count > 0 && _merge(_pending[^1], e) is { } merged) _pending[^1] = merged;
            else _pending.Add(e);
            if (_scheduled) return null;
            _scheduled = true;
            if (!_isStreamed(e)) return TimeSpan.Zero;
            var since = _lastDrain == DateTimeOffset.MinValue ? TimeSpan.MaxValue : _now() - _lastDrain;
            return since >= Interval ? TimeSpan.Zero : Interval - since;
        }
    }

    /// <summary>Everything pending, oldest first. The next <see cref="Push"/> schedules a delivery again.</summary>
    public IReadOnlyList<T> Drain()
    {
        lock (_lock)
        {
            var drained = _pending.ToArray();
            _pending.Clear();
            _scheduled = false;
            _lastDrain = _now();
            return drained;
        }
    }

    /// <summary>Nothing is waiting to be delivered.</summary>
    public bool IsEmpty
    {
        get
        {
            lock (_lock) return _pending.Count == 0;
        }
    }
}

/// <summary>How an engine run's events are batched on their way to the UI.</summary>
public static class EngineEventCoalescing
{
    /// <summary>How often a streaming reply reaches the screen: about 30 times a second, smooth to the eye and a fraction of
    /// the token rate.</summary>
    public static readonly TimeSpan StreamInterval = TimeSpan.FromSeconds(1.0 / 30);

    /// <summary>A piece of a reply still streaming in: the events worth batching.</summary>
    public static bool IsStreamedChunk(EngineEvent e) => e is EngineEvent.TextDelta or EngineEvent.ReasoningDelta;

    /// <summary>Two adjacent chunks of the same kind as one; null for anything else (which keeps its place in the order).</summary>
    public static EngineEvent? Merged(EngineEvent earlier, EngineEvent later) => (earlier, later) switch
    {
        (EngineEvent.TextDelta a, EngineEvent.TextDelta b) => new EngineEvent.TextDelta(a.Text + b.Text),
        (EngineEvent.ReasoningDelta a, EngineEvent.ReasoningDelta b) => new EngineEvent.ReasoningDelta(a.Text + b.Text),
        _ => null,
    };

    /// <summary>A coalescer for one engine run's events.</summary>
    public static EventCoalescer<EngineEvent> Create(TimeSpan? interval = null, Func<DateTimeOffset>? now = null) =>
        new(interval ?? StreamInterval, IsStreamedChunk, Merged, now);
}
