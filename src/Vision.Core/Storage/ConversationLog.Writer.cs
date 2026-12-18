using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Vision.Core;

// MARK: - Writing the log: gathered, off the caller's thread, one pending write per chat
//
// A chat is marked due when it changes and written WriteDelay (0.75 s) after its first change; changes made meanwhile ride
// along. Turning the rows into JSON and writing the file happen on the log's own writer (a serial queue on the thread pool),
// never on the thread that changed the chat: a long chat is megabytes of tool output, and encoding it on the UI thread every
// time a streaming turn recorded a row stalled the window. Each chat has one slot: a save replaces the snapshot waiting
// there and queues a write only when the slot was empty, so a chat never has more than one write queued and a snapshot that
// a newer one replaced is never encoded. Long output goes to write-once blobs and older rows to sealed runs (ChatBlobs), so
// a write costs about the same however long the chat has grown. (The same design as Vision for macOS 0.22/0.23.)

public sealed partial class ConversationLog
{
    /// <summary>How long a burst of changes is gathered before the chat is written.</summary>
    public TimeSpan WriteDelay { get; set; } = TimeSpan.FromMilliseconds(750);

    /// <summary>While a chat's turn runs (<see cref="BeginTurn"/>), its changes wait longer the bigger its file is (2 s per MB),
    /// up to this. The turn's end writes them at once (<see cref="EndTurn"/>), as do switching chats and quitting.</summary>
    public TimeSpan RunningDelayCap { get; set; } = TimeSpan.FromSeconds(8);

    /// <summary>Rows per sealed run, and how many of the newest rows always stay in the file itself: those are the ones that
    /// still change (a tool row getting its output, an answer its footer), and a run, once written, never does.</summary>
    internal const int SealRunRows = 256, SealKeepRows = 64;

    /// <summary>How many whole runs of a chat with <paramref name="count"/> rows are sealed.</summary>
    internal static int SealableRuns(int count) => Math.Max(0, count - SealKeepRows) / SealRunRows;

    /// <summary>A chat couldn't be written to disk (a full disk, a folder that lost its permissions, a file another program
    /// holds), with the reason — at most once every <see cref="WriteFailureQuietPeriod"/>, since every later write usually fails
    /// the same way (the chat is tried again a little later on its own). Raised on a thread-pool thread, never the writer's own:
    /// a handler marshals to the UI thread itself (BeginInvoke), and can't hold the writer up.</summary>
    public event Action<string>? WriteFailed;

    /// <summary>A chat was written again after a write failed: the disk has room again (or the file came free), so the next
    /// failure is said at once and a banner about the last one can come down. Raised on a thread-pool thread, like
    /// <see cref="WriteFailed"/>.</summary>
    public event Action? WriteRecovered;

    /// <summary>A write failed and none has landed since (guarded by <see cref="_state"/>).</summary>
    private bool _writeFailing;

    /// <summary>How long after a reported write failure the next one goes unsaid (Vision for macOS: two minutes).</summary>
    public static readonly TimeSpan WriteFailureQuietPeriod = TimeSpan.FromSeconds(120);

    /// <summary>When a write failure was last reported (<see cref="Now"/>'s clock).</summary>
    private long? _lastWriteFailureAt;

    /// <summary>Bytes the log has written to disk since it was opened: chat files, blobs and sidecars. Read by the soak test.</summary>
    public long BytesWritten => _slots.BytesWritten;

    /// <summary>How many chat files were encoded and written (test hook).</summary>
    internal int EncodeCount => _slots.EncodeCount;

    /// <summary>Bytes of tool output run through SHA-256 so far (test hook).</summary>
    internal long HashedBytes => _slots.HashedBytes;

    /// <summary>Chats with changes not yet written, and when each is due (milliseconds on <see cref="Now"/>'s clock).</summary>
    private readonly Dictionary<string, long> _due = new(StringComparer.Ordinal);
    /// <summary>When the pending flush fires.</summary>
    private long? _timerAt;
    private Timer? _timer;
    /// <summary>Chats with a turn running now (<see cref="BeginTurn"/> / <see cref="EndTurn"/>).</summary>
    private readonly HashSet<string> _running = new(StringComparer.Ordinal);
    /// <summary>How big each chat's file was when last written.</summary>
    private readonly Dictionary<string, long> _lastWrittenBytes = new(StringComparer.Ordinal);
    /// <summary>Chats whose next write also clears out blobs their rows no longer name (after a resync).</summary>
    private readonly HashSet<string> _sweepNext = new(StringComparer.Ordinal);
    /// <summary>Chats whose file was there but unreadable: set aside before the next write, never written over.</summary>
    private readonly HashSet<string> _setAsideNext = new(StringComparer.Ordinal);
    /// <summary>File writes happen here, in order, off the caller's thread.</summary>
    private readonly SerialQueue _io = new();
    private readonly WriteSlots _slots = new();
    /// <summary>Timelines handed to the writer and not on disk yet, by chat: reading a chat back takes these instead of waiting
    /// for the writer, so opening one chat never waits on other chats' writes.</summary>
    private readonly Dictionary<string, (LogItemRow[] Items, long Generation)> _unwritten = new(StringComparer.Ordinal);
    private long _writeGeneration;

    /// <summary>A failed write is tried again this long after it failed (a scanner letting go of a file, space freed).</summary>
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromSeconds(30);

    private static long Now => Environment.TickCount64;

    /// <summary>Write one chat's pending changes now (the user moved to another chat).</summary>
    public void Flush(string id)
    {
        lock (_state)
        {
            if (_due.Remove(id)) Write(id);
        }
    }

    /// <summary>Write every pending change. <paramref name="wait"/> blocks until the bytes are on disk (quitting, a backup,
    /// tests). Each chat has at most one write queued, so the wait is bounded by one write per chat with changes, never by a
    /// backlog.</summary>
    public void Flush(bool wait = false)
    {
        lock (_state)
        {
            var ids = _due.Keys.ToList();
            _due.Clear();
            _timerAt = null;
            _timer?.Change(Timeout.Infinite, Timeout.Infinite);
            foreach (var id in ids) Write(id);
        }
        if (wait) _io.Sync();
    }

    /// <summary>Wait for the writes already queued, without writing what is still being gathered.</summary>
    public void WaitForQueuedWrites() => _io.Sync();

    /// <summary>A turn started in this chat: while it runs, its changes are gathered for longer when its file is big.</summary>
    public void BeginTurn(string id)
    {
        lock (_state)
        {
            if (_rows.ContainsKey(id)) _running.Add(id);
        }
    }

    /// <summary>The turn ended: what it did is written now, not after the delay.</summary>
    public void EndTurn(string id)
    {
        lock (_state)
        {
            _running.Remove(id);
            Flush(id);
        }
    }

    /// <summary>The chat's timeline if it can be had without reading its file (loaded, or still on its way to the disk).</summary>
    public IReadOnlyList<LogItemRow>? ItemsInMemory(string id)
    {
        lock (_state)
        {
            if (_items.TryGetValue(id, out var loaded)) return loaded;
            return _unwritten.TryGetValue(id, out var pending) ? pending.Items : null;
        }
    }

    /// <summary>Write this chat's pending changes now and drop its timeline from memory; <see cref="LoadItems"/> reads it back
    /// from disk on demand.</summary>
    public void Release(string id)
    {
        lock (_state)
        {
            if (_due.Remove(id)) Write(id);
            _items.Remove(id);
            // The writer's cache of blob names holds the same strings: let go of them too, after any write queued above.
            _io.Post(() => _slots.ForgetRefs(id));
        }
    }

    /// <summary>Hold the writer until the returned action is called: what is saved meanwhile waits in the slots (test hook).</summary>
    internal Action HoldWrites()
    {
        var gate = new ManualResetEventSlim(false);
        _io.Post(() => gate.Wait());
        return gate.Set;
    }

    /// <summary>How long a chat's changes are gathered. While its turn runs, a chat with a big file waits longer, so a long chat
    /// isn't re-encoded every second for the whole of a multi-hour run; the turn's end writes it at once.</summary>
    private TimeSpan Delay(string id)
    {
        var baseDelay = WriteDelay < TimeSpan.Zero ? TimeSpan.Zero : WriteDelay;
        if (baseDelay == TimeSpan.Zero || !_running.Contains(id)) return baseDelay;
        var megabytes = _lastWrittenBytes.GetValueOrDefault(id) / 1_000_000.0;
        var grown = TimeSpan.FromSeconds(megabytes * 2);
        var capped = grown < RunningDelayCap ? grown : RunningDelayCap;
        return capped > baseDelay ? capped : baseDelay;
    }

    /// <summary>Have the earliest due chat written when it is due. Call with <see cref="_state"/> held.</summary>
    private void ScheduleFlush()
    {
        if (_due.Count == 0) return;
        var next = _due.Values.Min();
        if (_timerAt is { } at && at <= next) return;
        _timerAt = next;
        _timer ??= new Timer(_ => FlushDue());
        _timer.Change(Math.Max(0, next - Now), Timeout.Infinite);
    }

    private void FlushDue()
    {
        lock (_state)
        {
            _timerAt = null;
            var now = Now + 10;
            foreach (var (id, at) in _due.ToList())
            {
                if (at > now) continue;
                _due.Remove(id);
                Write(id);
            }
            ScheduleFlush();
        }
    }

    /// <summary>Hand one chat's newest state to the writer. The rows are a snapshot (an array of immutable rows, so taking it is
    /// cheap); turning them into JSON happens on the writer with the write itself. Call with <see cref="_state"/> held.</summary>
    private void Write(string id)
    {
        if (!_rows.TryGetValue(id, out var row)) return;
        // Null: only the details changed, and the timeline isn't loaded. The rows already in the file stay; they are read on
        // the writer, after any write before this one, rather than here.
        var stored = _items.TryGetValue(id, out var list) ? list.ToArray()
            : _unwritten.TryGetValue(id, out var pending) ? pending.Items : null;
        var generation = ++_writeGeneration;
        if (stored is not null) _unwritten[id] = (stored, generation);
        var slot = new WriteSlots.Slot(row with { }, stored, stored is null ? null : generation,
                                       _sweepNext.Remove(id), _setAsideNext.Remove(id));
        // A write for this chat already waiting takes this snapshot instead of its own.
        if (!_slots.Put(id, slot)) return;
        var path = FilePath(id);
        _io.Post(() =>
        {
            if (Drain(id, path) is { } result) Finished(id, result);
        });
    }

    private sealed record WriteResult(long? ItemsGeneration, long? Bytes, Exception? Error);

    /// <summary>A write finished (on the writer): its rows are on disk (or it failed, and the file holds what it held), unless a
    /// newer one is still on its way.</summary>
    private void Finished(string id, WriteResult result)
    {
        var report = false;
        var recovered = false;
        lock (_state)
        {
            if (result.Error is null)
            {
                if (result.ItemsGeneration is { } generation && _unwritten.TryGetValue(id, out var pending) && pending.Generation == generation)
                    _unwritten.Remove(id);
                if (result.Bytes is { } bytes && _rows.ContainsKey(id)) _lastWrittenBytes[id] = bytes;
                // Landing again after a failure: the next failure is news again.
                if (_writeFailing && result.Bytes is not null)
                {
                    _writeFailing = false;
                    _lastWriteFailureAt = null;
                    recovered = true;
                }
            }
            else
            {
                _writeFailing = true;
                // Not saved: the rows stay in memory (and readable). A disk that refused (full, a file held by a scanner) is tried
                // again a little later; a file that can't be read, or a folder that is gone, isn't worth trying every 30 s.
                if (_rows.ContainsKey(id) && !_due.ContainsKey(id) && result.Error is IOException or UnauthorizedAccessException
                    && Directory.Exists(_dir))
                {
                    _due[id] = Now + (long)RetryAfterFailure.TotalMilliseconds;
                    ScheduleFlush();
                }
                if (_lastWriteFailureAt is not { } last || Now - last >= (long)WriteFailureQuietPeriod.TotalMilliseconds)
                {
                    _lastWriteFailureAt = Now;
                    report = true;
                }
            }
        }
        if (result.Error is not { } error)
        {
            if (recovered && WriteRecovered is { } recoveredHandlers) ThreadPool.QueueUserWorkItem(_ => Report(recoveredHandlers));
            return;
        }
        DiagnosticLog.Error(DiagnosticCategory.Persistence, $"chat {id} couldn't be written: {error.Message}");
        // Off the writer: a handler that waits on the UI thread while the UI thread waits on the writer (a quit's flush) would
        // otherwise hold both.
        if (report && WriteFailed is { } handlers) ThreadPool.QueueUserWorkItem(_ => Report(handlers, error.Message));
    }

    /// <summary>Tell the handlers a write failed. One that throws is noted, never allowed to take the app down from a pool thread.</summary>
    private static void Report(Action<string> handlers, string reason) => Report(() => handlers(reason));

    /// <summary>Tell the handlers (a write failed, or landed again). One that throws is noted, never allowed to take the app
    /// down from a pool thread.</summary>
    private static void Report(Action handlers)
    {
        try
        {
            handlers();
        }
        catch (Exception error)
        {
            Trace.TraceError($"conversation log: a write-failure handler failed: {error}");
        }
    }

    /// <summary>Write the newest snapshot waiting for a chat (on the writer). Null when there was none: it was deleted, or an
    /// earlier write already took it.</summary>
    private WriteResult? Drain(string id, string path)
    {
        if (_slots.Take(id) is not { } slot) return null;
        try
        {
            if (slot.SetAside || _slots.SetAsidePending(id))
            {
                if (File.Exists(path))
                {
                    try
                    {
                        var aside = SetAside(path);
                        Trace.TraceWarning($"unreadable {Path.GetFileName(path)} set aside as {Path.GetFileName(aside)}");
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        // Not moved: nothing is written over it, and the next write tries again.
                        _slots.MarkSetAside(id);
                        throw;
                    }
                }
                _slots.ClearSetAside(id);
            }
            var blobs = ChatBlobs.Directory(path);
            var known = _slots.KnownBlobs(id);
            if (slot.Items is null) return DrainDetails(id, path, blobs, slot, known);

            var items = slot.Items;
            var stored = items.Select(ToStored).ToList();
            // Long output goes to blobs, written once each: the file itself stays small however long the chat gets.
            long blobBytes = 0;
            var cache = _slots.CachedRefs(id);
            var nextCache = new Dictionary<int, WriteSlots.CachedRef>();
            foreach (var item in stored)
            {
                if (item.Output is not { } output) continue;
                // The note left for a blob that couldn't be read: the row goes on naming the blob (and the sweep below keeps
                // it), so the output comes back once the blob reads again.
                if (ChatBlobs.UnavailableRef(output) is { } missing)
                {
                    item.Output = null;
                    item.OutputBlob = missing;
                    continue;
                }
                string reference;
                byte[]? bytes = null;
                cache.TryGetValue(item.Seq, out var hit);
                if (hit is not null && ReferenceEquals(hit.Output, output))
                {
                    // The very same string as the last write (the usual case): its name, without measuring or hashing it again.
                    reference = hit.Ref;
                }
                else if (!ChatBlobs.BelongsInBlob(output))
                {
                    continue;
                }
                else if (hit is not null && string.Equals(hit.Output, output, StringComparison.Ordinal))
                {
                    reference = hit.Ref;
                }
                else
                {
                    bytes = Encoding.UTF8.GetBytes(output);
                    reference = ChatBlobs.Ref(bytes);
                    _slots.CountHashed(bytes.Length);
                }
                nextCache[item.Seq] = new WriteSlots.CachedRef(output, reference);
                if (known.Add(reference)) blobBytes += ChatBlobs.Write(bytes ?? Encoding.UTF8.GetBytes(output), reference, blobs);
                item.Output = null;
                item.OutputBlob = reference;
            }
            // The older rows go in sealed runs, written once each.
            var runs = SealableRuns(stored.Count);
            var previousRuns = _slots.SealedRuns(id);
            var sealedRuns = new List<WriteSlots.SealedRun>(runs);
            for (var run = 0; run < runs; run++)
            {
                var start = run * SealRunRows;
                var rows = new ArraySegment<LogItemRow>(items, start, SealRunRows);
                if (run < previousRuns.Length && rows.AsSpan().SequenceEqual(previousRuns[run].Rows))
                {
                    sealedRuns.Add(previousRuns[run]);
                    continue;
                }
                var runData = JsonSerializer.SerializeToUtf8Bytes(stored.GetRange(start, SealRunRows), Json);
                var reference = ChatBlobs.Ref(runData);
                if (known.Add(reference)) blobBytes += ChatBlobs.Write(runData, reference, blobs);
                sealedRuns.Add(new WriteSlots.SealedRun(rows.ToArray(), reference));
            }
            var sealedRefs = sealedRuns.Select(r => r.Ref).ToList();
            var keep = runs * SealRunRows;
            var data = JsonSerializer.SerializeToUtf8Bytes(new SessionFile
            {
                Session = slot.Session,
                Sealed = sealedRefs.Count > 0 ? sealedRefs : null,
                Items = stored.GetRange(keep, stored.Count - keep),
            }, Json);
            WriteAtomically(path, data);
            if (slot.Sweep)
                known = Sweep(blobs, stored.Select(s => s.OutputBlob).OfType<string>().Concat(sealedRefs).ToHashSet(StringComparer.Ordinal));
            _slots.SetKnownBlobs(id, known);
            _slots.SetCachedRefs(id, nextCache);
            _slots.SetSealedRuns(id, [.. sealedRuns]);
            var metaBytes = WriteMeta(slot.Session, path);
            _slots.CountWrite(data.Length + blobBytes + metaBytes);
            return new WriteResult(slot.ItemsGeneration, data.Length, null);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Not saved, whatever the reason: said now, rather than at the next launch when the chat is simply shorter.
            return new WriteResult(slot.ItemsGeneration, null, error);
        }
    }

    /// <summary>Details only: the rows stay exactly as the file has them (runs and all, read as they are, so nothing a newer
    /// build wrote in them is lost); just the session changes. A file that is there but can't be read is an error: writing over
    /// it would lose the chat.</summary>
    private WriteResult DrainDetails(string id, string path, string blobs, WriteSlots.Slot slot, HashSet<string> known)
    {
        var (sealedRefs, items) = StoredAsIs(path);
        var data = JsonSerializer.SerializeToUtf8Bytes(new RawSessionFile { Session = slot.Session, Sealed = sealedRefs, Items = items }, Json);
        WriteAtomically(path, data);
        if (slot.Sweep && ChatBlobs.ReadSealed<StoredItem>(sealedRefs ?? [], blobs, Json) is { } earlier)
        {
            var names = earlier.Select(i => i.OutputBlob).OfType<string>().Concat(sealedRefs ?? []).ToHashSet(StringComparer.Ordinal);
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("outputBlob", out var blob) && blob.ValueKind == JsonValueKind.String)
                    names.Add(blob.GetString()!);
            }
            known = Sweep(blobs, names);
            _slots.SetKnownBlobs(id, known);
        }
        var metaBytes = WriteMeta(slot.Session, path);
        _slots.CountWrite(data.Length + metaBytes);
        return new WriteResult(null, data.Length, null);
    }

    /// <summary>A chat's file as stored, its sealed runs named but not read; an empty list when there is no file yet. Throws
    /// when it is there but can't be read.</summary>
    private static (List<string>? Sealed, JsonElement Items) StoredAsIs(string path)
    {
        if (!File.Exists(path)) return (null, EmptyArray);
        var bytes = File.ReadAllBytes(path);
        var file = JsonSerializer.Deserialize<RawSessionFile>(bytes, Json) ?? throw new JsonException($"{Path.GetFileName(path)} holds no chat.");
        return (file.Sealed, file.Items is { ValueKind: JsonValueKind.Array } items ? items : EmptyArray);
    }

    private static readonly JsonElement EmptyArray = JsonDocument.Parse("[]").RootElement.Clone();

    /// <summary>The chat file as it is on disk, rows untouched.</summary>
    private sealed class RawSessionFile
    {
        public LogSession? Session { get; set; }
        public List<string>? Sealed { get; set; }
        public JsonElement? Items { get; set; }
    }

    /// <summary>Move an unreadable chat file aside, under a name not taken yet (<c>&lt;id&gt;.json.unreadable-&lt;unix
    /// seconds&gt;</c>, then <c>-2</c>, <c>-3</c>…): a move that failed because the name was taken would let the next write go
    /// over the file. Returns where it went.</summary>
    private static string SetAside(string path)
    {
        var stamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var aside = $"{path}.unreadable-{stamp}";
        for (var attempt = 2; File.Exists(aside); attempt++) aside = $"{path}.unreadable-{stamp}-{attempt}";
        File.Move(path, aside);
        // Its sidecar described the file that just went: the next one describes the new file.
        ChatBlobs.TryDelete(MetaPath(path));
        return aside;
    }

    /// <summary>Remove the blobs in <paramref name="folder"/> that <paramref name="keeping"/> doesn't name; returns the ones left.</summary>
    private static HashSet<string> Sweep(string folder, HashSet<string> keeping)
    {
        var left = new HashSet<string>(StringComparer.Ordinal);
        if (!Directory.Exists(folder)) return left;
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (keeping.Contains(name)) left.Add(name);
                else ChatBlobs.TryDelete(file);
            }
            if (left.Count == 0) Directory.Delete(folder, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // What wasn't removed is removed by a later sweep.
        }
        return left;
    }

    /// <summary>Write <paramref name="bytes"/> to <paramref name="path"/> through a temporary file, so a crash mid-write leaves
    /// the old file whole. Replacing is tried a few times: a reader (a scanner, the search) holding the file for a moment
    /// shouldn't fail the write.</summary>
    private static void WriteAtomically(string path, byte[] bytes)
    {
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, bytes);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 8)
                {
                    ChatBlobs.TryDelete(temp);
                    throw;
                }
                Thread.Sleep(15 * attempt);
            }
        }
    }

    /// <summary>One work item at a time, in order, on the thread pool: the log's writer.</summary>
    private sealed class SerialQueue
    {
        private readonly Lock _gate = new();
        private Task _tail = Task.CompletedTask;

        public void Post(Action work)
        {
            lock (_gate)
                _tail = _tail.ContinueWith(_ => Run(work), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }

        /// <summary>Wait for everything posted so far. Never from the writer itself.</summary>
        public void Sync()
        {
            Task tail;
            lock (_gate) tail = _tail;
            tail.Wait();
        }

        private static void Run(Action work)
        {
            try
            {
                work();
            }
            catch (Exception error)
            {
                // The writer keeps going; the chat it was writing is reported by its own result.
                Trace.TraceError($"conversation log writer: {error}");
            }
        }
    }

    /// <summary>What the log and its writer share: per chat, the newest snapshot waiting to be written, and the writer's caches.</summary>
    private sealed class WriteSlots
    {
        internal sealed record Slot(LogSession Session, LogItemRow[]? Items, long? ItemsGeneration, bool Sweep, bool SetAside);

        internal sealed record CachedRef(string Output, string Ref);

        internal sealed record SealedRun(LogItemRow[] Rows, string Ref);

        private readonly Lock _lock = new();
        private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);
        private long _bytes;
        private int _encodes;
        private long _hashed;
        /// <summary>Blobs known to be on disk, by chat.</summary>
        private readonly Dictionary<string, HashSet<string>> _known = new(StringComparer.Ordinal);
        /// <summary>Per chat, the blob name of each long output in its last full write, by row. A later write of the same row
        /// with the same text (usually the very same string, so comparing them costs nothing) reuses the name instead of hashing
        /// the output again. Holds only strings the chat's rows already hold; let go of when they are.</summary>
        private readonly Dictionary<string, Dictionary<int, CachedRef>> _refs = new(StringComparer.Ordinal);
        /// <summary>Per chat, the sealed runs of its last full write: the rows each run held and the blob it went to.</summary>
        private readonly Dictionary<string, SealedRun[]> _sealed = new(StringComparer.Ordinal);
        /// <summary>Chats whose unreadable file couldn't be moved aside yet: nothing is written over it until it is.</summary>
        private readonly HashSet<string> _setAside = new(StringComparer.Ordinal);

        /// <summary>Put a snapshot in the chat's slot. Returns whether a write needs queueing (the slot was empty).</summary>
        public bool Put(string id, Slot slot)
        {
            lock (_lock)
            {
                if (_slots.TryGetValue(id, out var waiting))
                {
                    // A details-only save keeps the rows of the save it replaces: they haven't reached the file yet.
                    if (slot.Items is null) slot = slot with { Items = waiting.Items, ItemsGeneration = waiting.ItemsGeneration };
                    slot = slot with { Sweep = slot.Sweep || waiting.Sweep, SetAside = slot.SetAside || waiting.SetAside };
                }
                _slots[id] = slot;
                return waiting is null;
            }
        }

        public Slot? Take(string id)
        {
            lock (_lock) return _slots.Remove(id, out var slot) ? slot : null;
        }

        /// <summary>The chat is gone: whatever was waiting for it is dropped.</summary>
        public void Cancel(string id)
        {
            lock (_lock) _slots.Remove(id);
        }

        public void CountWrite(long bytes)
        {
            lock (_lock)
            {
                _bytes += bytes;
                _encodes++;
            }
        }

        /// <summary>Bytes written that weren't a chat file (a sidecar on its own).</summary>
        public void CountBytes(long bytes)
        {
            lock (_lock) _bytes += bytes;
        }

        public void CountHashed(long bytes)
        {
            lock (_lock) _hashed += bytes;
        }

        public long BytesWritten
        {
            get { lock (_lock) return _bytes; }
        }

        public int EncodeCount
        {
            get { lock (_lock) return _encodes; }
        }

        public long HashedBytes
        {
            get { lock (_lock) return _hashed; }
        }

        public HashSet<string> KnownBlobs(string id)
        {
            lock (_lock) return _known.TryGetValue(id, out var known) ? new HashSet<string>(known, StringComparer.Ordinal) : new(StringComparer.Ordinal);
        }

        public void SetKnownBlobs(string id, HashSet<string> refs)
        {
            lock (_lock) _known[id] = refs;
        }

        public void ForgetBlobs(string id)
        {
            lock (_lock)
            {
                _known.Remove(id);
                _refs.Remove(id);
                _sealed.Remove(id);
                _setAside.Remove(id);
            }
        }

        public Dictionary<int, CachedRef> CachedRefs(string id)
        {
            lock (_lock) return _refs.TryGetValue(id, out var cache) ? cache : [];
        }

        public void SetCachedRefs(string id, Dictionary<int, CachedRef> cache)
        {
            lock (_lock)
            {
                if (cache.Count == 0) _refs.Remove(id);
                else _refs[id] = cache;
            }
        }

        public void ForgetRefs(string id)
        {
            lock (_lock)
            {
                _refs.Remove(id);
                _sealed.Remove(id);
            }
        }

        public SealedRun[] SealedRuns(string id)
        {
            lock (_lock) return _sealed.TryGetValue(id, out var runs) ? runs : [];
        }

        public void SetSealedRuns(string id, SealedRun[] runs)
        {
            lock (_lock)
            {
                if (runs.Length == 0) _sealed.Remove(id);
                else _sealed[id] = runs;
            }
        }

        public bool SetAsidePending(string id)
        {
            lock (_lock) return _setAside.Contains(id);
        }

        public void MarkSetAside(string id)
        {
            lock (_lock) _setAside.Add(id);
        }

        public void ClearSetAside(string id)
        {
            lock (_lock) _setAside.Remove(id);
        }
    }
}
