using System.Text;

namespace Vision.Core;

// MARK: - Prompts timeline: gathered writes
//
// A turn changes its chat's timeline two or three times (sent, named, finished), and each write is the chat's whole timeline
// — up to 500 records. Changes now wait WriteDelay (1.5 s), the newest snapshot replacing any older one still waiting, and
// are written off the calling thread (usually the UI thread). A big timeline gathers longer: about WriteBudgetPerSecond bytes
// a second at most, up to MaxGatherDelay between writes. Flush and FlushAll (quitting, tests) write what waits at once. A
// write that fails is reported (WriteFailed) instead of passing silently; an unreadable file is moved aside with a name of its
// own, and one that can't be moved is never written over. The same rules as Vision for macOS's PromptHistoryStore.

public sealed partial class PromptTimelineStore
{
    /// <summary>What the save-failure banner calls the timelines.</summary>
    public const string What = "the prompt history";

    /// <summary>How long changes are gathered before a chat's timeline is written. Zero writes at once, on the saving thread.</summary>
    public TimeSpan WriteDelay { get; set; } = TimeSpan.FromSeconds(1.5);
    /// <summary>A big timeline gathers changes for longer: at most about this many bytes a second go to the disk for it.</summary>
    public const int WriteBudgetPerSecond = 100_000;
    /// <summary>The longest a change waits to be written.</summary>
    public static readonly TimeSpan MaxGatherDelay = TimeSpan.FromSeconds(20);

    /// <summary>Raised (on the writing thread) when a timeline couldn't be written, with the reason. The records stay in memory.</summary>
    public event Action<string>? WriteFailed;
    /// <summary>Raised (on the writing thread) when a write lands after one that failed.</summary>
    public event Action? WriteRecovered;

    /// <summary>Per chat (by <see cref="SafeName"/>): the snapshot waiting to be written, and whether a write is scheduled.
    /// Guarded by <c>_lock</c>.</summary>
    private readonly Dictionary<string, (string ChatId, List<PromptRecord> Records)> _pending = new(StringComparer.Ordinal);
    private readonly HashSet<string> _queued = new(StringComparer.Ordinal);
    /// <summary>How big each chat's timeline was when last written (or read). Guarded by <c>_lock</c>.</summary>
    private readonly Dictionary<string, long> _lastWrittenBytes = new(StringComparer.Ordinal);
    /// <summary>Chats whose unreadable file couldn't be moved aside: never written this session. Guarded by <c>_lock</c>.</summary>
    private readonly HashSet<string> _unwritable = new(StringComparer.Ordinal);
    /// <summary>Each snapshot's number (guarded by <c>_lock</c>) and the newest written (guarded by <c>_writeLock</c>): an older
    /// snapshot never lands after a newer one, or after a delete.</summary>
    private readonly Dictionary<string, long> _generation = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _writtenGeneration = new(StringComparer.Ordinal);
    private readonly Lock _writeLock = new();
    /// <summary>Snapshots taken and not yet written (a flush waits for them).</summary>
    private int _inFlight;
    private bool _failing;

    /// <summary>How long changes would wait now before the chat's next write (tests).</summary>
    internal TimeSpan CurrentGatherDelay(string chatId)
    {
        lock (_lock) return GatherDelayLocked(SafeName(chatId));
    }

    private TimeSpan GatherDelayLocked(string key)
    {
        if (WriteDelay <= TimeSpan.Zero) return TimeSpan.Zero;
        // A timeline from an earlier run counts as the last write: a big one gathers longer from the start.
        if (!_lastWrittenBytes.ContainsKey(key)) _lastWrittenBytes[key] = ExistingSize(Path.Combine(Folder, key + ".json"));
        var bySize = TimeSpan.FromSeconds((double)_lastWrittenBytes[key] / WriteBudgetPerSecond);
        var capped = bySize < MaxGatherDelay ? bySize : MaxGatherDelay;
        return capped > WriteDelay ? capped : WriteDelay;
    }

    private static long ExistingSize(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private long NextGenerationLocked(string key)
    {
        var next = _generation.GetValueOrDefault(key) + 1;
        _generation[key] = next;
        return next;
    }

    /// <summary>Write the chat's waiting snapshot now, and wait until it is on disk.</summary>
    public void Flush(string chatId)
    {
        WritePending(SafeName(chatId));
        WaitForWrites();
    }

    /// <summary>Write every chat's waiting snapshot now, and wait until it is all on disk (quitting, tests).</summary>
    public void FlushAll()
    {
        List<string> keys;
        lock (_lock) keys = [.. _pending.Keys];
        foreach (var key in keys) WritePending(key);
        WaitForWrites();
    }

    /// <summary>The same as <see cref="FlushAll"/>.</summary>
    public void Flush() => FlushAll();

    private void WaitForWrites() => SpinWait.SpinUntil(() => Volatile.Read(ref _inFlight) == 0, TimeSpan.FromSeconds(10));

    /// <summary>Write the snapshot waiting for <paramref name="key"/>, if there still is one.</summary>
    private void WritePending(string key)
    {
        string chatId;
        List<PromptRecord> records;
        long generation;
        lock (_lock)
        {
            _queued.Remove(key);
            if (!_pending.Remove(key, out var waiting)) return;
            (chatId, records) = waiting;
            generation = NextGenerationLocked(key);
            Interlocked.Increment(ref _inFlight);
        }
        string? failure = null;
        var recovered = false;
        long written = -1;
        try
        {
            var text = Encode(chatId, PromptTimeline.Capped(records));
            lock (_writeLock)
            {
                if (generation <= _writtenGeneration.GetValueOrDefault(key)) return;
                try
                {
                    System.IO.Directory.CreateDirectory(Folder);
                    var path = FilePath(chatId);
                    var temp = path + ".tmp";
                    var bytes = Encoding.UTF8.GetBytes(text);
                    File.WriteAllBytes(temp, bytes);
                    File.Move(temp, path, overwrite: true);
                    _writtenGeneration[key] = generation;
                    written = bytes.LongLength;
                    recovered = _failing;
                    _failing = false;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // The records stay in memory; the next change tries again. Logged when it starts failing, not each time.
                    failure = error.Message;
                    if (!_failing) DiagnosticLog.Error(DiagnosticCategory.Persistence, $"couldn't save {What} of chat {chatId}: {failure}");
                    _failing = true;
                }
            }
            if (written >= 0)
            {
                lock (_lock) _lastWrittenBytes[key] = written;
            }
            else if (failure is not null)
            {
                // Still waiting, so it is what reads back and what the next flush (quitting) tries again — unless a newer
                // change, or a delete, came meanwhile.
                lock (_lock)
                {
                    if (!_pending.ContainsKey(key) && _generation.GetValueOrDefault(key) == generation) _pending[key] = (chatId, records);
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
        if (failure is not null) WriteFailed?.Invoke(failure);
        else if (recovered) WriteRecovered?.Invoke();
    }

    /// <summary>A file that isn't a timeline: moved to "&lt;chat&gt;.unreadable-&lt;seconds&gt;.json" ("-2", "-3"… when that name is
    /// taken) so it can still be recovered. When it can't be moved, the chat's timeline isn't written this session, so it is
    /// never written over. The caller holds <c>_lock</c>.</summary>
    private void SetAside(string key, string path)
    {
        var stamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var aside = Path.Combine(Folder, $"{key}.unreadable-{stamp}.json");
        for (var n = 2; File.Exists(aside); n++) aside = Path.Combine(Folder, $"{key}.unreadable-{stamp}-{n}.json");
        try
        {
            File.Move(path, aside);
            _lastWrittenBytes.Remove(key);
            DiagnosticLog.Notice(DiagnosticCategory.Persistence, $"unreadable {Path.GetFileName(path)} set aside as {Path.GetFileName(aside)}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _unwritable.Add(key);
            DiagnosticLog.Error(DiagnosticCategory.Persistence, $"unreadable {Path.GetFileName(path)} couldn't be set aside ({error.Message}); not written this session");
        }
    }

    // MARK: Other stores on the same folder

    private static readonly List<WeakReference<PromptTimelineStore>> OpenStores = [];

    private void Register()
    {
        lock (OpenStores)
        {
            OpenStores.RemoveAll(r => !r.TryGetTarget(out _));
            OpenStores.Add(new WeakReference<PromptTimelineStore>(this));
        }
    }

    private static void FlushOthersOn(string folder)
    {
        var full = Path.GetFullPath(folder);
        List<PromptTimelineStore> others;
        lock (OpenStores)
        {
            others = OpenStores.Select(r => r.TryGetTarget(out var s) ? s : null).OfType<PromptTimelineStore>()
                .Where(s => string.Equals(Path.GetFullPath(s.Folder), full, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        foreach (var store in others) store.FlushAll();
    }
}
