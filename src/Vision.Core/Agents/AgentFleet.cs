using System.Net.Sockets;

namespace Vision.Core;

// MARK: - The fleet
//
// Every chat's own model is the *primary* for its subagents: the main agent talks to it. The routes the person enlisted
// for subagents are *workers*, shared by every chat: subagents run on them, so a fan-out of tasks spreads across machines
// instead of queueing on one. The fleet hands out leases on servers — the one the primary picked when it named one (waited
// for up to 2 minutes), else the least loaded worker, with the chat's own model only as overflow — and steers away from a
// server that has just failed. Which workers a chat may use is its pool (SubagentPool); where one task goes is one pure
// decision (SubagentPlacement). A task marked sensitive goes only to a private server (the user's own hardware, Guardian,
// Bedrock in their account), never to an online service.
//
// Whether subagents may run on a server at all is the user's choice, per provider ("Allow subagents"). One that may not take
// them stays in the list, so the UI can show it, but is never leased; with none that may, a task is told subagents are off.
//
// It also keeps the subagents from getting in the way of each other and of the chats they work for (Vision for macOS 0.26):
//   - A server that says "slow down" (RouteCooldown) gets no new subagent until it has rested. Then it gets half as many as
//     before, and one more again for every task it finishes and every minute it stays quiet.
//   - Tasks that wait for a slot are parked in one line, and a freed slot is handed to one of them: to the chat with the fewest
//     subagents at work on that server, then to the one that came first. A chat that fans out into twenty tasks doesn't keep
//     another chat's single one waiting for all of them.

/// <summary>Where one subagent runs: the server's client and model, its context window, and — when they differ
/// from the parent's — the settings of that server's route (null = inherit the parent's).</summary>
public sealed record FleetTarget(ILlmClient Client, string Model, int? ContextWindow = null)
{
    public bool? Vision { get; init; }
    public double? Temperature { get; init; }
    public int? MaxOutputTokens { get; init; }
    /// <summary>The target is another route's server, with settings of its own: its temperature, output limit and thinking
    /// level are that route's (null = that provider's default), never the parent chat's. A Kimi or GLM worker must not be
    /// sent the temperature, max_tokens or reasoning effort the main model's route was set up with — a server that rejects
    /// them answers 400 and the subagent quietly ends up somewhere else. False (the primary): the parent's, as before.</summary>
    public bool OwnSettings { get; init; }
    /// <summary>The thinking level for this target when it has <see cref="OwnSettings"/> (null = the route's own default).</summary>
    public ThinkingLevel? Thinking { get; init; }
    /// <summary>An engine of its own works the task instead of Vision's (Claude Code: one `claude -p` job in the chat's
    /// folder); null = Vision's engine on <see cref="Client"/>.</summary>
    public IExternalSubagent? External { get; init; }
}

/// <summary>One model server as the fleet sees it.</summary>
public sealed class FleetServer
{
    /// <summary>Stable identity (the route id).</summary>
    public required string Id { get; init; }
    /// <summary>What the user calls it ("spark-2"); shown next to a subagent that ran on it.</summary>
    public required string Label { get; init; }
    /// <summary>The server the main agent talks to.</summary>
    public bool IsPrimary { get; init; }
    /// <summary>May see sensitive data unmasked (see <see cref="ProviderProfile.IsPrivateRoute"/>): a sensitive task runs
    /// only on such a server.</summary>
    public bool IsPrivate { get; init; }
    /// <summary>Its plan's terms allow only interactive use (see <see cref="ProviderProfile.IsInteractiveOnly"/>): unattended
    /// work — a chat's task list, a /goal carrying on by itself — never runs on it.</summary>
    public bool InteractiveOnly { get; init; }
    /// <summary>How many subagents may work on it at once.</summary>
    public int MaxParallel { get; init; } = 2;
    /// <summary>Probe the server and return its client. Throws if it can't be reached.</summary>
    public required Func<CancellationToken, Task<FleetTarget>> Resolve { get; init; }
    /// <summary>What the main agent calls it in the <c>server</c> argument ("dgx-spark"; "primary" for a chat's own model).</summary>
    public string? Handle { get; init; }
    /// <summary>What counts as its machine (see <see cref="SubagentPool.Machine(SubagentRouteFacts)"/>).</summary>
    public string? Machine { get; init; }
    /// <summary>Its route kind, in the pool's words ("openai-compatible", "claude-code", …).</summary>
    public string? Kind { get; init; }
    /// <summary>A chat's own model, standing in as the primary for that chat's subagents.</summary>
    public bool IsHome { get; init; }
    /// <summary>The user allows subagents on it (<see cref="ProviderSubagents.AllowsSubagents"/>). False: it is listed, never
    /// leased.</summary>
    public bool TakesSubagents { get; init; } = true;
    /// <summary>The route's key in <see cref="RouteCooldown"/>: while that rests, the server gets no new subagent. Null = it has
    /// none.</summary>
    public string? CooldownKey { get; init; }
}

public sealed record FleetStatus(string Id, string Label, bool IsPrimary, int InFlight, int MaxParallel,
                                 bool Healthy, DateTimeOffset? UnhealthyUntil, int Completed, int Failed)
{
    /// <summary>"primary" (a configured primary), "worker" (a subagent server) or "home" (a chat's own model, listed while
    /// its subagents run on it).</summary>
    public string Role { get; init; } = IsPrimary ? "primary" : "worker";
    /// <summary>What the main agent calls it ("dgx-spark", "primary").</summary>
    public string? Handle { get; init; }
    public bool IsHome => Role == "home";
    /// <summary>The user allows subagents on it.</summary>
    public bool TakesSubagents { get; init; } = true;
    /// <summary>How many subagents it gets at once right now (null = <see cref="MaxParallel"/>).</summary>
    public int? Limit { get; init; }
    /// <summary>How many subagents it gets at once right now: <see cref="MaxParallel"/>, or fewer for a while after it said to
    /// slow down.</summary>
    public int CurrentLimit => Limit ?? MaxParallel;
    /// <summary>Until when it gets no new subagent because it said to slow down; null while it isn't resting.</summary>
    public DateTimeOffset? RestingUntil { get; init; }
}

/// <summary>One task asking the fleet for a server.</summary>
public sealed record FleetRequest
{
    /// <summary>The server the main agent picked with <c>server</c> (its id — the home's for "primary"); waited for up to
    /// <see cref="AgentFleet.PinWait"/> when busy, then only a preference.</summary>
    public string? Pinned { get; init; }
    /// <summary>An agent file's soft preference (matched against names, ids and handles).</summary>
    public string? Preferred { get; init; }
    /// <summary>It needs sensitive data: private servers only.</summary>
    public bool Sensitive { get; init; }
    /// <summary>A queue task or a /goal: no server whose plan allows interactive use only.</summary>
    public bool Unattended { get; init; }
    /// <summary>The asking chat's own server, which stands in for the primary.</summary>
    public FleetServer? Home { get; init; }
    /// <summary>The ids of the configured servers this chat may use besides its home (null = every one).</summary>
    public IReadOnlySet<string>? Pool { get; init; }
    /// <summary>The asking chat is Sensitive: a server that only sees it masked gets no pictures (the shield can't check them).</summary>
    public bool SensitiveChat { get; init; }
    /// <summary>The chat the task is for: a freed slot goes to the waiting chat with the fewest subagents at work on that server,
    /// then to the task that has waited longest (tasks without an owner count as one chat's).</summary>
    public string? Owner { get; init; }
}

/// <summary>A subagent server that can't take work until a known time (a Claude plan's usage limit): a server fault, and the
/// fleet keeps work off it until <see cref="Until"/> (else <see cref="AgentFleet.UsageLimitPause"/>).</summary>
public sealed class SubagentServerPausedException(string message, DateTimeOffset? until) : Exception(message)
{
    public DateTimeOffset? Until { get; } = until;
}

/// <summary>No configured server can take the task: none answered, or none may.</summary>
public class FleetUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Unattended work, and every server that could take it is for interactive use only.</summary>
public sealed class NoUnattendedServerException() : FleetUnavailableException(Text)
{
    /// <summary>What the model is told.</summary>
    public const string Text = "The model servers that could take this task are for interactive use only under their plans' terms, so unattended work can't run there. Do it yourself.";
}

/// <summary>A sensitive task, and no private server to run it on.</summary>
public sealed class NoPrivateServerException(Exception? inner = null) : FleetUnavailableException(Text, inner)
{
    /// <summary>What the model is told.</summary>
    public const string Text = "No private server is free for a sensitive task. Do it yourself, or rewrite it without the sensitive details and try again.";
}

/// <summary>A slot on one server. Dispose it when the work is over; call <see cref="Fail"/> first if the
/// server itself was the problem, so the next task goes elsewhere.</summary>
public sealed class FleetLease : IDisposable
{
    private readonly AgentFleet _fleet;
    /// <summary>Whose subagent it is (see <see cref="FleetRequest.Owner"/>).</summary>
    private readonly string _owner;
    private int _released;
    private bool _failed;
    private bool _abandoned;

    internal FleetLease(AgentFleet fleet, FleetServer server, FleetTarget target, IReadOnlyList<string>? skipped = null,
                        PlacementReason? reason = null, string? note = null, string? owner = null)
    {
        _fleet = fleet;
        _owner = owner ?? "";
        Server = server;
        Target = target;
        Skipped = skipped ?? [];
        Reason = reason;
        Note = note;
    }

    public FleetServer Server { get; }
    public FleetTarget Target { get; }
    public string Label => Server.Label;
    /// <summary>What the main agent calls the server ("dgx-spark", "primary").</summary>
    public string Handle => Server.Handle ?? Server.Label;
    /// <summary>Why it runs here (see <see cref="SubagentPlacement"/>).</summary>
    public PlacementReason? Reason { get; }
    /// <summary>What a fallback is about ("spark-2 stayed busy for 2 minutes").</summary>
    public string? Note { get; }
    /// <summary>Servers tried first that couldn't take the work, and why ("DGX Spark: didn't answer") — so the person can
    /// see why a subagent runs where it does.</summary>
    public IReadOnlyList<string> Skipped { get; }

    /// <summary>The server misbehaved (unreachable, overloaded, erroring): keep new work away from it for a while. One that says
    /// to slow down also halves how many subagents it gets.</summary>
    public void Fail(Exception error)
    {
        _failed = true;
        _fleet.MarkFailed(Server.Id, error);
    }

    /// <summary>The work was stopped rather than finished or failed: free the slot without counting a success (which
    /// would also clear a blacklisting the server earned).</summary>
    public void Abandon() => _abandoned = true;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0) _fleet.Release(Server.Id, _owner, _failed, counted: !_abandoned);
    }
}

/// <summary>Thread-safe; one per app, shared by every chat so two chats can't both fill the same Spark.
///
/// How the lock is used: every change to the state, and every look at it, happens under it; what follows from a change — a
/// parked task answered, <see cref="Changed"/> raised — happens after it is dropped. Methods whose name ends in <c>Locked</c>
/// are called with it held. The cool-down's own lock may be taken inside this one, never the other way round: it tells the
/// fleet about a hold after dropping its lock.</summary>
public sealed class AgentFleet
{
    private sealed class State
    {
        public int InFlight;
        public int Completed;
        public int Failed;
        public DateTimeOffset? UnhealthyUntil;
        public string? LastError;
        /// <summary>How many of <see cref="InFlight"/> belong to each owner, for sharing the slots fairly.</summary>
        public readonly Dictionary<string, int> Owners = new(StringComparer.Ordinal);
        /// <summary>How many subagents it gets while it is eased back in after "slow down" (before the quiet minutes since
        /// <see cref="QuietSince"/> are added, see <see cref="LimitLocked"/>); null = as many as it is set to.</summary>
        public int? Reduced;
        /// <summary>The quiet minutes that give the limit back are counted from here.</summary>
        public DateTimeOffset? QuietSince;
        /// <summary>Until then, another "slow down" is the same one again, heard by another task, and doesn't halve twice.</summary>
        public DateTimeOffset? SlowUntil;
    }

    /// <summary>One task waiting for a slot. It keeps its ticket, and so its place in line, when a server it was given doesn't
    /// answer and it needs another.</summary>
    private sealed class Parked
    {
        public required long Ticket { get; init; }
        public required FleetRequest Request { get; init; }
        /// <summary>Until when a busy pinned server is waited for.</summary>
        public DateTimeOffset? Deadline { get; init; }
        /// <summary>The servers that didn't answer when it was about to run there.</summary>
        public HashSet<string> Tried { get; } = new(StringComparer.Ordinal);
        /// <summary>The last one's error.</summary>
        public Exception? LastError { get; set; }
        public TaskCompletionSource<Grant> Answer { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Owner => Request.Owner ?? "";
    }

    private sealed record Grant(FleetServer Server, PlacementReason Reason, string? Note);

    private readonly Lock _lock = new();
    private readonly TimeProvider _clock;
    private readonly RouteCooldown _cooldown;
    private List<FleetServer> _servers = [];
    private readonly Dictionary<string, State> _states = new(StringComparer.Ordinal);
    private readonly List<Parked> _parked = [];
    private long _lastTicket;
    /// <summary>Chats' own servers with subagents on them right now (for the status list).</summary>
    private readonly Dictionary<string, FleetServer> _homes = new(StringComparer.Ordinal);
    private bool _primaryTakesOverflow = true;
    /// <summary>Looks at the line again when a wait ends with nothing else to say so; one for all that wait.</summary>
    private CancellationTokenSource? _timer;
    private DateTimeOffset? _timerDue;

    /// <summary>A quiet stretch this long gives a server that said to slow down one more subagent back.</summary>
    public static readonly TimeSpan QuietStretch = TimeSpan.FromSeconds(60);

    /// <summary><paramref name="clock"/> is injectable so a test can move past a blacklisting without waiting a minute, and
    /// <paramref name="cooldown"/> so it has one to itself.</summary>
    public AgentFleet(TimeProvider? clock = null, RouteCooldown? cooldown = null)
    {
        _clock = clock ?? TimeProvider.System;
        _cooldown = cooldown ?? RouteCooldown.Shared;
        // A fleet nobody holds any more must not stay alive for the cool-down's sake.
        var self = new WeakReference<AgentFleet>(this);
        _cooldown.Observe(key =>
        {
            if (!self.TryGetTarget(out var fleet)) return false;
            fleet.RouteRests(key);
            return true;
        });
    }

    /// <summary>A server that just failed is left alone this long (unless every server is down).</summary>
    public TimeSpan UnhealthyFor { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>How long a busy server the main agent picked is waited for (2 minutes; tests shorten it).</summary>
    public TimeSpan PinWait { get; set; } = SubagentPlacement.PinWait;

    /// <summary>The timer re-reads the clock at least this often, which is also what notices, soon after the PC wakes, that a
    /// wait ended while it slept (a sleeping timer stands still meanwhile). Tests with a clock of their own shorten it.</summary>
    public TimeSpan Nap { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>A Claude plan's usage limit with no reset time keeps Claude Code off this long.</summary>
    public static readonly TimeSpan UsageLimitPause = TimeSpan.FromMinutes(15);

    /// <summary>What a task is told when the user allows subagents on no provider (the same words as the Mac).</summary>
    public const string SubagentsOff =
        "Subagents are off: no model provider here allows them. Do the work yourself. The user can switch them on with “Allow subagents” on a provider in Settings › AI Models.";

    /// <summary>When every worker is busy, let subagents run on the primary too (a vLLM server batches
    /// requests, so this is usually a gain). False keeps the primary free for the main agent.</summary>
    public bool UsePrimaryWhenWorkersBusy
    {
        get
        {
            lock (_lock) return _primaryTakesOverflow;
        }
        set => Update(() => _primaryTakesOverflow = value);
    }

    /// <summary>Raised (on any thread, never with the fleet's lock held) when a lease is granted or released, a server fails or
    /// says to slow down, or the set changes.</summary>
    public event Action? Changed;

    // (A listener's problem is not the fleet's: a slot must never be lost to one.)
    private void RaiseChanged() => Listeners.Raise(Changed);

    private DateTimeOffset Now => _clock.GetUtcNow();

    /// <summary>Every configured server, also the ones that take no subagents.</summary>
    public IReadOnlyList<FleetServer> Servers
    {
        get
        {
            lock (_lock) return [.. _servers];
        }
    }

    /// <summary>Whether a configured server besides a primary takes subagents.</summary>
    public bool HasWorkers
    {
        get
        {
            lock (_lock) return _servers.Any(s => !s.IsPrimary && s.TakesSubagents);
        }
    }

    /// <summary>How many subagents can be at work at once over the configured servers that take them (when none is resting).</summary>
    public int Capacity
    {
        get
        {
            lock (_lock) return _servers.Where(s => s.TakesSubagents).Sum(s => Math.Max(1, s.MaxParallel));
        }
    }

    /// <summary>How many tasks wait for a slot, for tests and diagnostics.</summary>
    internal int Waiting
    {
        get
        {
            lock (_lock) return _parked.Count;
        }
    }

    /// <summary>Replace the set of servers (Settings changed, the route was switched). Work already leased
    /// carries on; counters of servers that stay are kept.</summary>
    public void Configure(IEnumerable<FleetServer> servers)
    {
        var list = servers.ToList();
        Update(() =>
        {
            _servers = list;
            foreach (var server in _servers) _states.TryAdd(server.Id, new State());
            foreach (var gone in _states.Keys.Where(id => _servers.All(s => s.Id != id)).ToList())
            {
                if (_states[gone].InFlight != 0) continue;
                _states.Remove(gone);
                _homes.Remove(gone);
            }
            // One may have been resting before it was added here.
            var now = Now;
            foreach (var server in _servers) NoteHoldLocked(server, now);
        });
        RaiseChanged();
    }

    /// <summary>Every configured server, then each chat's own server that has subagents on it now (role "home").</summary>
    public IReadOnlyList<FleetStatus> Snapshot()
    {
        lock (_lock)
        {
            var now = Now;
            FleetStatus Status(FleetServer s, string? role)
            {
                var state = _states.GetValueOrDefault(s.Id) ?? new State();
                return new FleetStatus(s.Id, s.Label, s.IsPrimary || role == "home", state.InFlight, s.MaxParallel, IsHealthyLocked(state, now),
                    state.UnhealthyUntil > now ? state.UnhealthyUntil : null, state.Completed, state.Failed)
                {
                    Role = role ?? (s.IsPrimary ? "primary" : "worker"),
                    Handle = s.Handle,
                    TakesSubagents = s.TakesSubagents,
                    Limit = LimitLocked(s, now),
                    RestingUntil = RestingUntilLocked(s, now),
                };
            }
            var list = _servers.Select(s => Status(s, null)).ToList();
            foreach (var home in _homes.Values.OrderBy(h => h.Label, StringComparer.CurrentCultureIgnoreCase))
            {
                if (_servers.Any(s => s.Id == home.Id) || (_states.GetValueOrDefault(home.Id)?.InFlight ?? 0) == 0) continue;
                list.Add(Status(home, "home"));
            }
            return list;
        }
    }

    /// <summary>How busy each of a chat's pool entries is now, keyed by entry id — for <see cref="SubagentPool.LoadLine"/>. The
    /// chat's own model is <paramref name="home"/> (its count is shared with the same route serving other chats as a worker).</summary>
    public IReadOnlyDictionary<string, SubagentPool.Load> Loads(SubagentPool pool, FleetServer? home)
    {
        lock (_lock)
        {
            var now = Now;
            var loads = new Dictionary<string, SubagentPool.Load>(StringComparer.Ordinal);
            foreach (var entry in pool.Entries)
            {
                var id = entry.IsPrimary ? home?.Id ?? entry.RouteId : entry.RouteId;
                var state = _states.GetValueOrDefault(id) ?? new State();
                var until = state.UnhealthyUntil is { } u && u > now ? u : (DateTimeOffset?)null;
                loads[entry.Id] = new SubagentPool.Load(state.InFlight, until is null, until is { } back ? (back - now).TotalSeconds : null);
            }
            return loads;
        }
    }

    /// <summary>How many servers one request may choose between (its home included).</summary>
    public int ChoiceCount(FleetServer? home, IReadOnlySet<string>? pool)
    {
        lock (_lock) return ServersLocked(home, pool).Count;
    }

    /// <summary>How many servers may take a task like this — the ones that take subagents, without those for interactive use
    /// only when it is unattended, and only private ones for a sensitive task. With one there is nowhere to move it to when that
    /// fails.</summary>
    public int ChoiceCount(FleetServer? home, IReadOnlySet<string>? pool, bool sensitive, bool unattended)
    {
        lock (_lock)
        {
            var servers = ServersLocked(home, pool).Where(s => !(unattended && s.InteractiveOnly)).ToList();
            if (!sensitive) return servers.Count;
            var workersExist = servers.Any(s => !s.IsPrimary);
            return servers.Count(s => s.IsPrivate && (!s.IsPrimary || _primaryTakesOverflow || !workersExist));
        }
    }

    /// <summary>When every server a request like this could use rests because it said to slow down: until when the first of them
    /// rests (so a task that waits can say so, or it looks stuck). Null while one of them doesn't, or there is none.</summary>
    public DateTimeOffset? AllRestUntil(FleetServer? home, IReadOnlySet<string>? pool)
    {
        lock (_lock)
        {
            var now = Now;
            var servers = ServersLocked(home, pool);
            if (servers.Count == 0) return null;
            DateTimeOffset? first = null;
            foreach (var server in servers)
            {
                if (RestingUntilLocked(server, now) is not { } until) return null;
                if (first is null || until < first) first = until;
            }
            return first;
        }
    }

    /// <summary>Wait for a free slot on a suitable server and lease it. <paramref name="preferred"/> names a
    /// server the caller would like (matched against the label, id and handle); it is a preference, not a demand.
    /// A <paramref name="sensitive"/> task goes only to a private server: a private worker, or the primary when it is
    /// private and may take subagents (always, when there are no workers at all).
    /// Throws <see cref="FleetUnavailableException"/> when no server can be reached, and
    /// <see cref="NoPrivateServerException"/> when a sensitive task has no private server to go to. <paramref name="unattended"/>
    /// work (a chat's task list, a /goal carrying on by itself) never goes to a server whose plan allows only interactive use.</summary>
    /// <param name="home">The asking chat's own server: it stands in for the configured primary, so a chat's subagents fall back
    /// to the model that chat uses — never to the one another chat picked (the workers are shared). Null = the configured
    /// primary.</param>
    public Task<FleetLease> AcquireAsync(string? preferred, CancellationToken cancellationToken, bool sensitive = false, bool unattended = false,
                                         FleetServer? home = null) =>
        AcquireAsync(new FleetRequest { Preferred = preferred, Sensitive = sensitive, Unattended = unattended, Home = home }, cancellationToken);

    /// <summary>Lease a server for one task (see <see cref="SubagentPlacement"/> for the order). Only servers the user allows
    /// subagents on are considered. A server the main agent picked (<see cref="FleetRequest.Pinned"/>) is waited for up to
    /// <see cref="PinWait"/> when busy; after that, or when it can't take the task, another server runs it and the lease's
    /// <see cref="FleetLease.Note"/> says why. A server that said to slow down gets no task until it has rested; when every one
    /// that could take it rests, this waits. A freed slot goes to the waiting chat with the fewest subagents at work on that
    /// server (<see cref="FleetRequest.Owner"/>), then to the task that came first. Throws <see cref="FleetUnavailableException"/>
    /// when no server can take it (or none takes subagents), and <see cref="OperationCanceledException"/> when the task is
    /// cancelled while it waits (a lease already being resolved is given back).</summary>
    public async Task<FleetLease> AcquireAsync(FleetRequest? request, CancellationToken cancellationToken)
    {
        // (AcquireAsync(null, ct) reads as "no preference" whichever overload it binds to.)
        request ??= new FleetRequest();
        long ticket;
        lock (_lock) ticket = ++_lastTicket;
        var parked = new Parked
        {
            Ticket = ticket,
            Request = request,
            Deadline = request.Pinned is null ? null : Now + PinWait,
        };
        var skipped = new List<string>();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var grant = await PlaceAsync(parked, cancellationToken).ConfigureAwait(false);
            var chosen = grant.Server;
            RaiseChanged();
            try
            {
                // Stopped just as it was given the slot: no need to ask the server anything.
                cancellationToken.ThrowIfCancellationRequested();
                var target = await chosen.Resolve(cancellationToken).ConfigureAwait(false);
                // A Sensitive chat sends a server that only sees it masked no pictures: the shield can't check them.
                if (request.SensitiveChat && !chosen.IsPrivate) target = target with { Vision = false };
                return new FleetLease(this, chosen, target, skipped.ToList(), grant.Reason, grant.Note, parked.Owner);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Release(chosen.Id, parked.Owner, failed: false, counted: false);
                throw;
            }
            catch (Exception error)
            {
                // Couldn't reach it: note that, free the slot, and try the next server. One that rests since isn't crossed off:
                // it is waited for like any other that rests.
                parked.LastError = error;
                skipped.Add($"{chosen.Label}: {TextUtil.Prefix(error.Message, 140)}");
                if (!IsResting(chosen)) parked.Tried.Add(chosen.Id);
                MarkFailed(chosen.Id, error);
                Release(chosen.Id, parked.Owner, failed: true);
            }
        }
    }

    /// <summary>Wait in line for a server with a slot for this task. The slot is already counted as taken when this returns.</summary>
    private async Task<Grant> PlaceAsync(Parked parked, CancellationToken cancellationToken)
    {
        List<Action> answers;
        lock (_lock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            parked.Answer = new TaskCompletionSource<Grant>(TaskCreationOptions.RunContinuationsAsynchronously);
            // A chat's own server is no configured one: it may have been told to slow down (by the chat's own request) before any
            // of its subagents came along, which the fleet didn't hear of then. It is eased off like a configured one would be.
            if (parked.Request.Home is { TakesSubagents: true } home && ServersLocked(home, parked.Request.Pool).LastOrDefault() is { IsHome: true } own)
                NoteHoldLocked(own, Now);
            _parked.Add(parked);
            answers = SettleLocked();
        }
        Send(answers);
        // A cancel that lands before this registers runs at once and finds the task in line (or already answered).
        using var registration = cancellationToken.Register(() => Withdraw(parked, cancellationToken));
        return await parked.Answer.Task.ConfigureAwait(false);
    }

    /// <summary>A stopped task leaves the line. Not in line any more: it was given a slot already, which the caller gives back.</summary>
    private void Withdraw(Parked parked, CancellationToken cancellationToken)
    {
        var removed = false;
        Update(() => removed = _parked.Remove(parked));
        if (removed) parked.Answer.TrySetCanceled(cancellationToken);
    }

    /// <summary>Make a change to the state, hand out the slots it freed, and answer the tasks that got one (or that can't get one
    /// any more) once the lock is dropped.</summary>
    private void Update(Action change)
    {
        List<Action> answers;
        lock (_lock)
        {
            change();
            answers = SettleLocked();
        }
        Send(answers);
    }

    private static void Send(List<Action> answers)
    {
        foreach (var answer in answers) answer();
    }

    /// <summary>Hand every slot that is free to a waiting task that may use it, fail the tasks that wait for something that can't
    /// come any more, and have the timer look again when the next wait ends. Called after every change, so nobody has to be woken
    /// to find out whether there is something for them.</summary>
    private List<Action> SettleLocked()
    {
        var answers = new List<Action>();
        if (_parked.Count == 0)
        {
            SetTimerLocked(null);
            return answers;
        }
        var now = Now;
        DateTimeOffset? soonest = null;
        while (true)
        {
            soonest = null;
            (Parked Task, FleetServer Server, SubagentPlacement.Decision.Run Run, int Working)? best = null;
            foreach (var one in _parked.ToList())
            {
                var (decision, servers) = DecideLocked(one, now);
                switch (decision)
                {
                    case SubagentPlacement.Decision.Unavailable unavailable:
                        _parked.Remove(one);
                        var failure = Failure(unavailable.Message, one.LastError);
                        answers.Add(() => one.Answer.TrySetException(failure));
                        break;
                    case SubagentPlacement.Decision.Run run:
                        var server = servers.First(s => s.Id == run.Id);
                        var working = _states.GetValueOrDefault(server.Id)?.Owners.GetValueOrDefault(one.Owner) ?? 0;
                        // The chat with the fewest at work on that server, then the one that has waited longest.
                        if (best is { } current && (current.Working < working || (current.Working == working && current.Task.Ticket < one.Ticket))) break;
                        best = (one, server, run, working);
                        break;
                    case SubagentPlacement.Decision.Wait wait:
                        if (wait.Until is { } until && until > now && (soonest is null || until < soonest)) soonest = until;
                        break;
                }
            }
            if (best is not { } chosen) break;
            _parked.Remove(chosen.Task);
            var state = StateLocked(chosen.Server.Id);
            state.InFlight++;
            state.Owners[chosen.Task.Owner] = state.Owners.GetValueOrDefault(chosen.Task.Owner) + 1;
            if (chosen.Server.IsHome || chosen.Server.Id == chosen.Task.Request.Home?.Id) _homes[chosen.Server.Id] = chosen.Server;
            var grant = new Grant(chosen.Server, chosen.Run.Reason, chosen.Run.Note);
            var answer = chosen.Task.Answer;
            answers.Add(() => answer.TrySetResult(grant));
        }
        SetTimerLocked(NextLookLocked(soonest, now));
        return answers;
    }

    /// <summary>Where one waiting task may run now, as the placement decides it, and the servers it chose from.</summary>
    private (SubagentPlacement.Decision Decision, List<FleetServer> Servers) DecideLocked(Parked parked, DateTimeOffset now)
    {
        var request = parked.Request;
        var servers = ServersLocked(request.Home, request.Pool);
        if (servers.Count == 0)
        {
            // Nothing to wait for: every server it could use is one the user allows no subagents on, or there is none.
            var refused = request.Home is { TakesSubagents: false } || _servers.Any(s => !s.TakesSubagents);
            return (new SubagentPlacement.Decision.Unavailable(refused ? SubagentsOff : SubagentPlacement.NoServer), servers);
        }
        var candidates = servers.Select(server =>
        {
            var state = _states.GetValueOrDefault(server.Id);
            return new SubagentPlacement.Candidate
            {
                Id = server.Id, Handle = server.Handle ?? server.Label, Label = server.Label, IsPrimary = server.IsPrimary,
                IsPrivate = server.IsPrivate, InteractiveOnly = server.InteractiveOnly, InFlight = state?.InFlight ?? 0,
                Parallel = LimitLocked(server, now), HealthyAt = state?.UnhealthyUntil, Error = state?.LastError,
                RestingUntil = RestingUntilLocked(server, now),
            };
        }).ToList();
        var decision = SubagentPlacement.Choose(new SubagentPlacement.Request
        {
            Pinned = request.Pinned, AgentFile = request.Preferred, Sensitive = request.Sensitive, Unattended = request.Unattended,
            PinDeadline = parked.Deadline, Tried = parked.Tried, Overflow = _primaryTakesOverflow, LastError = parked.LastError?.Message,
            PinWait = PinWait,
        }, candidates, now);
        return (decision, servers);
    }

    private static FleetUnavailableException Failure(string message, Exception? lastError) => message switch
    {
        NoPrivateServerException.Text => new NoPrivateServerException(lastError),
        NoUnattendedServerException.Text => new NoUnattendedServerException(),
        _ => new FleetUnavailableException(message, lastError),
    };

    // MARK: Looking again

    /// <summary>When something changes for a waiting task with nothing else to say so: a wait the placement named ends (a pinned
    /// server's deadline, a server trusted again, a rest over), or a server gets one more subagent after a quiet minute. Null
    /// when only a release helps.</summary>
    private DateTimeOffset? NextLookLocked(DateTimeOffset? soonest, DateTimeOffset now)
    {
        var next = soonest;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var one in _parked)
        {
            foreach (var server in ServersLocked(one.Request.Home, one.Request.Pool))
            {
                if (one.Tried.Contains(server.Id) || !seen.Add(server.Id)) continue;
                if (NextRaiseLocked(server, now) is { } raise && raise > now && (next is null || raise < next)) next = raise;
            }
        }
        return next;
    }

    /// <summary>Have the line looked at again at <paramref name="due"/> (null = no need).</summary>
    private void SetTimerLocked(DateTimeOffset? due)
    {
        if (due == _timerDue) return;
        _timer?.Cancel();
        _timer = null;
        _timerDue = due;
        if (due is not { } when) return;
        var stop = new CancellationTokenSource();
        _timer = stop;
        var nap = Nap > TimeSpan.Zero ? Nap : TimeSpan.FromSeconds(10);
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var left = when - Now;
                    if (left <= TimeSpan.Zero) break;
                    var rest = left < nap ? left : nap;
                    await Task.Delay(rest < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : rest, stop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            LookAgain(when);
        });
    }

    private void LookAgain(DateTimeOffset due) => Update(() =>
    {
        // This one has gone off; if there is more to wait for, the look sets the next.
        if (_timerDue != due) return;
        _timer = null;
        _timerDue = null;
    });

    // MARK: Matching and faults

    /// <summary>Whether <paramref name="server"/> is the one a preference names (its label, route id or handle contains it, any
    /// case) — how an agent file's <c>server:</c> line picks a server.</summary>
    public static bool Matches(FleetServer server, string preferred)
    {
        var wanted = preferred.Trim();
        return wanted.Length > 0 && (server.Label.Contains(wanted, StringComparison.OrdinalIgnoreCase)
                                     || server.Id.Contains(wanted, StringComparison.OrdinalIgnoreCase)
                                     || server.Handle?.Contains(wanted, StringComparison.OrdinalIgnoreCase) == true);
    }

    /// <summary>A worker counts as reachable only if it lists its models — true for a server you run yourself (a Spark that is
    /// down or swapping lists nothing). A hosted API (Kimi, Z.ai, OpenRouter…) is trusted with its configured model instead:
    /// some plans' keys can't list models, and treating that as "down" sent every subagent to the main model without a word.</summary>
    public static bool WorkerNeedsModelList(ProviderProfile route) => route.IsSelfHosted || string.IsNullOrWhiteSpace(route.Model);

    /// <summary>Whether <paramref name="error"/> is the server's fault rather than the request's — the kind
    /// of failure another server might not have.</summary>
    public static bool IsServerFault(Exception error)
    {
        if (error is OperationCanceledException) return false;
        // A worker that can't take work for now (a Claude plan's usage limit).
        if (error is SubagentServerPausedException) return true;
        // Claude Code that isn't there, isn't signed in, is out of its plan's usage, is too old for a flag or won't run in this
        // folder: another server can do the task. A task that failed on its own would fail anywhere.
        if (error is ClaudeCodeException claude)
            return claude.Failure.Kind is ClaudeCodeFailureKind.NotSignedIn or ClaudeCodeFailureKind.RateLimited or ClaudeCodeFailureKind.UnknownOption
                or ClaudeCodeFailureKind.NotInstalled or ClaudeCodeFailureKind.UntrustedFolder;
        // Credentials that one server rejects may be fine on another (a worker with a stale key, a Bedrock sign-in that expired).
        if (error is LlmException { Kind: LlmErrorKind.Http, StatusCode: 401 or 403 }) return true;
        // Whatever the retry policy would wait out — unreachable, overloaded, restarting, swapping models, "still loading" — is
        // that server's problem, and another server may not have it. What it would give up on at once is the request's.
        return RequestRetry.Disposition(error) is not RetryDisposition.Fail;
    }

    /// <summary>Whether <paramref name="error"/> is a server saying it gets too many requests (as opposed to being down).</summary>
    public static bool SaysSlowDown(Exception error) =>
        error is LlmException { IsThrottled: true } or LlmException { Kind: LlmErrorKind.Http, StatusCode: 429 };

    /// <summary>Keep new work off a server that failed: until <paramref name="until"/> when given, until a usage limit resets
    /// (else <see cref="UsageLimitPause"/>) for a paused one, else for <see cref="UnhealthyFor"/>. One that says to slow down
    /// also gets fewer subagents for a while.</summary>
    internal void MarkFailed(string id, Exception error, DateTimeOffset? until = null)
    {
        var fault = IsServerFault(error) || error is FleetUnavailableException;
        var known = false;
        Update(() =>
        {
            if (!_states.TryGetValue(id, out var state)) return;
            known = true;
            state.LastError = error.Message;
            if (!fault) return;
            var now = Now;
            state.UnhealthyUntil = until ?? PauseFor(error, now) ?? now + UnhealthyFor;
            if (SaysSlowDown(error) && ServerLocked(id) is { } server)
            {
                // Its route is usually resting already, which says it better: until when, and that it is the same one.
                if (RestingUntilLocked(server, now) is not null) NoteHoldLocked(server, now);
                else EaseOffLocked(server, quietSince: now, slowUntil: now + UnhealthyFor, now);
            }
        });
        if (known && fault) RaiseChanged();
    }

    /// <summary>How long a server that hit a usage limit stays out (null: it didn't).</summary>
    internal static DateTimeOffset? PauseFor(Exception error, DateTimeOffset now) => error switch
    {
        SubagentServerPausedException paused => paused.Until is { } until && until > now ? until : now + UsageLimitPause,
        ClaudeCodeException { Failure.Kind: ClaudeCodeFailureKind.RateLimited } => now + UsageLimitPause,
        _ => null,
    };

    internal void Release(string id, bool failed, bool counted = true) => Release(id, "", failed, counted);

    internal void Release(string id, string owner, bool failed, bool counted = true)
    {
        Update(() =>
        {
            if (!_states.TryGetValue(id, out var state)) return;
            state.InFlight = Math.Max(0, state.InFlight - 1);
            var working = state.Owners.GetValueOrDefault(owner) - 1;
            if (working > 0) state.Owners[owner] = working;
            else state.Owners.Remove(owner);
            if (failed) state.Failed++;
            else if (counted)
            {
                state.Completed++;
                state.UnhealthyUntil = null; // it just did real work
                state.LastError = null;
            }
            var server = ServerLocked(id);
            // A chat's own server is forgotten with its last subagent — unless it is still being eased back in.
            if (state.InFlight == 0 && _servers.All(s => s.Id != id) && state.Reduced is null)
            {
                _states.Remove(id);
                _homes.Remove(id);
            }
            else if (!failed && counted && server is not null)
            {
                FinishedOneLocked(server, Now);
            }
        });
        RaiseChanged();
    }

    // MARK: Slowing down

    /// <summary>A route starts to rest (<see cref="RouteCooldown"/>): a subagent's request was told to slow down, or a chat's own.</summary>
    private void RouteRests(string key)
    {
        var concerned = false;
        Update(() =>
        {
            var now = Now;
            foreach (var server in _servers.Concat(_homes.Values).Concat(_parked.Select(p => p.Request.Home).OfType<FleetServer>()))
            {
                if (server.CooldownKey != key) continue;
                NoteHoldLocked(server, now);
                concerned = true;
            }
        });
        if (concerned) RaiseChanged();
    }

    private bool IsResting(FleetServer server)
    {
        lock (_lock) return RestingUntilLocked(server, Now) is not null;
    }

    private DateTimeOffset? RestingUntilLocked(FleetServer server, DateTimeOffset now) =>
        server.CooldownKey is { } key ? _cooldown.Active(key, now)?.Until : null;

    /// <summary>Ease off a server whose route rests; nothing to do when it doesn't, or when this hold is known.</summary>
    private void NoteHoldLocked(FleetServer server, DateTimeOffset now)
    {
        if (RestingUntilLocked(server, now) is not { } until) return;
        EaseOffLocked(server, quietSince: until, slowUntil: until, now);
    }

    /// <summary>The server said to slow down: halve how many subagents it gets, never below one — once, however many tasks hear
    /// it, and again when it still says so after the last time was over (<see cref="State.SlowUntil"/>).</summary>
    private void EaseOffLocked(FleetServer server, DateTimeOffset quietSince, DateTimeOffset slowUntil, DateTimeOffset now)
    {
        var state = StateLocked(server.Id);
        var knownAlready = state.SlowUntil is { } slow && slow > now;
        if (!knownAlready)
        {
            var half = Math.Max(1, LimitLocked(server, now) / 2);
            state.Reduced = half < Math.Max(1, server.MaxParallel) ? half : null;
            state.QuietSince = quietSince;
        }
        else
        {
            state.QuietSince = state.QuietSince is { } since && since > quietSince ? since : quietSince;
        }
        state.SlowUntil = state.SlowUntil is { } before && before > slowUntil ? before : slowUntil;
        // A chat's own server is listed while it is eased back in, so a release finds it.
        if (server.IsHome && _servers.All(s => s.Id != server.Id)) _homes[server.Id] = server;
    }

    /// <summary>How many subagents the server gets at once now: what it is set to, or fewer while it is eased back in.</summary>
    private int LimitLocked(FleetServer server, DateTimeOffset now)
    {
        var full = Math.Max(1, server.MaxParallel);
        if (_states.GetValueOrDefault(server.Id) is not { Reduced: { } reduced } state) return full;
        return Math.Min(full, reduced + QuietStretches(state.QuietSince, now));
    }

    /// <summary>The server finished a task: one more at a time from now on, if it was eased off. A task that finishes while the
    /// server still rests was let in before, and says nothing about what it takes afterwards.</summary>
    private void FinishedOneLocked(FleetServer server, DateTimeOffset now)
    {
        if (_states.GetValueOrDefault(server.Id) is not { Reduced: { } reduced, QuietSince: { } since } state || now < since) return;
        var stretches = QuietStretches(since, now);
        var raised = reduced + stretches + 1;
        state.Reduced = raised < Math.Max(1, server.MaxParallel) ? raised : null;
        state.QuietSince = since + QuietStretch * stretches;
    }

    /// <summary>When a server that is eased back in gets its next subagent for having been quiet; null when it has all it is set to.</summary>
    private DateTimeOffset? NextRaiseLocked(FleetServer server, DateTimeOffset now)
    {
        if (LimitLocked(server, now) >= Math.Max(1, server.MaxParallel) || _states.GetValueOrDefault(server.Id)?.QuietSince is not { } since) return null;
        return since + QuietStretch * (QuietStretches(since, now) + 1);
    }

    private static int QuietStretches(DateTimeOffset? since, DateTimeOffset now)
    {
        if (since is not { } start || now <= start) return 0;
        // A hair of slack: the timer set for the end of a stretch must find it over.
        return (int)Math.Min(((now - start).TotalSeconds + 0.001) / QuietStretch.TotalSeconds, 1_000);
    }

    // MARK: Choosing

    /// <summary>The servers one request may use: the configured ones that take subagents (only those in the chat's pool, when it
    /// has one), with the asking chat's own server as the primary when it takes them.</summary>
    private List<FleetServer> ServersLocked(FleetServer? home, IReadOnlySet<string>? pool)
    {
        var allowed = (pool is null ? _servers : _servers.Where(s => pool.Contains(s.Id))).Where(s => s.TakesSubagents).ToList();
        if (home is null) return allowed;
        if (!home.TakesSubagents) return [.. allowed.Where(s => !s.IsPrimary && s.Id != home.Id)];
        var asPrimary = home.IsPrimary && home.IsHome ? home : new FleetServer
        {
            Id = home.Id, Label = home.Label, IsPrimary = true, IsPrivate = home.IsPrivate, InteractiveOnly = home.InteractiveOnly,
            MaxParallel = home.MaxParallel, Resolve = home.Resolve, Handle = home.Handle ?? SubagentPool.PrimaryId, Machine = home.Machine,
            Kind = home.Kind, IsHome = true, TakesSubagents = true, CooldownKey = home.CooldownKey,
        };
        return [.. allowed.Where(s => !s.IsPrimary && s.Id != asPrimary.Id), asPrimary];
    }

    /// <summary>A server the fleet knows by id: a configured one, or a chat's own server it has seen.</summary>
    private FleetServer? ServerLocked(string id) => _servers.FirstOrDefault(s => s.Id == id) ?? _homes.GetValueOrDefault(id);

    private State StateLocked(string id)
    {
        if (!_states.TryGetValue(id, out var state)) _states[id] = state = new State();
        return state;
    }

    private static bool IsHealthyLocked(State state, DateTimeOffset now) => state.UnhealthyUntil is not { } until || until <= now;
}
