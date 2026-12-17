using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace Vision.Core;

// MARK: - Backups for the primary
//
// The primary model is wrapped in a failover client: when a request to it fails before anything came back — it
// can't be reached, timed out, refused the key, lost the model, is overloaded or erroring — the same request goes
// to each enabled backup route in turn. A turn that ran on a backup says so in the chat. When every one fails the
// primary's own error surfaces, so the usual retry-with-back-off carries on exactly as before. A reply that has
// started is never moved: half an answer from one model and half from another is worse than a retry. Subagents
// don't use backups (the fleet already moves their tasks between servers), and each backup keeps its own privacy
// shield.

/// <summary>A turn that ran on a backup: who didn't answer, why, and who did.</summary>
public sealed record FailoverNotice(string Primary, string Reason, string Backup)
{
    /// <summary>"Spark didn't answer (server unreachable), so this turn ran on Kimi Code."</summary>
    public string Text => $"{Primary} didn't answer ({Reason}), so this turn ran on {Backup}.";
}

/// <param name="shareKey">Puts this client's memory of the primary's failures in a table every chat shares (the app passes
/// <see cref="ShareKey"/> of the primary): what one chat learns about a dead primary, the others don't each pay for again.
/// Null keeps it to this client.</param>
/// <param name="now">The clock the primary's rest is measured on (tests).</param>
public sealed class FailoverClient(IProviderClient primary, IReadOnlyList<IProviderClient> backups, Action<FailoverNotice>? notice = null,
                                   string? shareKey = null, Func<DateTimeOffset>? now = null)
    : IProviderClient
{
    /// <summary>When the primary last failed: this client's own, or the one every chat on the same primary shares.</summary>
    private readonly FailoverState _state = shareKey is null
        ? new FailoverState(now ?? (static () => DateTimeOffset.UtcNow))
        : FailoverState.Shared(shareKey, now ?? (static () => DateTimeOffset.UtcNow));

    /// <summary>How long the primary is passed over (tried last instead of first) after it failed — so a multi-step turn
    /// doesn't wait for a dead server on every step.</summary>
    public static readonly TimeSpan CoolDown = TimeSpan.FromSeconds(60);

    /// <summary>How long a primary that timed out is passed over. A server that accepts the connection and then says nothing
    /// (a wedged GPU, a worker stuck in prefill) costs the full idle timeout every time it is tried, so it rests much longer
    /// than one that refuses at once and costs nothing to try again.</summary>
    public static readonly TimeSpan TimeoutRest = TimeSpan.FromMinutes(10);

    /// <summary>The share key for a primary route: its identity and its server, so two routes that happen to share a name on
    /// different servers don't share a verdict.</summary>
    public static string ShareKey(ProviderProfile primary) => $"{primary.RouteId}|{primary.BaseUrl.ToLowerInvariant()}";

    /// <summary>Forget what every shared memory learned (tests: a primary one test made fail must not rest in the next).</summary>
    public static void ForgetShared() => FailoverState.ForgetShared();

    /// <summary>How long the primary rests after <paramref name="error"/>: long after a timeout, as long as the server asked
    /// after a throttled reply (or a used-up quota), the usual minute otherwise.</summary>
    internal static TimeSpan Rest(Exception error)
    {
        if (IsTimeout(error)) return TimeoutRest;
        if (RequestRetry.Hint(error) is { } hint) return hint > CoolDown ? hint : CoolDown;
        return CoolDown;
    }

    /// <summary>The server took the request and then said nothing for too long.</summary>
    internal static bool IsTimeout(Exception error) => error switch
    {
        TimeoutException => true,
        LlmException { Kind: LlmErrorKind.Http, StatusCode: 408 or 504 or 524 } => true,
        LlmException { Kind: LlmErrorKind.Connection } connection => connection.Message.Contains("timed out", StringComparison.Ordinal),
        // The stream watchdogs' wording (OpenAI-compatible, Bedrock, Anthropic): the server went quiet.
        LlmException { Kind: LlmErrorKind.Sse } sse => sse.Message.Contains("(no data from", StringComparison.Ordinal),
        _ => false,
    };

    public IProviderClient Primary => primary;
    public IReadOnlyList<IProviderClient> Backups => backups;
    public ProviderProfile Profile => primary.Profile;

    public Task<ModelInfo> ModelInfoAsync(string? model = null, CancellationToken cancellationToken = default) =>
        primary.ModelInfoAsync(model, cancellationToken);

    public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken = default) =>
        primary.ListModelsAsync(cancellationToken);

    /// <summary>A failure another route may not have: the server unreachable or timing out, the key refused (401/403),
    /// the model gone (404), a timeout (408), the limit reached (429), or a server error (5xx). Not a request the
    /// server called wrong (400), a conversation too long for the window, or a Stop.</summary>
    public static bool ShouldFailOver(Exception error)
    {
        switch (error)
        {
            case OperationCanceledException:
                return false;
            case LlmException llm:
                return llm.Kind switch
                {
                    LlmErrorKind.Connection or LlmErrorKind.Sse => true,
                    LlmErrorKind.Http => llm.StatusCode is 401 or 403 or 404 or 408 or 429 or >= 500,
                    _ => false,
                };
            case HttpRequestException or IOException or SocketException or TimeoutException:
                return true;
            default:
                return false;
        }
    }

    public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(LlmRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Exception? primaryError = null;
        Exception? firstFailure = null;
        // The primary first — unless it failed a moment ago (here or in another chat on it), then it goes last.
        var candidates = new List<IProviderClient>(1 + backups.Count);
        var primaryLast = backups.Count > 0 && _state.PrimaryResting;
        if (!primaryLast) candidates.Add(primary);
        candidates.AddRange(backups);
        if (primaryLast) candidates.Add(primary);
        var primaryIndex = primaryLast ? candidates.Count - 1 : 0;
        for (var index = 0; index < candidates.Count; index++)
        {
            var client = candidates[index];
            var isPrimary = index == primaryIndex;
            var attempt = request;
            if (!isPrimary)
            {
                // A backup answers with its own model and settings (the request carries the primary's).
                if (await ServedModelAsync(client, cancellationToken).ConfigureAwait(false) is not { } model) continue;
                attempt = request with { Model = model, Temperature = null, MaxTokens = null };
            }
            var stream = client.StreamAsync(attempt, cancellationToken).GetAsyncEnumerator(cancellationToken);
            var started = false;
            try
            {
                while (true)
                {
                    bool moved;
                    try
                    {
                        moved = await stream.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (Exception error) when (!started && !cancellationToken.IsCancellationRequested && (!isPrimary || ShouldFailOver(error)))
                    {
                        // Nothing came back yet: the next candidate may answer. (A backup that fails in any way is just skipped.)
                        firstFailure ??= error;
                        if (isPrimary)
                        {
                            primaryError = error;
                            // Every chat on this primary passes it over for a while (see Rest).
                            if (backups.Count > 0) _state.PrimaryFailed(error);
                        }
                        break;
                    }
                    if (!moved)
                    {
                        if (!started && isPrimary) _state.PrimaryAnswered();
                        if (!started && !isPrimary) Notify(primaryError ?? _state.LastPrimaryError, client);
                        yield break;
                    }
                    if (!started)
                    {
                        started = true;
                        if (isPrimary) _state.PrimaryAnswered();
                        else Notify(primaryError ?? _state.LastPrimaryError, client);
                    }
                    yield return stream.Current;
                }
            }
            finally
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
            if (isPrimary && backups.Count == 0) break;
        }
        // Everyone failed: the primary's error (from this request, else the one that rested it), so the usual outage handling
        // takes over.
        ExceptionDispatchInfo.Capture(primaryError ?? _state.LastPrimaryError ?? firstFailure ?? LlmException.NoModel()).Throw();
    }

    private void Notify(Exception? primaryError, IProviderClient backup)
    {
        try
        {
            notice?.Invoke(new FailoverNotice(Label(primary.Profile), primaryError is null ? "it failed a moment ago" : RequestRetry.Reason(primaryError),
                Label(backup.Profile)));
        }
        catch (Exception)
        {
            // The notice is a courtesy; the reply matters more.
        }
    }

    private static string Label(ProviderProfile profile) => profile.Name.Length > 0 ? profile.Name : profile.Model;

    /// <summary>The model a backup serves right now: a self-hosted server is asked (a Spark may have switched models; one
    /// that doesn't answer is skipped quickly); anything else serves its configured model.</summary>
    private static async Task<string?> ServedModelAsync(IProviderClient client, CancellationToken cancellationToken)
    {
        var profile = client.Profile;
        if (profile.Kind == ProviderKind.Bedrock || !profile.IsSelfHosted) return profile.Model;
        try
        {
            var info = await client.ModelInfoAsync(null, cancellationToken).ConfigureAwait(false);
            if (info.Served.Count == 0) return null;
            return info.Id.Length > 0 ? info.Id : profile.Model;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
}

/// <summary>When the primary last failed, shared by every request through one <see cref="FailoverClient"/> — or, with a share
/// key, by every chat whose main model is that primary.</summary>
internal sealed class FailoverState(Func<DateTimeOffset> now)
{
    private readonly Lock _lock = new();
    private DateTimeOffset? _failedAt;
    private TimeSpan _restFor = FailoverClient.CoolDown;
    private Exception? _error;

    private static readonly Lock TableLock = new();
    private static readonly Dictionary<string, FailoverState> Table = new(StringComparer.Ordinal);

    /// <summary>The state every client with this share key uses. Few keys exist (one per primary route ever used), so the
    /// table is never pruned.</summary>
    public static FailoverState Shared(string key, Func<DateTimeOffset> now)
    {
        lock (TableLock)
        {
            if (!Table.TryGetValue(key, out var state)) Table[key] = state = new FailoverState(now);
            return state;
        }
    }

    public static void ForgetShared()
    {
        lock (TableLock) Table.Clear();
    }

    /// <summary>The primary failed recently enough that it should be tried last (see <see cref="FailoverClient.Rest"/>).</summary>
    public bool PrimaryResting
    {
        get
        {
            lock (_lock) return _failedAt is { } at && now() - at < _restFor;
        }
    }

    /// <summary>Why the primary last failed (null once it answered again).</summary>
    public Exception? LastPrimaryError
    {
        get
        {
            lock (_lock) return _error;
        }
    }

    public void PrimaryFailed(Exception error)
    {
        var rest = FailoverClient.Rest(error);
        lock (_lock)
        {
            _failedAt = now();
            _restFor = rest;
            _error = error;
        }
    }

    public void PrimaryAnswered()
    {
        lock (_lock)
        {
            _failedAt = null;
            _restFor = FailoverClient.CoolDown;
            _error = null;
        }
    }
}
