namespace Vision.Core;

// MARK: - Checkpoint writes that didn't land
//
// A turn whose checkpoint (or a file's earlier content) couldn't be written can't be rewound later. That used to pass in
// silence; now the store says so, and the app puts it in its save-failure banner.

public sealed partial class CheckpointStore
{
    /// <summary>What the save-failure banner calls a checkpoint.</summary>
    public const string What = "a turn's checkpoint";

    /// <summary>Raised (on the writing thread) when a checkpoint or a file's content couldn't be written, with the reason.</summary>
    public event Action<string>? WriteFailed;

    /// <summary>Raised (on the writing thread) when a turn's checkpoint is written again after a write failed.</summary>
    public event Action? WriteRecovered;

    /// <summary>1 while the last checkpoint write failed (until one lands).</summary>
    private int _failing;

    /// <summary>When a failure was last logged (a turn that can't write one file usually can't write the next either).</summary>
    private long _loggedAt = long.MinValue;

    /// <summary>A write for a checkpoint failed: log it (at most once a minute) and tell whoever listens.</summary>
    internal void ReportWriteFailure(Exception error)
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _loggedAt);
        if ((last == long.MinValue || now - last >= 60_000) && Interlocked.CompareExchange(ref _loggedAt, now, last) == last)
            DiagnosticLog.Error(DiagnosticCategory.Persistence, $"couldn't save {What}: {error.Message}");
        Volatile.Write(ref _failing, 1);
        WriteFailed?.Invoke(error.Message);
    }

    /// <summary>A turn's checkpoint was written: if writes had been failing, they work again.</summary>
    internal void NoteWriteLanded()
    {
        if (Interlocked.Exchange(ref _failing, 0) == 1) WriteRecovered?.Invoke();
    }
}
