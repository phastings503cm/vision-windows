using Vision.Core;

namespace Vision.App.Model;

// MARK: - Credential Manager reads that failed
//
// A key read from Credential Manager is kept for the session (a redraw of the composer costs a dictionary lookup, never a
// Credential Manager call). A read that FAILED — the store refused or errored, which is not the same as "no key saved" — is
// not kept for the session: one bad moment would leave the route keyless until a restart. It is remembered for
// SecretFailureRetry instead, so a store that just said no isn't asked again on every redraw, and then asked again. Saving a
// key, or the PC waking from a long sleep (ForgetSecretFailures), asks again at once. The same rules as Vision for macOS's
// CachedSecretStore.

public sealed partial class AppConfig
{
    /// <summary>How long a Credential Manager read that failed is remembered before the store is asked again.</summary>
    public static readonly TimeSpan SecretFailureRetry = TimeSpan.FromSeconds(30);

    /// <summary>When each target's last read failed. Guarded by <c>_keyLock</c>.</summary>
    private readonly Dictionary<string, DateTimeOffset> _secretFailures = new(StringComparer.Ordinal);

    /// <summary>The clock failed reads are timed on (tests move it).</summary>
    internal Func<DateTimeOffset> SecretClock { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>Read <paramref name="target"/> through the failure memory. Found (or nothing saved) → the value ("" for none),
    /// to be kept for the session. Failed now or within <see cref="SecretFailureRetry"/> → null: "" for the caller, kept for
    /// nobody.</summary>
    private string? ReadSecretRemembered(string target)
    {
        lock (_keyLock)
        {
            if (_secretFailures.TryGetValue(target, out var failedAt))
            {
                if (SecretClock() - failedAt < SecretFailureRetry) return null;
                _secretFailures.Remove(target);
            }
        }
        try
        {
            return SecretStore.Read(target) ?? "";
        }
        catch (Exception error)
        {
            lock (_keyLock) _secretFailures[target] = SecretClock();
            DiagnosticLog.Error(DiagnosticCategory.Persistence, $"Credential Manager read failed for {target}: {error.GetType().Name}");
            return null;
        }
    }

    /// <summary>A write (or a removal) settles what the store holds for <paramref name="target"/>: its failure is forgotten.
    /// The caller holds <c>_keyLock</c>.</summary>
    private void ForgetSecretFailureLocked(string target) => _secretFailures.Remove(target);

    /// <summary>Forget every read that failed, so the next read of each asks Credential Manager again (the PC woke from a long
    /// sleep: the store may answer now).</summary>
    public void ForgetSecretFailures()
    {
        lock (_keyLock) _secretFailures.Clear();
    }

    /// <summary>How many reads are remembered as failed (tests).</summary>
    internal int RememberedSecretFailures
    {
        get
        {
            lock (_keyLock) return _secretFailures.Count;
        }
    }
}
