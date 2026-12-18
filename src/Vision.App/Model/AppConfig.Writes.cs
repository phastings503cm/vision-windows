using System.IO;
using System.Text.Json;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - settings.json written off the UI thread, the custom terms sealed once per change
//
// Every setting lives in one file, so a change still writes the whole of settings.json — but the cost moved off the UI
// thread. A change made on the UI thread is copied there (Snapshot, cheap) in one Background-priority tick with any other
// change of that tick, then serialized and written on a private serial writer. A file that would come out the same as the
// last one written isn't written again. The custom terms are sealed with Windows Data Protection only when they change, not
// on every save (dragging the plan panel or a slider used to seal them per tick). The same aims as Vision for macOS's
// per-key writes and persistShield (46e9917); one settings file makes per-key writes a UserDefaults idea.
//
// SaveNow stays synchronous (load-time migrations, quitting and tests rely on it). Every copy is numbered as it is taken, and
// a copy older than one already written is dropped, so a background write that runs late never lands over a newer SaveNow.

public sealed partial class AppConfig
{
    /// <summary>Taking a copy and numbering it happen together, so a higher number is always a newer copy.</summary>
    private readonly object _snapshotLock = new();
    /// <summary>Guards <see cref="_writeChain"/> (appending to it is quick; the writes run outside it).</summary>
    private readonly object _chainLock = new();
    /// <summary>One file write at a time, in number order.</summary>
    private readonly object _fileLock = new();
    private Task _writeChain = Task.CompletedTask;
    private long _snapshotNumber;
    private long _writtenNumber;
    /// <summary>The JSON last written and the file's time after it, so an unchanged file isn't written again (unless something
    /// else wrote the file since). Guarded by <see cref="_fileLock"/>.</summary>
    private string? _lastWritten;
    private DateTime _lastWrittenAt;

    /// <summary>The terms last sealed, and what sealing them gave.</summary>
    private string? _sealedFor;
    private string? _sealed;

    /// <summary>How many times the custom terms were sealed (tests: a save that didn't change them seals nothing).</summary>
    internal int SealCount { get; private set; }

    /// <summary>How many times settings.json was really written (tests: an unchanged copy isn't).</summary>
    internal int FileWrites { get; private set; }

    /// <summary>What sealing <paramref name="terms"/> gave last time, if they haven't changed since.</summary>
    private string? SealedAlready(string terms) => terms == _sealedFor ? _sealed : null;

    private void Sealed(string terms, string sealedTerms)
    {
        _sealedFor = terms;
        _sealed = sealedTerms;
        SealCount++;
    }

    /// <summary>Settings › AI Models › Sensitive data's terms box, committed: the shield takes <paramref name="text"/> only when
    /// its trimmed, non-empty lines differ from the stored ones (a blank line or a space commits nothing). True when it did.</summary>
    public bool CommitCustomTerms(string text)
    {
        if (PrivacySettings.LinesOf(text).SequenceEqual(Privacy.TermLines, StringComparer.Ordinal)) return false;
        Privacy = Privacy with { CustomTerms = text };
        return true;
    }

    /// <summary>Write settings.json now, on this thread, with everything as it is.</summary>
    public void SaveNow()
    {
        var (stored, number) = NumberedSnapshot();
        Write(stored, number);
    }

    /// <summary>Copy the settings here (the UI thread) and write them on the background writer.</summary>
    internal void SaveInBackground()
    {
        var (stored, number) = NumberedSnapshot();
        lock (_chainLock)
            _writeChain = _writeChain.ContinueWith(_ => Write(stored, number), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// <summary>Wait for the background writes queued so far (tests; anything that must read settings.json back).</summary>
    public void Flush()
    {
        Task pending;
        lock (_chainLock) pending = _writeChain;
        pending.Wait();
    }

    private (Stored Stored, long Number) NumberedSnapshot()
    {
        lock (_snapshotLock) return (Snapshot(), ++_snapshotNumber);
    }

    /// <summary>Serialize and write one copy, unless a newer one is already on disk or the file would come out the same.</summary>
    private void Write(Stored stored, long number)
    {
        try
        {
            var json = JsonSerializer.Serialize(stored, Json);
            lock (_fileLock)
            {
                if (number <= _writtenNumber) return; // a newer copy was written meanwhile
                _writtenNumber = number;
                if (json == _lastWritten && File.Exists(_path) && File.GetLastWriteTimeUtc(_path) == _lastWrittenAt) return;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                    var temp = _path + ".tmp";
                    File.WriteAllText(temp, json, TextUtil.Utf8NoBom);
                    File.Move(temp, _path, overwrite: true);
                    _lastWritten = json;
                    _lastWrittenAt = File.GetLastWriteTimeUtc(_path);
                    FileWrites++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Settings are best effort; the app keeps running with what it has in memory. The next change tries again.
                    _lastWritten = null;
                }
            }
        }
        catch (Exception error)
        {
            // Never thrown at the writer (or at Flush): the app keeps what it has in memory, and the log says why.
            DiagnosticLog.Error(DiagnosticCategory.Persistence, $"Settings couldn't be written: {error.GetType().Name}");
        }
    }
}
