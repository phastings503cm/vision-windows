namespace Vision.Core;

// MARK: - Task queue: gathered writes and the history file
//
// Every change to the queue (each round of a task, each note, each start and stop) used to encode the whole queue and write
// it on the thread that made the change — usually the UI thread. Now a change marks the queue to be written WriteDelay later
// (about half a second), from a snapshot, on a pool thread, so a burst of changes is one write; Flush writes at once (quitting,
// tests). Finished tasks beyond the newest FinishedTasksKept move to task-queue.history.jsonl beside the queue file, one task
// per line, before the queue is written, so a queue that runs for weeks doesn't rewrite (and show) every task it ever finished.
// A write that fails is reported (WriteFailed) instead of passing silently. The same as Vision for macOS (AppTransport
// flushQueue, retireOldFinishedTasks).

public sealed partial class TaskQueue
{
    /// <summary>How many finished (complete or skipped) tasks the queue keeps; older ones move to <see cref="HistoryPath"/>.</summary>
    public const int FinishedTasksKept = 200;

    /// <summary>What the save-failure banner calls the queue file and its history.</summary>
    public const string QueueWhat = "the task queue";
    public const string HistoryWhat = "the task queue's history";

    /// <summary>How long changes are gathered before the queue is written. Zero or less writes at once, on the changing
    /// thread.</summary>
    public TimeSpan WriteDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Where finished tasks beyond <see cref="FinishedTasksKept"/> go ("task-queue.history.jsonl" beside the
    /// queue file); null for an in-memory queue.</summary>
    public string? HistoryPath => FilePath is null ? null : Path.ChangeExtension(FilePath, null) + ".history.jsonl";

    /// <summary>Raised (on the writing thread) when the queue file or its history couldn't be written: what
    /// (<see cref="QueueWhat"/> or <see cref="HistoryWhat"/>) and why. The queue keeps working in memory.</summary>
    public event Action<string, string>? WriteFailed;

    /// <summary>Raised (on the writing thread) when a write of <c>what</c> lands after one that failed.</summary>
    public event Action<string>? WriteRecovered;

    /// <summary>A change is waiting to be written. Guarded by <c>_lock</c>.</summary>
    private bool _writeArmed;
    private Timer? _writeTimer;
    /// <summary>The last write of the queue / its history failed (guarded by <c>_writeLock</c>).</summary>
    private bool _queueFailing;
    private bool _historyFailing;

    /// <summary>Write what changed now, and wait until it is on disk (quitting, tests, another reader of the file).</summary>
    public void Flush() => WritePending();

    private void ScheduleWrite()
    {
        if (WriteDelay <= TimeSpan.Zero)
        {
            WritePending();
            return;
        }
        var timer = LazyInitializer.EnsureInitialized(ref _writeTimer, () => new Timer(_ => WritePending(), null, Timeout.Infinite, Timeout.Infinite));
        timer.Change(WriteDelay, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Take a snapshot of the queue (moving old finished tasks to the history file first) and write it, unless
    /// nothing is waiting and the last write landed. One writer at a time: a flush waits for a write already under way, so it
    /// returns with everything on disk. A finished task leaves the queue only once it is in the history file: when the history
    /// can't be written, it stays.</summary>
    private void WritePending()
    {
        var failures = new List<(string What, string Reason)>();
        var recovered = new List<string>();
        var retired = 0;
        lock (_writeLock)
        {
            List<QueueTask> candidates;
            lock (_lock)
            {
                // A write that failed is tried again by the next one asked for, a flush on quit included, even with nothing new.
                if (!_writeArmed && !_queueFailing) return;
                candidates = RetirementCandidatesLocked();
            }
            if (candidates.Count > 0 && HistoryPath is { } history)
            {
                if (AppendHistory(history, candidates) is { } reason)
                {
                    if (!_historyFailing) DiagnosticLog.Error(DiagnosticCategory.Persistence, $"couldn't save {HistoryWhat}: {reason}");
                    failures.Add((HistoryWhat, reason));
                    _historyFailing = true;
                    candidates = [];
                }
                else if (_historyFailing)
                {
                    _historyFailing = false;
                    recovered.Add(HistoryWhat);
                }
            }
            List<QueueTask> snapshot;
            long version;
            lock (_lock)
            {
                _writeArmed = false;
                if (candidates.Count > 0)
                {
                    // Only those still finished: one put back in line meanwhile stays (its copy in the history is harmless).
                    var ids = candidates.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
                    retired = _tasks.RemoveAll(t => ids.Contains(t.Id) && t.Status is QueueTaskStatus.Complete or QueueTaskStatus.Skipped);
                }
                snapshot = [.. _tasks];
                version = ++_version;
            }
            if (version > _writtenVersion && FilePath is { } path)
            {
                if (WriteQueue(path, TaskQueueFile.Encode(snapshot)) is { } reason)
                {
                    if (!_queueFailing) DiagnosticLog.Error(DiagnosticCategory.Persistence, $"couldn't save {QueueWhat}: {reason}");
                    failures.Add((QueueWhat, reason));
                    _queueFailing = true;
                }
                else
                {
                    _writtenVersion = version;
                    if (_queueFailing)
                    {
                        _queueFailing = false;
                        recovered.Add(QueueWhat);
                    }
                }
            }
        }
        // The list on screen loses the tasks that moved to the history file.
        if (retired > 0) Changed?.Invoke();
        foreach (var (what, reason) in failures) WriteFailed?.Invoke(what, reason);
        foreach (var what in recovered) WriteRecovered?.Invoke(what);
    }

    /// <summary>The oldest finished (complete or skipped) tasks beyond <see cref="FinishedTasksKept"/>, oldest first by when
    /// they finished (or entered). Across every chat's list, since one file holds them all; queued, running, blocked and failed
    /// tasks never go. The caller holds <c>_lock</c>.</summary>
    private List<QueueTask> RetirementCandidatesLocked()
    {
        if (_readOnly) return [];
        var finished = _tasks.Where(t => t.Status is QueueTaskStatus.Complete or QueueTaskStatus.Skipped).ToList();
        if (finished.Count <= FinishedTasksKept) return [];
        return finished.OrderBy(t => t.FinishedAt ?? t.EnteredAt).Take(finished.Count - FinishedTasksKept).ToList();
    }

    /// <summary>Append one line per task to <paramref name="path"/>; the reason it failed, or null.</summary>
    private static string? AppendHistory(string path, IReadOnlyList<QueueTask> tasks)
    {
        try
        {
            if (Path.GetDirectoryName(Path.GetFullPath(path)) is { } dir) System.IO.Directory.CreateDirectory(dir);
            File.AppendAllText(path, string.Concat(tasks.Select(t => TaskQueueFile.EncodeOne(t) + "\n")), TextUtil.Utf8NoBom);
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return error.Message;
        }
    }

    /// <summary>Write the queue file atomically; the reason it failed, or null. The in-memory queue keeps working either way.</summary>
    private static string? WriteQueue(string path, string json)
    {
        try
        {
            if (Path.GetDirectoryName(Path.GetFullPath(path)) is { } dir) System.IO.Directory.CreateDirectory(dir);
            var temp = path + ".tmp";
            File.WriteAllText(temp, json, TextUtil.Utf8NoBom);
            File.Move(temp, path, overwrite: true);
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return error.Message;
        }
    }

    // MARK: Other queues on the same file

    /// <summary>Every queue open on a file in this process, so one opened later reads what the others gathered.</summary>
    private static readonly List<WeakReference<TaskQueue>> OpenQueues = [];

    private void Register()
    {
        lock (OpenQueues)
        {
            OpenQueues.RemoveAll(r => !r.TryGetTarget(out _));
            OpenQueues.Add(new WeakReference<TaskQueue>(this));
        }
    }

    private static void FlushOthersOn(string filePath)
    {
        var full = Path.GetFullPath(filePath);
        List<TaskQueue> others;
        lock (OpenQueues)
        {
            others = OpenQueues.Select(r => r.TryGetTarget(out var q) ? q : null).OfType<TaskQueue>()
                .Where(q => q.FilePath is { } p && string.Equals(Path.GetFullPath(p), full, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        foreach (var queue in others) queue.Flush();
    }

    /// <summary>Write every open queue's waiting changes now (quitting).</summary>
    public static void FlushAll()
    {
        List<TaskQueue> all;
        lock (OpenQueues) all = OpenQueues.Select(r => r.TryGetTarget(out var q) ? q : null).OfType<TaskQueue>().ToList();
        foreach (var queue in all) queue.Flush();
    }
}
