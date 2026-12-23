using System.Collections.Concurrent;
using System.Globalization;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - Allow subagents, per provider, and agents that stay out of each other's way (Vision for macOS 0.26)
//
//  * Each route says whether subagents may run on it ("Allow subagents"): a chat's own model does unless the user said no for
//    it, the others only when the user said yes. With no place left for them, a chat isn't offered the subagent tools at all
//    and isn't told about them; with one place, it is told handing out several is no faster.
//  * Under a route that allows them: how many at once, and optionally another model of the same provider for them.
//  * One WorkspaceClaims for the app: which files agents are changing, in every chat that works in a folder.
//  * Where subagents run, in words — the card at the top of Settings › AI Models, the model menu and /agents.

public sealed partial class AgentHost
{
    /// <summary>Which files agents are changing right now, and whose they are. One per app, like the fleet: two chats may work
    /// in the same folder.</summary>
    public WorkspaceClaims Claims { get; } = new();

    /// <summary>Per chat: how many of its subagents can be at work at once (see <see cref="SubagentPool.Places"/>), as its engine
    /// was last built — what its background pool allows.</summary>
    private readonly ConcurrentDictionary<string, int> _subagentPlaces = new(StringComparer.Ordinal);

    /// <summary>Per chat: the files its own agent has read or written, kept across engine rebuilds.</summary>
    private readonly ConcurrentDictionary<string, SeenFiles> _seenFiles = new(StringComparer.Ordinal);

    /// <summary>The tools that start and manage subagents: offered while some place may take them.</summary>
    public static readonly string[] SubagentTools = [AgentTool.ToolName, DelegateTool.ToolName, AgentStatusTool.ToolName, AgentStopTool.ToolName];

    /// <summary>What the coding prompt says about subagents, and about work in the background.</summary>
    public const string ParallelWork =
        "Parallel and background work: when a part of the job stands on its own (independent parts of a bigger change, a\n" +
        "long search through the code, a review of what you did), hand it to a subagent with `agent`; `delegate` hands\n" +
        "out several such parts at once, and they run side by side. Do small jobs (a question, a quick fix, one file)\n" +
        "yourself; that is faster than explaining them. A subagent can't see this conversation or ask you anything, so\n" +
        "write each prompt complete: the goal, what you already know, where to look, what to report. Name the `files`\n" +
        "each one will change, and give each its own: nobody else can change them until it is done. In `delegate`, tasks\n" +
        "that share a file run one after the other, and a task that needs another's result names it in `after`. A report\n" +
        "is a claim, not proof: look at what was changed and run the checks before you build on it. With\n" +
        "run_in_background: true a subagent works while you continue; you're told when it finishes, and agent_status /\n" +
        "agent_stop manage it. " + BackgroundWork;

    /// <summary>The part that holds without subagents too.</summary>
    public const string BackgroundWork =
        "Long-running programs (dev servers, game engines, REPLs) go in `process_start`. Follow-up work for later goes on\n" +
        "this chat's task list with `queue_task`; the chat works through the list, task by task, unattended.";

    /// <summary>Said when only one subagent works at a time (a local server with one place, or a limit set to 1): handing out
    /// more of them is no faster then, and a small model would do it because the rest of the prompt praises it.</summary>
    public const string OneSubagentAtATime =
        "Only one subagent works at a time here, so handing out several is no faster than doing the work yourself. Use one for a " +
        "long search or a review, whose reading you don't need in this chat, and do the rest yourself.";

    /// <summary>A coding prompt for a chat that has no subagents to hand anything to.</summary>
    public static string WithoutSubagents(string prompt) => prompt.Replace(ParallelWork, "Background work: " + BackgroundWork, StringComparison.Ordinal);

    /// <summary>How many of a chat's subagents can be at work at once, as its engine was last built (4 before that).</summary>
    private int SubagentPlaces(string sessionId) => _subagentPlaces.GetValueOrDefault(sessionId, 4);

    private SeenFiles SeenFor(string sessionId) => _seenFiles.GetOrAdd(sessionId, _ => new SeenFiles());

    /// <summary>The engine of a chat with <paramref name="pool"/>: its prompt and tools without subagents when none may run (a
    /// chat on Claude Code is not Vision's engine), the one-at-a-time note when only one can; the places it has are remembered
    /// for its background pool.</summary>
    private (string Prompt, bool Takes) SubagentPrompt(string prompt, SubagentPool pool, string sessionId)
    {
        var places = pool.ChatOwnAgent ? 0 : pool.Places;
        _subagentPlaces[sessionId] = places;
        if (places == 0) return (WithoutSubagents(prompt), false);
        return (places == 1 ? prompt + "\n\n" + OneSubagentAtATime : prompt, true);
    }

    private void InitSubagents()
    {
        Config.SubagentSettingsChanged += () =>
        {
            // A model for subagents may have changed with it: what was learned about the servers is asked again.
            ResetWorkerProbes();
            RefreshFleet();
        };
    }

    // MARK: Where they run

    /// <summary>What a "slow down" from this route's service is filed under: its address and its key, as its clients file it (see
    /// <see cref="RouteCooldown.Key"/>). On the UI thread (the key comes from Credential Manager's cache).</summary>
    private string CooldownKeyFor(ProviderProfile route) =>
        RouteCooldown.Key(Config.UsableRoute(route.RouteId) ?? route);

    /// <summary>A route by its id: a saved one, or one of Guardian's while signed in.</summary>
    private ProviderProfile? RouteById(string routeId) =>
        Config.Providers.FirstOrDefault(p => p.RouteId == routeId) ?? Config.UsableRoute(routeId);

    /// <summary>The pool of a chat on <paramref name="lead"/> as Settings shows it: attended, not Sensitive.</summary>
    private SubagentPool PoolLedBy(ProviderProfile lead) =>
        SubagentPool.Build(PoolRoutes(), FactsFor(lead, enlisted: false), guardianSignedIn: GuardianAccount?.Invoke() is not null,
            sensitive: false, shieldOn: ShieldOn, unattended: false, overflow: Config.SubagentsUsePrimary,
            homeTakes: lead.AllowsSubagents(leading: true));

    /// <summary>The pool of a chat on the primary as Settings shows it (null without a primary).</summary>
    public SubagentPool? PrimarySubagentPool() =>
        Config.Providers.FirstOrDefault(p => p.RouteId == Config.ActiveRoute) is { } primary ? PoolLedBy(primary) : null;

    /// <summary>Where subagents run for chats on the primary — the card at the top of Settings › AI Models; null without one.</summary>
    public SubagentSummary? PrimarySubagentSummary() =>
        Config.Providers.FirstOrDefault(p => p.RouteId == Config.ActiveRoute) is { } primary ? SummaryFor(primary, PoolLedBy(primary)) : null;

    /// <summary>Where a chat's subagents run (or that they are off), in words.</summary>
    public SubagentSummary SummaryFor(ProviderProfile lead, SubagentPool pool)
    {
        var label = RouteLabel(lead);
        if (pool.ChatOwnAgent) return new SubagentSummary("Subagents run in Claude Code", "A chat on Claude Code uses Claude Code's own subagents.");
        var several = Config.Providers.Count(p => p.IsEnabled) > 1;
        var workers = pool.Workers;
        var used = pool.Used;
        if (used.Count == 0)
            return new SubagentSummary("Subagents are off",
                $"The chat does everything itself. Allow them on {label} and it can hand out parts of a job, which run side by side next to the chat.",
                lead.AllowsSubagents(leading: true) ? null : lead);
        var most = used.Sum(e => Math.Max(1, e.Parallel));
        var count = most == 1 ? "one at a time" : $"up to {most.ToString(CultureInfo.InvariantCulture)} at a time";
        var cost = ProviderSubagents.Cost(used.Select(e => e.IsPrimary ? lead : RouteById(e.RouteId)).OfType<ProviderProfile>());
        if (workers.Count == 0)
        {
            var other = lead.OtherSubagentModel() is { } model ? $" with {model}" : "";
            return new SubagentSummary($"Subagents run on {label}{other}, next to the chat, {count}",
                several ? "Tick “Subagent” for another model — a second DGX Spark, or Amazon Bedrock — and side tasks go there first." : null,
                Cost: cost);
        }
        var others = workers.Count == 1 ? "1 other model" : $"{workers.Count.ToString(CultureInfo.InvariantCulture)} other models";
        return new SubagentSummary($"{label} leads · subagents run on {others}{(used.Count > workers.Count ? " first" : "")}, {count}", Cost: cost);
    }

    /// <summary>Where a chat's subagents run, next to the model menu's Subagents: "on Spark 2, Amazon Bedrock", or "off".</summary>
    public string SubagentStatus(SessionVM? vm)
    {
        var pool = vm is null
            ? Config.Providers.FirstOrDefault(p => p.RouteId == Config.ActiveRoute) is { } primary ? PoolLedBy(primary) : null
            : SubagentPoolFor(vm);
        if (pool is null) return "off";
        if (pool.ChatOwnAgent) return "Claude Code's own";
        return pool.Used.Count == 0 ? "off" : "on " + string.Join(", ", pool.Used.Select(e => e.Label));
    }

    /// <summary>The models a route's server is known to serve, for the menu of models subagents can use (empty: not asked yet).</summary>
    public IReadOnlyList<string> KnownModels(ProviderProfile route)
    {
        if (_routeInfo.TryGetValue(route.RouteId, out var info) && info.ServedModels.Count > 0) return info.ServedModels;
        lock (_workerProbe)
            return _workerProbe.TryGetValue(route.RouteId, out var known) ? known.Info.Served : [];
    }

    // MARK: Another model for subagents

    /// <summary>The target for subagents that use another model than the route's own, under the same address and key. Its window
    /// is the server's figure for that model, or the built-in table's: the route's own describes its own model. Null when the
    /// route's own model has to do after all: on a server of yours that serves one model (it is followed, as always) or doesn't
    /// list the other one. <paramref name="route"/> carries its key. <paramref name="chatLimit"/> is the chat's output limit,
    /// which a task on the chat's own provider takes over, cut to what this model can write.</summary>
    private async Task<FleetTarget?> ResolveOtherModelAsync(string other, ProviderProfile route, int? chatLimit, CancellationToken cancellationToken)
    {
        var profile = route.SubagentProfile(other);
        var client = MakeClient(profile);
        ModelInfo? info = null;
        if (profile.Kind == ProviderKind.Bedrock)
        {
            // (Bedrock's answer comes from a table: there is nothing to ask, and no list of what it serves.)
            try { info = await client.ModelInfoAsync(null, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
        }
        else
        {
            var key = route.RouteId + "|" + other;
            lock (_workerProbe)
            {
                if (_workerProbe.TryGetValue(key, out var known) && DateTimeOffset.Now - known.At < TimeSpan.FromSeconds(60)) info = known.Info;
            }
            if (info is null)
            {
                var fresh = await client.ModelInfoAsync(null, cancellationToken).ConfigureAwait(false);
                if (fresh.Served.Count > 0)
                {
                    lock (_workerProbe) _workerProbe[key] = (fresh, DateTimeOffset.Now);
                    info = fresh;
                }
                // A server you run yourself that lists nothing isn't answering; a hosted API may not list models for this key.
                else if (route.IsSelfHosted) throw LlmException.Connection($"{route.BaseUrl} didn't answer");
            }
            if (route.IsSelfHosted && !ProviderSubagents.Serves(info?.Served ?? [], other)) return null;
        }
        // The name as the server lists it ("vendor/model").
        if (info?.Id is { Length: > 0 } listed && (info.Served.Count == 0 || info.Served.Contains(listed))) profile.Model = listed;
        var window = info?.ContextWindow ?? FallbackContextWindow.Limit(profile.Model) ?? FallbackContextWindow.DefaultLimit;
        int? output = chatLimit is { } limit ? Math.Min(limit, info?.MaxTokens ?? limit) : null;
        return new FleetTarget(MakeClient(profile), profile.Model, window)
        {
            Vision = profile.Vision ?? ModelRequestRules.For(profile).AcceptsImages ?? true, Temperature = profile.Temperature, MaxOutputTokens = output,
            // Its own settings: never the chat's thinking level, which was chosen for the chat's model.
            OwnSettings = true, Thinking = null,
        };
    }

    // MARK: /agents

    /// <summary>/agents: this chat's model, where its subagents run (or that they are off, and how to turn them on) with how busy
    /// each server is and what holds it back now, the routes it doesn't use, and the enlisted ones it can't use, with why.</summary>
    private List<string> SubagentServerLines(SessionVM vm)
    {
        if (ChatRoute(vm) is not { } route) return ["**This chat's model:** none set up yet."];
        if (ClaudeCodeRoutes.IsClaudeCode(route))
            return ["This chat runs on Claude Code, which uses its own subagents. Vision's subagent servers serve chats on other models."];
        var unattended = IsUnattended(vm.Id);
        var pool = SubagentPoolFor(vm, route, unattended);
        var lines = new List<string> { $"**This chat's model (primary):** {RouteLabel(route)} — {Effective(route).Model}" };
        var snapshot = Fleet.Snapshot();
        if (pool.Places == 0)
        {
            var own = !route.AllowsSubagents(leading: true) ? "This chat's model can take them too, next to the chat."
                : unattended && route.IsInteractiveOnly ? "This chat's model is for interactive use only under its plan's terms, so unattended work takes another model."
                : "";
            lines.Add("**Subagents are off:** no model allows them, so this chat has no `agent` or `delegate` tool. To turn them on, tick “Subagent” " +
                      "for a model in Settings › AI Models or under Subagents in the model menu." + (own.Length > 0 ? " " + own : ""));
        }
        else
        {
            lines.Add($"**{SummaryFor(route, pool).Headline}.**");
        }
        // The chat's own model first, then the others it may hand side tasks to.
        lines.Add(ServerLine(route, pool.Primary, snapshot.FirstOrDefault(s => s.Id == route.RouteId), isChat: true));
        foreach (var entry in pool.Workers)
            lines.Add(ServerLine(RouteById(entry.RouteId), entry, snapshot.FirstOrDefault(s => s.Id == entry.RouteId), isChat: false));
        var used = pool.Entries.Select(e => e.RouteId).Concat(pool.Dropped.Select(d => d.RouteId)).Append(route.RouteId).ToHashSet(StringComparer.Ordinal);
        var unused = Config.Providers.Where(p => p.IsEnabled && !p.AllowsSubagents(leading: false) && !used.Contains(p.RouteId)).ToList();
        if (pool.Places > 0 && unused.Count > 0)
            lines.Add($"- Not used for subagents: {string.Join(", ", unused.Select(RouteLabel))}. Tick “Subagent” for one in Settings › AI Models to add it.");
        if (pool.Dropped.Count > 0)
            lines.Add("Not for this chat: " + string.Join(", ", pool.Dropped.Select(d => $"{d.Label} ({d.Reason})")));
        return lines;
    }

    /// <summary>One server in /agents: its role, whether it takes subagents, how busy it is, and what holds it back now.</summary>
    private string ServerLine(ProviderProfile? route, SubagentPool.Entry? entry, FleetStatus? status, bool isChat)
    {
        var label = route is not null ? RouteLabel(route) : entry?.Label ?? "";
        var line = isChat ? $"- 🖥 primary **{label}** (this chat's model)" : $"- ⚙ subagents **{label}**";
        if (!isChat && entry is not null) line += $" `{entry.Id}` · {entry.Provider} · {entry.Model}";
        if (route is not null)
        {
            line += route.IsPrivateRoute ? " · private" : " · not private";
            if (entry is not null && route.OtherSubagentModel() is { } model) line += $" · subagents use `{model}`";
            if (entry is not null && route.IsInteractiveOnly) line += " · not for the queue or a goal";
        }
        if (entry is null)
            return line + " — takes no subagents (allow them with “Subagent” in Settings › AI Models)";
        var inFlight = status?.InFlight ?? 0;
        var completed = status?.Completed ?? 0;
        var failed = status?.Failed ?? 0;
        line += $" — {inFlight}/{entry.Parallel} busy, {completed} done";
        if (failed > 0) line += $", {failed} failed";
        if (status is { } known && known.CurrentLimit < known.MaxParallel)
            line += $" — asked to slow down: {known.CurrentLimit} at a time for now";
        var resting = status?.RestingUntil ?? (route is not null ? RouteCooldown.Shared.Active(CooldownKeyFor(route))?.Until : null);
        if (resting is { } until) line += $" — no new subagents until {until.ToLocalTime():t}";
        if (status is { Healthy: false }) line += " — not answering, skipped for a minute";
        return line;
    }
}

/// <summary>Where subagents run, in words: the card at the top of Settings › AI Models, and /agents.</summary>
/// <param name="Headline">One line: where they run and how many at once, or that they are off.</param>
/// <param name="Detail">What that means or what to do about it, when the headline doesn't say it all.</param>
/// <param name="Offer">The model that leads, when subagents are off and it could take them: "Allow on …" turns it on.</param>
/// <param name="Cost">What more of them at once does to a plan or a bill, when one is involved.</param>
public sealed record SubagentSummary(string Headline, string? Detail = null, ProviderProfile? Offer = null, string? Cost = null);
