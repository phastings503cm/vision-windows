using System.Globalization;
using System.Text;
using System.Threading.Channels;

namespace Vision.Core;

// MARK: - The diagnostic log
//
// What the app writes down so a report like "it froze after six hours" or "a chat stopped answering overnight" can be
// traced afterwards: %APPDATA%\Vision\logs\vision-<date>.log, beside the crash reports. Only the moments that matter go
// here — a failure, a retry, a stop, a wake, a write that didn't land, a window that stopped answering — never anything
// per token or per tool call, and never what the user or the model wrote: chat ids and short reasons only. The same
// categories as Vision for macOS's unified log (Log.swift).
//
// Lines are handed to one background writer (a bounded queue: a storm of them drops the oldest instead of growing without
// bound), which appends them in batches. Nothing is written until the app opens the log (tests and library callers that
// never do write nothing); a day's file is capped in size, and only the newest few files are kept.

/// <summary>What a diagnostic line is about.</summary>
public enum DiagnosticCategory
{
    /// <summary>Chats: turns that failed or were stopped, naming, letting a chat's memory go, deleting one.</summary>
    Session,
    /// <summary>Model requests: retries, streams cancelled after a wake.</summary>
    Network,
    /// <summary>Commands and background agents the chats started.</summary>
    Process,
    /// <summary>Files that couldn't be written or read back, files set aside.</summary>
    Persistence,
    /// <summary>The app as a whole: sleep and wake, memory pressure, a UI thread that stopped answering.</summary>
    Lifecycle,
}

/// <summary>How much a diagnostic line matters.</summary>
public enum DiagnosticLevel { Info, Notice, Error, Fault }

/// <summary>The app's diagnostic log (see the file comment). Thread-safe; every call returns at once.</summary>
public static class DiagnosticLog
{
    /// <summary>A day's file grows to at most this many bytes; past it the day goes on in "vision-&lt;date&gt;-2.log" and so on.</summary>
    public const long MaxFileBytes = 5L * 1024 * 1024;
    /// <summary>How many log files are kept (the newest).</summary>
    public const int FilesKept = 14;
    /// <summary>How many lines may wait for the writer; past this the oldest waiting ones are dropped.</summary>
    public const int MaxQueued = 10_000;

    private sealed record Entry(string? Line, TaskCompletionSource? Flushed);

    private static readonly Lock StateLock = new();
    private static Channel<Entry>? _channel;
    private static Task? _writer;
    private static string? _directory;

    /// <summary>Where the log is being written, or null while it is closed.</summary>
    public static string? Directory
    {
        get
        {
            lock (StateLock) return _directory;
        }
    }

    /// <summary>Start writing to <paramref name="directory"/> (the app: <see cref="AppPaths.Logs"/>; tests: a folder of their
    /// own). Opening it again elsewhere closes the first one, writing what waited for it.</summary>
    public static void Open(string directory)
    {
        lock (StateLock)
        {
            if (_directory == directory && _channel is not null) return;
        }
        Close();
        var channel = Channel.CreateBounded<Entry>(new BoundedChannelOptions(MaxQueued)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });
        lock (StateLock)
        {
            _directory = directory;
            _channel = channel;
            _writer = Task.Factory.StartNew(() => WriteLoopAsync(channel, directory), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
        }
        Prune(directory);
    }

    /// <summary>Write what waits and stop (the app's exit; tests). Later lines are dropped until the next <see cref="Open"/>.</summary>
    public static void Close(TimeSpan? wait = null)
    {
        Channel<Entry>? channel;
        Task? writer;
        lock (StateLock)
        {
            channel = _channel;
            writer = _writer;
            _channel = null;
            _writer = null;
            _directory = null;
        }
        if (channel is null) return;
        channel.Writer.TryComplete();
        try
        {
            writer?.Wait(wait ?? TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // The writer never throws; a failure to write is a line lost.
        }
    }

    /// <summary>Wait (up to <paramref name="wait"/>, 2 s by default) until every line handed over so far is on disk.</summary>
    public static bool Flush(TimeSpan? wait = null)
    {
        Channel<Entry>? channel;
        lock (StateLock) channel = _channel;
        if (channel is null) return true;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!channel.Writer.TryWrite(new Entry(null, done))) return false;
        return done.Task.Wait(wait ?? TimeSpan.FromSeconds(2));
    }

    public static void Info(DiagnosticCategory category, string message) => Write(category, DiagnosticLevel.Info, message);
    public static void Notice(DiagnosticCategory category, string message) => Write(category, DiagnosticLevel.Notice, message);
    public static void Error(DiagnosticCategory category, string message) => Write(category, DiagnosticLevel.Error, message);
    public static void Fault(DiagnosticCategory category, string message) => Write(category, DiagnosticLevel.Fault, message);

    /// <summary>Hand one line to the writer (nothing happens while the log is closed).</summary>
    public static void Write(DiagnosticCategory category, DiagnosticLevel level, string message)
    {
        Channel<Entry>? channel;
        lock (StateLock) channel = _channel;
        if (channel is null) return;
        channel.Writer.TryWrite(new Entry(Format(DateTimeOffset.Now, category, level, message), null));
    }

    /// <summary>"2026-12-17T09:41:07.123-06:00 [persistence] error: couldn't save the task queue: disk full" — one line,
    /// whatever the message held.</summary>
    public static string Format(DateTimeOffset at, DiagnosticCategory category, DiagnosticLevel level, string message)
    {
        var flat = message.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\n', ' ').Replace('\r', ' ');
        return $"{at.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture)} [{category.ToString().ToLowerInvariant()}] {level.ToString().ToLowerInvariant()}: {flat}";
    }

    /// <summary>The file today's lines go to in <paramref name="directory"/>: vision-&lt;date&gt;.log, or the first of its
    /// numbered follow-ons that still has room.</summary>
    internal static string CurrentFile(string directory, DateTimeOffset now)
    {
        var stem = $"vision-{now.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}";
        var path = Path.Combine(directory, stem + ".log");
        for (var n = 2; Size(path) >= MaxFileBytes; n++) path = Path.Combine(directory, $"{stem}-{n}.log");
        return path;
    }

    private static long Size(string path)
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

    /// <summary>Keep the newest <see cref="FilesKept"/> vision-*.log files in <paramref name="directory"/>; returns how many
    /// went. Crash reports and anything else in the folder are left alone.</summary>
    public static int Prune(string directory, int kept = FilesKept)
    {
        try
        {
            if (!System.IO.Directory.Exists(directory)) return 0;
            var old = new DirectoryInfo(directory).GetFiles("vision-*.log")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ThenByDescending(f => f.Name, StringComparer.Ordinal)
                .Skip(kept)
                .ToList();
            var removed = 0;
            foreach (var file in old)
            {
                try
                {
                    file.Delete();
                    removed++;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // In use or protected: the next launch tries again.
                }
            }
            return removed;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static async Task WriteLoopAsync(Channel<Entry> channel, string directory)
    {
        var reader = channel.Reader;
        var batch = new StringBuilder();
        var flushed = new List<TaskCompletionSource>();
        var lastDay = -1;
        try
        {
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                batch.Clear();
                flushed.Clear();
                while (reader.TryRead(out var entry))
                {
                    if (entry.Line is { } line) batch.Append(line).Append('\n');
                    if (entry.Flushed is { } done) flushed.Add(done);
                    if (batch.Length > 256 * 1024) break;
                }
                if (batch.Length > 0)
                {
                    var now = DateTimeOffset.Now;
                    try
                    {
                        System.IO.Directory.CreateDirectory(directory);
                        File.AppendAllText(CurrentFile(directory, now), batch.ToString(), TextUtil.Utf8NoBom);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        // The log is the place failures are reported; one it can't write is lost, never thrown.
                    }
                    // A new day's first write trims the folder again (the app may run for weeks).
                    if (now.DayOfYear != lastDay)
                    {
                        if (lastDay >= 0) Prune(directory);
                        lastDay = now.DayOfYear;
                    }
                }
                foreach (var done in flushed) done.TrySetResult();
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Never take the app down for its log.
        }
        finally
        {
            foreach (var done in flushed) done.TrySetResult();
        }
    }
}
