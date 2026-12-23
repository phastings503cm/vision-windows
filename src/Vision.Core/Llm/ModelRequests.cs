using System.Security.Cryptography;
using System.Text;

namespace Vision.Core;

// MARK: - Model requests in flight, shared by every chat
//
// Ten or twenty chats, each with subagents, send their model requests through a few shared HTTP handlers. Three things
// here are shared between them on purpose:
//
//   - ModelRequests: every model request in flight, so the app can drop them all at once after a long sleep (a socket
//     the server gave up on long ago otherwise waits out the whole idle timer before anything retries).
//   - ModelRequestGate: a per-host queue for servers that run only a few requests at a time (Ollama, llama.cpp), so the
//     waiting happens in the app, where Stop ends it and no network timer counts it.
//   - RouteCooldown: when one chat hears "slow down" (a 429 with Retry-After, a used-up quota), every chat on the same
//     route waits too, instead of each finding the limit on its own.

public static class ModelRequests
{
    private static readonly Lock Gate = new();
    private static readonly HashSet<InFlight> Running = [];

    /// <summary>The reason a request cut after a long sleep gives (a connection error, retried at once).</summary>
    public const string WakeReason = "the PC woke from sleep; reconnecting";

    /// <summary>How long, at most, each request waits before it is cut by <see cref="CancelAllInFlight"/>.</summary>
    public static readonly TimeSpan DefaultJitter = TimeSpan.FromSeconds(3);

    /// <summary>One request that is on the network now: its own token (linked to the caller's), and whether it was cut
    /// because the PC woke from a long sleep rather than by the chat's Stop.</summary>
    internal sealed class InFlight : IDisposable
    {
        private readonly CancellationTokenSource _cts;
        private int _cut;
        private int _disposed;

        internal InFlight(CancellationToken outer) => _cts = CancellationTokenSource.CreateLinkedTokenSource(outer);

        /// <summary>The token the request runs on: the caller's Stop, or a cut after sleep.</summary>
        public CancellationToken Token => _cts.Token;

        /// <summary>The request was cut by <see cref="CancelAllInFlight"/>.</summary>
        public bool CutForWake => Volatile.Read(ref _cut) == 1;

        internal void Cut(TimeSpan delay)
        {
            if (delay <= TimeSpan.Zero)
            {
                Fire();
                return;
            }
            _ = Task.Delay(delay).ContinueWith(_ => Fire(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }

        private void Fire()
        {
            if (Volatile.Read(ref _disposed) == 1) return;
            Volatile.Write(ref _cut, 1);
            try
            {
                _cts.Cancel();
            }
            catch (Exception)
            {
                // Disposed meanwhile (the request ended by itself), or a callback of the HTTP stack threw: either way it is over.
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            lock (Gate) Running.Remove(this);
            _cts.Dispose();
        }
    }

    /// <summary>Start tracking a request that is about to go out. Dispose it when the request is over.</summary>
    internal static InFlight Track(CancellationToken outer)
    {
        var request = new InFlight(outer);
        lock (Gate) Running.Add(request);
        return request;
    }

    /// <summary>How many model requests are on the network now (tests, diagnostics).</summary>
    public static int InFlightCount
    {
        get
        {
            lock (Gate) return Running.Count;
        }
    }

    /// <summary>Cut every model request on the network now. Each is cut after its own random delay up to
    /// <paramref name="maxJitter"/> (3 s by default), so twenty chats don't all reconnect in the same instant. Meant for after
    /// the PC wakes from a long sleep: a stream whose server gave up during the sleep never gets a reset and would otherwise
    /// wait out the idle timer. The clients turn the cut into a retryable connection error, so each chat simply retries.
    /// Requests that are only waiting for a model slot (<see cref="ModelRequestGate"/>) aren't touched: nothing was sent yet.
    /// Returns how many were cut.</summary>
    public static int CancelAllInFlight(TimeSpan? maxJitter = null)
    {
        InFlight[] all;
        lock (Gate) all = [.. Running];
        var jitter = maxJitter ?? DefaultJitter;
        foreach (var request in all)
            request.Cut(jitter > TimeSpan.Zero ? jitter * Random.Shared.NextDouble() : TimeSpan.Zero);
        return all.Length;
    }
}

// MARK: - A queue per model server

/// <summary>A cancellable queue per host, for servers that can only run a few requests at a time: first come, first served,
/// with subagents' requests (<see cref="IsSubagent"/>) behind the others (but never for ever, see
/// <see cref="MostAheadOfASubagent"/>).
///
/// A route with <see cref="ProviderProfile.MaxParallelRequests"/> set takes a slot here before its request goes out, and
/// gives it back when the reply ends (or fails, or is stopped). A route without it (the default — hosted services, and
/// vLLM/SGLang, which batch) never waits. Waiting here costs nothing on the network: no timer is running, so a long queue
/// can't time out and turn into retries or failovers, and Stop ends the wait at once.</summary>
public sealed class ModelRequestGate
{
    public static ModelRequestGate Shared { get; } = new();

    private sealed class Waiter(WaitReporter? reporter, bool isSubagent = false)
    {
        public WaitReporter? Reporter { get; } = reporter;
        /// <summary>A subagent's request: it waits behind the others (see <see cref="IsSubagent"/>).</summary>
        public bool IsSubagent { get; } = isSubagent;
        public TaskCompletionSource Admitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public LinkedListNode<Waiter>? Node { get; set; }
    }

    private sealed class Lane
    {
        public int Limit;
        public int Running;
        public readonly LinkedList<Waiter> Queue = new();
        /// <summary>How many got a slot since a subagent's request, waiting all the while, last did.</summary>
        public int Ahead;

        /// <summary>Whose turn it is: the first in line, or the first subagent's once enough others have gone ahead of it.</summary>
        public Waiter? Next()
        {
            if (Queue.First is not { } first) return null;
            var subagent = first.Value.IsSubagent ? null : FirstSubagent();
            if (subagent is null)
            {
                Ahead = 0;
                Queue.RemoveFirst();
                return first.Value;
            }
            if (Ahead >= MostAheadOfASubagent)
            {
                Ahead = 0;
                Queue.Remove(subagent);
                return subagent.Value;
            }
            Ahead++;
            Queue.RemoveFirst();
            return first.Value;
        }

        public LinkedListNode<Waiter>? FirstSubagent()
        {
            for (var node = Queue.First; node is not null; node = node.Next)
            {
                if (node.Value.IsSubagent) return node;
            }
            return null;
        }
    }

    private static readonly AsyncLocal<bool> SubagentFlow = new();

    /// <summary>Whether the requests made from here on in this async flow are a subagent's. They queue behind every request that
    /// isn't, so on a server with few slots the chat the user is talking to is answered before its subagents. Set around a
    /// subagent's whole run (an async method's change ends with it); the client's own requests inherit it.</summary>
    public static bool IsSubagent
    {
        get => SubagentFlow.Value;
        set => SubagentFlow.Value = value;
    }

    /// <summary>How many requests in a row may go ahead of a waiting subagent's. With one chat it never comes to that: between
    /// two of its requests the slot is free for its subagents. Several chats that keep a server busy could hold a subagent off
    /// for ever, though, and with it the chat that waits for its report.</summary>
    public const int MostAheadOfASubagent = 4;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Lane> _lanes = new(StringComparer.Ordinal);
    /// <summary>Orders position announcements (see <see cref="WaitReporter"/>).</summary>
    private ulong _nextStamp;

    /// <summary>The queue a route's requests share: its server (host and port), whatever the model or key.</summary>
    public static string Key(ProviderProfile profile)
    {
        var text = profile.BaseUrl.Trim();
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Host.Length == 0) return profile.BaseUrl.ToLowerInvariant();
        var port = uri.Port > 0 ? uri.Port : string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) ? 80 : 443;
        return $"{uri.Host.ToLowerInvariant()}:{port}";
    }

    /// <summary>A slot for one of <paramref name="profile"/>'s requests (no wait when it sets no limit).</summary>
    public Task<Slot> AcquireAsync(ProviderProfile profile, Action<int?>? observer = null, CancellationToken cancellationToken = default) =>
        AcquireAsync(Key(profile), profile.MaxParallelRequests, observer, cancellationToken);

    /// <summary>A slot on <paramref name="key"/>'s queue, which lets <paramref name="limit"/> requests run at once; null or 0
    /// = no limit, no wait. <paramref name="observer"/> hears the number of requests ahead while it waits (0 = next), then
    /// null once the wait is over — only if it ever heard a position. Throws <see cref="OperationCanceledException"/> when
    /// cancelled while it waits; the requests behind it move up.</summary>
    public async Task<Slot> AcquireAsync(string key, int? limit, Action<int?>? observer = null, CancellationToken cancellationToken = default)
    {
        if (limit is not > 0) return Slot.None;
        cancellationToken.ThrowIfCancellationRequested();
        var reporter = observer is null ? null : new WaitReporter(observer);
        var isSubagent = IsSubagent;
        try
        {
            Waiter waiter;
            int ahead;
            ulong stamp;
            bool last;
            lock (_lock)
            {
                if (!_lanes.TryGetValue(key, out var lane)) _lanes[key] = lane = new Lane();
                lane.Limit = limit.Value;
                if (lane.Running < lane.Limit && lane.Queue.Count == 0)
                {
                    lane.Running++;
                    return new Slot(this, key);
                }
                waiter = new Waiter(reporter, isSubagent);
                // A subagent's request goes to the end; any other one before the first subagent's.
                var before = isSubagent ? null : lane.FirstSubagent();
                waiter.Node = before is null ? lane.Queue.AddLast(waiter) : lane.Queue.AddBefore(before, waiter);
                ahead = 0;
                for (var node = lane.Queue.First; node is not null && node != waiter.Node; node = node.Next) ahead++;
                last = waiter.Node == lane.Queue.Last;
                stamp = ++_nextStamp;
            }
            reporter?.Report(ahead, stamp);
            // The ones it went ahead of moved back.
            if (!last) AnnouncePositions(key);
            // A cancel that lands before this registers runs at once and finds the waiter in the queue.
            using (cancellationToken.Register(() => Withdraw(key, waiter, cancellationToken)))
                await waiter.Admitted.Task.ConfigureAwait(false);
            return new Slot(this, key);
        }
        finally
        {
            // However the wait ends, the chat hears it is over (when it heard it was waiting).
            reporter?.Finish();
        }
    }

    /// <summary>How many requests hold a slot on <paramref name="key"/>, and how many wait (tests, diagnostics).</summary>
    public (int Running, int Waiting) Load(string key)
    {
        lock (_lock) return _lanes.TryGetValue(key, out var lane) ? (lane.Running, lane.Queue.Count) : (0, 0);
    }

    /// <summary>A stopped waiter leaves the queue at once; the ones behind it move up.</summary>
    private void Withdraw(string key, Waiter waiter, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (!_lanes.TryGetValue(key, out var lane) || waiter.Node?.List is null) return;
            lane.Queue.Remove(waiter.Node);
            if (lane.Running == 0 && lane.Queue.Count == 0) _lanes.Remove(key);
        }
        waiter.Admitted.TrySetCanceled(cancellationToken);
        AnnouncePositions(key);
    }

    private void Release(string key)
    {
        var admitted = new List<Waiter>();
        lock (_lock)
        {
            if (!_lanes.TryGetValue(key, out var lane)) return;
            lane.Running = Math.Max(0, lane.Running - 1);
            while (lane.Running < lane.Limit && lane.Next() is { } next)
            {
                lane.Running++;
                admitted.Add(next);
            }
            if (lane.Running == 0 && lane.Queue.Count == 0) _lanes.Remove(key);
        }
        foreach (var waiter in admitted) waiter.Admitted.TrySetResult();
        if (admitted.Count > 0) AnnouncePositions(key);
    }

    /// <summary>Tell everyone still waiting on <paramref name="key"/> where they stand now.</summary>
    private void AnnouncePositions(string key)
    {
        List<WaitReporter?> waiting;
        ulong stamp;
        lock (_lock)
        {
            stamp = ++_nextStamp;
            waiting = _lanes.TryGetValue(key, out var lane) ? lane.Queue.Select(w => w.Reporter).ToList() : [];
        }
        for (var ahead = 0; ahead < waiting.Count; ahead++) waiting[ahead]?.Report(ahead, stamp);
    }

    /// <summary>A held slot. Disposing it gives it back (once; later calls do nothing).</summary>
    public sealed class Slot : IDisposable
    {
        /// <summary>The slot of a route without a limit: nothing to give back.</summary>
        internal static readonly Slot None = new(null, "");

        private ModelRequestGate? _gate;
        private readonly string _key;

        internal Slot(ModelRequestGate? gate, string key)
        {
            _gate = gate;
            _key = key;
        }

        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release(_key);
    }

    /// <summary>One waiter's place in line, told to its observer in order. Positions are announced by whichever chat gave a
    /// slot back, outside the gate's lock, so an older position can arrive after a newer one — or after the waiter already
    /// has its slot, which would leave "waiting for a slot" on screen for the whole reply. Each position carries a stamp
    /// taken under the gate's lock; older ones, and any after <see cref="Finish"/>, are dropped.</summary>
    internal sealed class WaitReporter(Action<int?> observer)
    {
        private readonly Lock _lock = new();
        private ulong _lastStamp;
        private bool _reported;
        private bool _finished;

        public void Report(int ahead, ulong stamp)
        {
            lock (_lock)
            {
                if (_finished || stamp <= _lastStamp) return;
                _lastStamp = stamp;
                _reported = true;
                Tell(ahead);
            }
        }

        /// <summary>The wait is over (a slot, or Stop): null, once, if a position was ever told.</summary>
        public void Finish()
        {
            lock (_lock)
            {
                if (_finished) return;
                _finished = true;
                if (_reported) Tell(null);
            }
        }

        private void Tell(int? ahead)
        {
            try
            {
                observer(ahead);
            }
            catch (Exception)
            {
                // The status line is a courtesy; the request matters more.
            }
        }
    }
}

// MARK: - Cooling down a route together

/// <summary>A per-route "don't send before" time, shared by every chat. Set when a server says to slow down (a 429 or 503
/// with Retry-After, a used-up quota, a plain 429 for a few seconds); checked before each request goes out, which then
/// fails at once with the time left instead of adding another refused request.</summary>
public sealed class RouteCooldown
{
    public static RouteCooldown Shared { get; } = new();

    /// <summary>Until when a route rests, and the refusal that started it (repeated to the chats that wait on it).</summary>
    public sealed record Hold(DateTimeOffset Until, int Status, string Body);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Hold> _holds = new(StringComparer.Ordinal);
    /// <summary>Told the key of every route that starts to rest (see <see cref="Observe"/>); one that answers false is dropped.</summary>
    private readonly List<Func<string, bool>> _observers = [];

    /// <summary>Have <paramref name="handler"/> told the key of every route that starts to rest, or rests longer than it was
    /// going to: on the thread that heard the server say so, and never with the lock held (it may ask <see cref="Active"/>).
    /// The fleet uses it to give such a server fewer subagents (see <see cref="AgentFleet"/>). A handler that answers false is
    /// not told again (its listener is gone).</summary>
    public void Observe(Func<string, bool> handler)
    {
        lock (_lock) _observers.Add(handler);
    }

    /// <summary>The route a cool-down covers: the server and the key used on it (a rate limit belongs to the key) — never
    /// the key itself, only a short fingerprint of it.</summary>
    public static string Key(ProviderProfile profile)
    {
        var address = profile.BaseUrl.Trim().ToLowerInvariant().TrimEnd('/');
        var key = profile.ApiKey ?? "";
        if (key.Length == 0) return address;
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16];
        return $"{address}|{fingerprint}";
    }

    /// <summary>Rest <paramref name="key"/> for <paramref name="wait"/> from now — unless it already rests longer.</summary>
    public void HoldFor(string key, TimeSpan wait, int status, string body, DateTimeOffset? now = null)
    {
        if (wait <= TimeSpan.Zero) return;
        var at = now ?? DateTimeOffset.UtcNow;
        var until = at + wait;
        List<Func<string, bool>> tell;
        lock (_lock)
        {
            // Expired holds go as new ones come, so the table stays the size of the routes in trouble.
            foreach (var expired in _holds.Where(h => h.Value.Until <= at).Select(h => h.Key).ToList()) _holds.Remove(expired);
            if (_holds.TryGetValue(key, out var current) && current.Until >= until) return;
            _holds[key] = new Hold(until, status, body);
            tell = [.. _observers];
        }
        foreach (var handler in tell)
        {
            bool alive;
            try
            {
                alive = handler(key);
            }
            catch (Exception)
            {
                alive = true; // a listener's problem is not the cool-down's
            }
            if (!alive)
            {
                lock (_lock) _observers.Remove(handler);
            }
        }
    }

    /// <summary>The hold on <paramref name="key"/> now, if it still runs.</summary>
    public Hold? Active(string key, DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        lock (_lock)
        {
            if (!_holds.TryGetValue(key, out var hold)) return null;
            if (hold.Until > at) return hold;
            _holds.Remove(key);
            return null;
        }
    }

    /// <summary>Forget every hold (tests).</summary>
    public void Reset()
    {
        lock (_lock) _holds.Clear();
    }

    /// <summary>The refusal a request meets when its route still rests: thrown at once, without sending.</summary>
    public static LlmException Refusal(Hold hold, DateTimeOffset? now = null)
    {
        var left = hold.Until - (now ?? DateTimeOffset.UtcNow);
        return LlmException.Throttled(hold.Status, left > TimeSpan.Zero ? left : TimeSpan.Zero, hold.Body);
    }
}

// MARK: - Watching a stream go quiet

/// <summary>When the last byte of a streamed reply arrived, by the wall clock (which keeps counting while the PC sleeps:
/// a stream that was silent through a long sleep is very likely dead — the .NET timers stop counting during sleep).
///
/// Disarmed until the reply has started (<see cref="Arm"/>): a server prefilling a long prompt legitimately sends nothing
/// for minutes, and the long per-line idle timer covers that part. Once output is flowing, a reply that stops for the limit
/// is given up on and retried.</summary>
internal sealed class StreamIdleWatch(TimeSpan limit, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private DateTimeOffset? _last;
    private bool _fired;

    public TimeSpan Limit => limit;

    /// <summary>Output has started: from now on, silence counts.</summary>
    public void Arm()
    {
        lock (_lock) _last ??= _clock.GetUtcNow();
    }

    /// <summary>Bytes arrived.</summary>
    public void Touch()
    {
        lock (_lock)
        {
            if (_last is not null) _last = _clock.GetUtcNow();
        }
    }

    /// <summary>Whether the watchdog gave up on the stream.</summary>
    public bool DidFire
    {
        get
        {
            lock (_lock) return _fired;
        }
    }

    /// <summary>Time left before the stream counts as dead; null while disarmed. Marks it fired once it runs out.</summary>
    public TimeSpan? Remaining()
    {
        lock (_lock)
        {
            if (_last is not { } last) return null;
            var left = limit - (_clock.GetUtcNow() - last);
            if (left <= TimeSpan.Zero) _fired = true;
            return left;
        }
    }

    /// <summary>Calls <paramref name="onIdle"/> once the armed stream has been silent for the limit, then stops. Stop it
    /// (<paramref name="stop"/>) when the stream ends. It looks at least every few seconds, so a stream that went silent
    /// across a sleep is caught soon after wake rather than when a sleep-paused timer would fire; disarmed, it looks often
    /// enough that arming is noticed within a quarter of the limit.</summary>
    public async Task WatchAsync(Action onIdle, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var left = Remaining();
                if (left is { } due && due <= TimeSpan.Zero)
                {
                    onIdle();
                    return;
                }
                var wait = left is { } l
                    ? Clamp(l, TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(5))
                    : Clamp(limit / 4, TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(1));
                await Task.Delay(wait, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The stream ended.
        }
    }

    internal static TimeSpan Clamp(TimeSpan value, TimeSpan min, TimeSpan max) => value < min ? min : value > max ? max : value;
}

/// <summary>How long a silence is allowed on a stream whose first part (the prefill) may be long: <c>prefill</c> until the
/// reply starts, then the shorter mid-reply limit (<see cref="Started"/>). Wall-clock time, like
/// <see cref="StreamIdleWatch"/>. Used by the Bedrock and Anthropic clients, whose frames arrive one by one.</summary>
internal sealed class IdleClock(TimeSpan prefill, TimeSpan poll, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private readonly TimeSpan _poll = StreamIdleWatch.Clamp(poll, TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(5));
    private DateTimeOffset _last = (clock ?? TimeProvider.System).GetUtcNow();
    private TimeSpan _limit = prefill;
    private bool _replying;
    private (TimeSpan Limit, bool Replying)? _fired;

    /// <summary>When the watchdog gave up: the limit that ran out, and whether the reply had started. Null while it hasn't.</summary>
    public (TimeSpan Limit, bool Replying)? Fired
    {
        get
        {
            lock (_lock) return _fired;
        }
    }

    /// <summary>Bytes arrived.</summary>
    public void Touch()
    {
        lock (_lock) _last = _clock.GetUtcNow();
    }

    /// <summary>Output has started: the (shorter) limit for a reply in progress applies from now on.</summary>
    public void Started(TimeSpan streaming)
    {
        lock (_lock)
        {
            _replying = true;
            if (streaming < _limit) _limit = streaming;
        }
    }

    /// <summary>Calls <paramref name="onIdle"/> once nothing has arrived within the limit in force, then stops.</summary>
    public async Task WatchAsync(Action onIdle, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                TimeSpan left;
                lock (_lock)
                {
                    left = _limit - (_clock.GetUtcNow() - _last);
                    if (left <= TimeSpan.Zero) _fired = (_limit, _replying);
                }
                if (left <= TimeSpan.Zero)
                {
                    onIdle();
                    return;
                }
                // Sleep until the deadline (at most the poll), then look again: bytes in the meantime moved it.
                await Task.Delay(left < _poll ? (left < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : left) : _poll, stop)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The stream ended.
        }
    }
}

/// <summary>How long a started reply may go quiet on each server (or model): the base limit, doubled each time the watchdog
/// cuts a reply there. Some servers (Ollama, LM Studio) send nothing while the model writes a tool call and send the call only
/// once it is complete, so a big file write is minutes of silence in the middle of a reply. Cut at the same limit every time,
/// its retry would be cut too, for ever; lengthened, a later try gets through. Never longer than the cap. Kept for the app's
/// run: a server that pauses like this keeps doing it.</summary>
internal sealed class StreamIdleLimits(TimeSpan cap)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, TimeSpan> _limits = new(StringComparer.Ordinal);

    /// <summary>The limit for a reply on <paramref name="key"/>'s server now.</summary>
    public TimeSpan Limit(string key, TimeSpan @base)
    {
        lock (_lock)
        {
            var learned = _limits.TryGetValue(key, out var known) ? known : @base;
            var limit = learned > @base ? learned : @base;
            return limit < cap ? limit : cap;
        }
    }

    /// <summary>The watchdog cut a reply on <paramref name="key"/>'s server after <paramref name="after"/> of silence: allow
    /// twice that next time.</summary>
    public void Lengthen(string key, TimeSpan after)
    {
        var doubled = after > TimeSpan.MaxValue / 2 ? TimeSpan.MaxValue : after * 2;
        lock (_lock)
        {
            var learned = _limits.TryGetValue(key, out var known) ? known : TimeSpan.Zero;
            var longer = doubled > learned ? doubled : learned;
            _limits[key] = longer < cap ? longer : cap;
        }
    }

    /// <summary>Forget what was learned (tests).</summary>
    public void Reset()
    {
        lock (_lock) _limits.Clear();
    }
}

/// <summary>A read-through stream that says when bytes arrive (for the idle watchdogs): any read that returns data counts,
/// so a keep-alive or a long line arriving slowly keeps the stream alive.</summary>
internal sealed class TouchingStream(Stream inner, Action onBytes) : Stream
{
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) => Touched(inner.Read(buffer, offset, count));

    public override int Read(Span<byte> buffer) => Touched(inner.Read(buffer));

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        Touched(await inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        Touched(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

    private int Touched(int read)
    {
        if (read > 0) onBytes();
        return read;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }
}
