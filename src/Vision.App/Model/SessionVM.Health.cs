using Vision.Core;

namespace Vision.App.Model;

// MARK: - Signs of life, and a bounded background-agents bar
//
// A stream that stopped arriving looked exactly like one still working. The host stamps LastProgressAt for every event a run
// sends (a delta, a tool starting or ending, a retry, a slot wait); the working row says "model quiet for 45s" once nothing
// has arrived for QuietAfter and nothing else explains the silence, and Background activity and Active Agents say "no activity
// for N min" after InactiveAfter. The same rules as Vision for macOS (SessionVM.quietFor).

public sealed partial class SessionVM
{
    /// <summary>After this long without a sign of life, the working row says the model is quiet.</summary>
    public static readonly TimeSpan QuietAfter = TimeSpan.FromSeconds(30);
    /// <summary>After this long, Background activity and Active Agents say the chat has shown no activity.</summary>
    public static readonly TimeSpan InactiveAfter = TimeSpan.FromSeconds(60);
    /// <summary>What the status line starts with while a model call waits for a free slot: waiting its turn isn't quiet.</summary>
    public const string ModelSlotActivityPrefix = AgentHost.SlotWaitPrefix;

    /// <summary>When the running turn last showed a sign of life; null while nothing runs. Not observed: it changes many times
    /// a second while a reply streams, and what shows it redraws from its own clock.</summary>
    public DateTimeOffset? LastProgressAt { get; private set; }

    /// <summary>A sign of life from the running turn (ignored while nothing runs).</summary>
    public void NoteProgress(DateTimeOffset? at = null)
    {
        if (Running) LastProgressAt = at ?? DateTimeOffset.Now;
    }

    // A run that starts is its own first sign of life; one that ended has nothing to be quiet about.
    partial void OnRunningChanged(bool value) => LastProgressAt = value ? DateTimeOffset.Now : null;

    /// <summary>How long the chat's model has been quiet, when that's worth saying: a turn is running, nothing has arrived for
    /// at least <paramref name="threshold"/> (<see cref="QuietAfter"/> by default), and nothing else explains the silence — no
    /// tool running (its own line says what is happening), no retry (it has a countdown), no question waiting for the user, not
    /// stopping, and not waiting for a free model slot. Null otherwise.</summary>
    public TimeSpan? QuietFor(DateTimeOffset now, TimeSpan? threshold = null)
    {
        if (!Running || Stopping || Retry is not null || RunningTool is not null || PendingGates.Count > 0) return null;
        if (Activity?.StartsWith(ModelSlotActivityPrefix, StringComparison.Ordinal) == true) return null;
        if (LastProgressAt is not { } last) return null;
        var quiet = now - last;
        return quiet >= (threshold ?? QuietAfter) ? quiet : null;
    }

    /// <summary>" · model quiet for 45s" for the working row, or "" while the model isn't quiet.</summary>
    public string QuietSuffix(DateTimeOffset now) => QuietFor(now) is { } quiet ? $" · model quiet for {quiet.FormattedDuration()}" : "";

    /// <summary>Keep the background-agents bar bounded like the pool (<see cref="BackgroundAgents.TrimmedForDisplay"/>): every
    /// running job, and the newest finished ones.</summary>
    private void TrimBackgroundJobs()
    {
        var kept = BackgroundAgents.TrimmedForDisplay(BackgroundJobs.ToList());
        if (kept.Count == BackgroundJobs.Count) return;
        var keep = kept.Select(j => j.Id).ToHashSet(StringComparer.Ordinal);
        for (var i = BackgroundJobs.Count - 1; i >= 0; i--)
        {
            if (!keep.Contains(BackgroundJobs[i].Id)) BackgroundJobs.RemoveAt(i);
        }
    }
}
