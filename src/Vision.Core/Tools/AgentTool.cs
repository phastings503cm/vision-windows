using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace Vision.Core;

// MARK: - agent (subagents)
//
// Spawns a child Engine that works a self-contained task in a bounded loop, then returns a final
// report. The child inherits the parent's permission gate, shell, workspace and policy; it does NOT
// inherit the agent tools themselves (no nested subagents). What it *is* depends on its agent type
// (see AgentDefinition): a read-only explorer, a planner, a reviewer, an implementer, or one the user
// defined. Where it *runs* is the chat's pool (SubagentPool): the main agent may name a server with
// `server` (waited for up to 2 minutes when busy), else the least busy one runs it, the chat's own model
// as overflow; a server that fails hands the task to another one. A server that runs its own agent
// (Claude Code) works the task as one job in the chat's folder. A task marked sensitive runs only on a
// private server. What it may change is kept apart from the other agents' files by WorkspaceClaims: RunCoreAsync enters the
// task there before it does anything and takes it out again however it ends.

/// <summary>The words the main agent is told about subagent servers, in the agent and delegate tools (the same as the Mac).</summary>
public static class SubagentServers
{
    /// <summary>What the model is told about servers that aren't private.</summary>
    public const string Guidance =
        "Servers that aren't private must not receive sensitive data. Describe their tasks in general terms — no names, credentials, " +
        "personal or client details; the app also masks what it detects.";

    /// <summary>The description of the <c>sensitive</c> parameter.</summary>
    public const string SensitiveParameter =
        "Set true when the task needs sensitive data (personal data, credentials, client details). It then runs only on a private server.";

    /// <summary>The description of the <c>server</c> parameter.</summary>
    public const string ServerParameter =
        "Where this task runs: an id from the subagent servers listed in the agent tool, or \"primary\" for this chat's own model. " +
        "Leave it out to let Vision pick the least busy. A chosen server that is busy is waited for up to 2 minutes; after that, " +
        "or if it can't take the task, another server runs it and the report says so.";
}

public sealed class AgentTool : IToolExecutor
{
    public const string ToolName = "agent";
    public string Name => ToolName;
    public ToolSpec Spec { get; }

    /// <summary>A subagent's default step budget; agent types may set their own.</summary>
    internal const int DefaultMaxSteps = 30;
    /// <summary>How many times a task moves to another server after its server fails.</summary>
    private const int MaxFailovers = 2;
    /// <summary>The longest a task that can still move waits for its server: one that asks for more ("try again in an hour", a
    /// plan's used-up window) is left for another.</summary>
    private static readonly TimeSpan LongestServerWait = TimeSpan.FromSeconds(120);

    /// <param name="pool">The chat's subagent servers, listed in the description (null = not said).</param>
    public AgentTool(AgentCatalog? catalog = null, SubagentPool? pool = null) =>
        Spec = SpecFor(catalog ?? AgentCatalog.Default, pool);

    /// <summary>The description: what a subagent is, the agent types, and — with servers besides the chat's own model — the
    /// stable catalogue of them (<see cref="SubagentPool.Describe"/>; how busy they are comes back in results instead).</summary>
    public static ToolSpec SpecFor(AgentCatalog catalog, SubagentPool? pool = null) => new(ToolName,
        "Give a self-contained task to a subagent, which works on it by itself and returns a final report. Use it for a part of the job that stands on its own: an independent change, a long search through the code (e.g. 'find every usage of X and report the call sites'), a review of what you did. Do small jobs (a question, a quick fix, one file) yourself. " +
        "It can't see this conversation or ask you anything, so write a complete prompt: the goal, what you already know, where to look, what to report. Name the files it will change in `files`: nobody else can change them until it finishes. Look at what it changed and run the checks before you build on its report. " +
        "Pick agent_type for a specialist — " + catalog.Describe() + ". Omit it for the general worker. " +
        "Set run_in_background to true to keep working meanwhile: you're told when it finishes, agent_status checks on it and agent_stop stops it. For several tasks at once, use `delegate`." +
        (SubagentPool.Describe(pool) is { } catalogue ? "\n\n" + catalogue : ""),
        Parameters);

    /// <summary>The description of the <c>files</c> parameter (agent, and each of delegate's tasks).</summary>
    public const string FilesParameter = "The files, folders or globs it will change (src/api.ts, docs/, src/ui/**)";

    /// <summary>The parameters (the same as the Mac's; compared structurally by the shared fixture).</summary>
    public static readonly string Parameters =
        """{"type":"object","properties":{"description":{"type":"string","description":"What to name this subagent"},"prompt":{"type":"string","description":"The complete task: everything it needs to know goes here"},"agent_type":{"type":"string","description":"The kind of subagent (default: general)"},"files":{"type":"array","items":{"type":"string"},"description":""" + JsonArgs.Quote(FilesParameter) + """},"server":{"type":"string","description":""" + JsonArgs.Quote(SubagentServers.ServerParameter) + """},"run_in_background":{"type":"boolean","description":"Start it in the background and return at once (default false: wait for its report)"},"step":{"type":"string","description":""" + JsonArgs.Quote(StepParameter) + """},"sensitive":{"type":"boolean","description":""" + JsonArgs.Quote(SubagentServers.SensitiveParameter) + """}},"required":["description","prompt"]}""";

    /// <summary>The <c>step</c> argument of agent and delegate's tasks: which plan step the subagent works, so the plan, the
    /// Now card and the activity menu show it there (the same words on the Mac).</summary>
    public const string StepParameter =
        "Which step of your plan (todo_write) this subagent works: its number in the plan (1 = the first) or its text. Shown on that step.";

    /// <summary>The step argument as text (models send a number or a string).</summary>
    internal static string? StepArgument(JsonObject args) => args["step"] switch
    {
        JsonValue v when v.TryGetValue<string>(out var text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim(),
        JsonValue v when v.TryGetValue<double>(out var number) && double.IsFinite(number) =>
            ((long)Math.Round(number)).ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => null,
    };

    public async Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var args = JsonArgs.Object(arguments);
        var description = JsonArgs.String(args, "description") ?? "subagent";
        var prompt = JsonArgs.String(args, "prompt") ?? "";
        if (prompt.Length == 0) return "Error: prompt is required.";
        if (context.Depth >= 1) return "Error: nested subagents are not allowed (depth limit).";
        var catalog = context.AgentTypes ?? AgentCatalog.Default;
        var typeName = JsonArgs.String(args, "agent_type");
        if (catalog.Find(typeName) is not { } definition)
            return $"Error: unknown agent_type '{typeName}'. Available: {catalog.Describe()}.";
        // Where the main agent wants it: checked before anything starts.
        var choice = ServerChoice(JsonArgs.String(args, "server"), context);
        if (choice?.Error is { } wrongServer) return wrongServer;
        var pin = choice?.Entry;
        // A Sensitive chat with the shield off: its subagents stay on private servers.
        var sensitive = JsonArgs.Bool(args, "sensitive", false) || context.PrivateSubagentsOnly;
        var step = StepArgument(args);
        var files = FilesToChange(args["files"], definition, context);
        var claimant = ClaimantFor(description, sensitive, context);

        if (JsonArgs.Bool(args, "run_in_background", false))
        {
            if (context.BackgroundAgents is not { } pool)
                return "Error: background subagents aren't available here; call agent without run_in_background.";
            // The background run belongs to the pool (Stop / agent_stop cancel it), not to this call. Which files it changed is
            // read from its trace, which has the answer when it is stopped half way, too.
            var trace = new SubagentTrace();
            // It has its files from now on, not from when it gets to work: the chat's own agent carries on at once.
            Enter(claimant, prompt, files, background: true, sensitive, context);
            var (job, error) = pool.Launch(description, async ct =>
            {
                var outcome = await RunCoreAsync(prompt, description, definition, background: true, context, ct, sensitive, step, pin,
                    files, claimant, trace).ConfigureAwait(false);
                // A task that ran elsewhere than the main agent picked says so in front of its report.
                return (outcome.Ok, outcome.FallbackLine() is { } moved ? moved + "\n\n" + outcome.Report : outcome.Report);
            }, () => trace.Files, () => trace.Refused);
            if (job is null)
            {
                context.Claims?.End(claimant);
                return "Error: " + (error ?? "can't start another background agent.");
            }
            return WithLoad($"Started background agent {job.Id} “{description}”. It works while you continue — you'll be told automatically when it finishes; agent_status {{\"id\":\"{job.Id}\",\"wait_seconds\":120}} waits for it, agent_stop stops it.", context);
        }

        var result = await RunCoreAsync(prompt, description, definition, background: false, context, cancellationToken, sensitive, step, pin,
            files, claimant).ConfigureAwait(false);
        // What it changed shows in the chat like the chat's own changes. (Stopped half way, the engine reads the same from
        // ToolContext.FilesSoFar, which the trace passes every change on to.)
        return new ToolResult(WithLoad(Present(description, result, context.Workspace), context)) { Files = result.Files };
    }

    // MARK: Among the other agents

    /// <summary>One task as the claims know it: one for the task, whatever server it moves to.</summary>
    internal static Claimant ClaimantFor(string description, bool sensitive, ToolContext context) =>
        // (Other agents get to read the name, also on a server that isn't private.)
        new(Guid.NewGuid().ToString("N"), sensitive ? "a sensitive task" : Clipped(description, 80), context.ProcessOwner);

    /// <summary>The files a task says it will change, from the tool's argument. None for an agent that can only read: what it
    /// names, it wants to look at.</summary>
    internal static IReadOnlyList<ClaimPath> FilesToChange(JsonNode? value, AgentDefinition definition, ToolContext context)
    {
        if (definition.IsReadOnly) return [];
        var files = new List<ClaimPath>();
        foreach (var name in ClaimPath.Names(value))
        {
            if (ClaimPath.Reserving(name, context.Workspace) is { } file && !files.Contains(file)) files.Add(file);
        }
        return files;
    }

    /// <summary>What of the files a task named is set aside for it. "Everything" is not: that would lock everybody else out of
    /// the project for as long as the task runs, the other chats too. Such a task has what it begins to change, like one that
    /// named nothing. (A fan-out still runs it apart from the others, see <see cref="DelegatePlan"/>.)</summary>
    internal static IReadOnlyList<ClaimPath> Kept(IReadOnlyList<ClaimPath> files, ToolContext context) =>
        files.Where(f => !f.CoversAll(context.Workspace)).ToList();

    /// <summary>Enter a task among the agents at work, and set the files it named aside for it when nobody has any of them
    /// (RunCoreAsync waits for those). Whoever calls this sees to it that RunCoreAsync runs, or calls End.</summary>
    internal static void Enter(Claimant claimant, string prompt, IReadOnlyList<ClaimPath> files, bool background, bool sensitive, ToolContext context)
    {
        if (context.Claims is not { } claims) return;
        claims.Begin(claimant, context.Workspace, background, sensitive ? "" : Clipped(prompt, 160));
        claims.TakeNow(Kept(files, context), claimant);
    }

    /// <summary>Wait a while for the files a task named that another agent has; what it still doesn't get.</summary>
    private static async Task<IReadOnlyList<ClaimConflict>> ReserveAsync(IReadOnlyList<ClaimPath> files, Claimant claimant, string? runId,
                                                                        ToolContext context, CancellationToken cancellationToken)
    {
        if (context.Claims is not { } claims || claims.TakeNow(files, claimant).Count == 0) return [];
        if (runId is not null) context.Roster?.Note(runId, "waiting for files another agent is changing");
        var held = await claims.TakeAsync(files, claimant, ClaimWaiting.Always, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        claims.TakeNow(files.Where(file => !held.Any(h => h.Asked.Equals(file))).ToList(), claimant);
        return held;
    }

    /// <summary>What of <paramref name="held"/> another agent still has, now that the task is about to start; it has the rest from
    /// here on.</summary>
    private static IReadOnlyList<ClaimConflict> StillHeld(IReadOnlyList<ClaimConflict> held, Claimant claimant, ToolContext context) =>
        context.Claims is not { } claims ? [] : held.SelectMany(h => claims.TakeNow([h.Asked], claimant)).ToList();

    /// <summary>What a task that has no server yet is waiting for.</summary>
    internal static string WaitingNote(AgentFleet fleet, SubagentPool.Entry? pin, ToolContext context)
    {
        if (pin is not null) return $"waiting for {pin.Id}, which the primary picked (up to {SubagentPlacement.WaitWords(fleet.PinWait)})";
        // Each one that takes subagents asked to be left alone for a while: say until when, or it looks stuck.
        if (fleet.AllRestUntil(context.FleetHome, context.FleetPool?.WorkerRouteIds) is { } until)
            return $"waiting until {until.ToLocalTime():t}: the provider asked to slow down";
        return "waiting for a free server";
    }

    /// <summary>What a subagent is told about the other agents of the chat at work right now, and about the files kept for it.
    /// Null when there is nothing to tell.</summary>
    internal static string? Company(Claimant claimant, IReadOnlyList<ClaimPath> files, IReadOnlyList<ClaimConflict> held, ToolContext context)
    {
        if (context.Claims is not { } claims) return null;
        var parts = new List<string>();
        var others = claims.Others(claimant);
        if (others.Count > 0)
        {
            var lines = others.Take(12).Select(other =>
            {
                var line = $"- “{other.Claimant.Name}”";
                if (other.Task.Length > 0) line += ": " + other.Task;
                if (other.Files.Count > 0) line += $" (files: {SubagentFiles.Listed(other.Files, 8)})";
                return line;
            }).ToList();
            if (others.Count > 12) lines.Add($"- and {others.Count - 12} more");
            parts.Add("Other agents are at work in this workspace right now:\n" + string.Join("\n", lines)
                      + "\nStay out of their way: leave their files alone, and leave git commands that change the whole folder (switching branches, stash, reset, commit -a, add -A) to the main agent. If a file you need is taken, do the rest of your task first and try again; if it is still taken, say in your report what should change there.");
        }
        var kept = files.Where(file => !held.Any(h => h.Asked.Equals(file))).ToList();
        if (kept.Count > 0)
            parts.Add($"Kept for you until you finish: {SubagentFiles.Listed(kept.Select(f => f.Shown).ToList(), 20)}. Nobody else can change these meanwhile.");
        if (held.Count > 0)
        {
            var names = held.Select(h => $"{h.File.Shown} (“{h.Holder.Name}” has it)").ToList();
            parts.Add($"Another agent is still changing files you were meant to change: {SubagentFiles.Listed(names, 20)}. Do the rest first, then try them again.");
        }
        return parts.Count == 0 ? null : string.Join("\n\n", parts);
    }

    /// <summary><paramref name="text"/> on one line, at most <paramref name="limit"/> characters.</summary>
    internal static string Clipped(string text, int limit)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length > limit ? line[..limit] + "…" : line;
    }

    /// <summary>What a <c>server</c> argument names in this chat (null when it isn't given).</summary>
    internal static SubagentPool.Choice? ServerChoice(string? raw, ToolContext context)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var pool = context.FleetPool ?? SubagentPool.From(context.Fleet?.Servers ?? []);
        return SubagentPool.Match(raw, pool);
    }

    /// <summary><paramref name="text"/>, then — after a blank line — how busy each of the chat's subagent servers is now (when it
    /// has any besides its own model). Results only: descriptions stay stable for the prompt cache.</summary>
    internal static string WithLoad(string text, ToolContext context) => LoadLine(context) is { } line ? text + "\n\n" + line : text;

    /// <summary>"Subagent servers now: dgx-spark 1/2 busy · primary 0/4 busy." (null without servers besides the chat's own).</summary>
    internal static string? LoadLine(ToolContext context) =>
        context.Fleet is { } fleet && context.FleetPool is { HasWorkers: true } pool
            ? SubagentPool.LoadLine(pool, fleet.Loads(pool, context.FleetHome))
            : null;

    /// <summary>The report as the parent sees it. The first line keeps a fixed shape; a specialist type or a named server is
    /// added on a line of its own, and a task that ran elsewhere than the main agent picked says so; at the end, which files it
    /// changed and which it could not.</summary>
    internal static string Present(string description, SubagentOutcome outcome, string? workspace = null)
    {
        var head = outcome.Ok ? $"Subagent '{description}' finished." : $"Subagent '{description}' failed: {outcome.Report}";
        var details = outcome.Details();
        var text = new StringBuilder(head);
        if (details.Length > 0) text.Append('\n').Append(details);
        if (outcome.FallbackLine() is { } moved) text.Append('\n').Append(moved);
        if (outcome.Ok) text.Append("\n\n").Append(outcome.Report);
        if (SubagentFiles.Notes(outcome.Files, outcome.Refused, workspace) is { Length: > 0 } notes) text.Append("\n\n").Append(notes);
        return text.ToString();
    }

    /// <summary>Run a subagent to completion; its report (or the failure).</summary>
    public static async Task<(bool Ok, string Report)> RunAsync(string prompt, ToolContext context, CancellationToken cancellationToken)
    {
        var outcome = await RunCoreAsync(prompt, "subagent", AgentDefinition.BuiltIn[0], background: false, context, cancellationToken)
            .ConfigureAwait(false);
        return (outcome.Ok, outcome.Report);
    }

    /// <summary>The whole life of one subagent: wait for a server, run, fail over if the server dies,
    /// and keep the roster current. A <paramref name="sensitive"/> task runs only on a private server; <paramref name="pin"/>
    /// is the server the main agent picked (<c>server</c>). <paramref name="files"/> are kept for it while it runs. A caller that
    /// has entered the task among the agents at work already (<see cref="Enter"/>) hands in its <paramref name="claimant"/>; it is
    /// taken out again here, with everything it had. A caller that needs to know what a stopped run changed hands in the
    /// <paramref name="trace"/>, which keeps what it did over every attempt; without one, a foreground subagent's passes each change
    /// on to its caller (ToolContext.FilesSoFar).</summary>
    internal static async Task<SubagentOutcome> RunCoreAsync(string prompt, string description, AgentDefinition definition,
                                                             bool background, ToolContext context, CancellationToken cancellationToken,
                                                             bool sensitive = false, string? step = null, SubagentPool.Entry? pin = null,
                                                             IReadOnlyList<ClaimPath>? files = null, Claimant? claimant = null,
                                                             SubagentTrace? trace = null)
    {
        var who = claimant ?? ClaimantFor(description, sensitive, context);
        var kept = Kept(files ?? [], context);
        Enter(who, prompt, kept, background, sensitive, context);
        try
        {
            return await RunTaskAsync(prompt, description, definition, background, context, cancellationToken, sensitive, step, pin, kept, who,
                trace ?? new SubagentTrace(background ? null : context.FilesSoFar)).ConfigureAwait(false);
        }
        finally
        {
            context.Claims?.End(who);
        }
    }

    private static async Task<SubagentOutcome> RunTaskAsync(string prompt, string description, AgentDefinition definition, bool background,
                                                            ToolContext context, CancellationToken cancellationToken, bool sensitive, string? step,
                                                            SubagentPool.Entry? pin, IReadOnlyList<ClaimPath> files, Claimant claimant,
                                                            SubagentTrace trace)
    {
        var roster = context.Roster;
        var runId = roster?.Begin(description, definition.Name, background, prompt, step);
        // This subagent's own machine state (see AgentScope); the caller's comes back when this method returns.
        AgentScope.Current = runId ?? Guid.NewGuid().ToString("N");
        var clock = Stopwatch.StartNew();
        var failovers = 0;
        string? firstServer = null;
        // The report names the server only when there was a choice of servers; a lone one is just "the model".
        var poolIds = context.FleetPool?.WorkerRouteIds;
        var choice = context.Fleet is { } known && known.ChoiceCount(context.FleetHome, poolIds) > 1;
        // Whether there is another server for this task to move to: not every one may take it.
        var spare = context.Fleet is { } any && any.ChoiceCount(context.FleetHome, poolIds, sensitive, context.Unattended) > 1;
        string? Named(string? handle) => choice ? handle : null;
        // The pinned server's fleet id: the chat's own server for "primary".
        var pinnedId = pin is null ? null
            : pin.IsPrimary ? context.FleetHome?.Id ?? context.Fleet?.Servers.FirstOrDefault(s => s.IsPrimary)?.Id ?? pin.RouteId
            : pin.RouteId;
        var task = prompt;
        string? movedNote = null;
        (PlacementReason? Reason, string? Note) placement = (null, null);
        SubagentOutcome Outcome(bool ok, string report, string? server) =>
            new(ok, report, definition.Name, Named(server), clock.Elapsed)
            {
                Failovers = failovers, Reason = placement.Reason, Note = placement.Note,
                Pinned = placement.Reason == PlacementReason.Fallback ? pin?.Id : null,
                Files = trace.Files, Refused = trace.Refused,
            };
        try
        {
            // Before it takes a server's slot, which it would only hold up.
            var held = await ReserveAsync(files, claimant, runId, context, cancellationToken).ConfigureAwait(false);
            while (true)
            {
                FleetLease? lease = null;
                FleetTarget target;
                if (context.Fleet is { } fleet)
                {
                    if (runId is not null) roster!.Note(runId, WaitingNote(fleet, pin, context));
                    // (The one with the slot it waits for may want a file kept for it: no use waiting for each other.)
                    context.Claims?.WaitsForServer(claimant, true);
                    try
                    {
                        // The slots are shared between the chats, so it says whose it is.
                        lease = await fleet.AcquireAsync(new FleetRequest
                        {
                            Pinned = pinnedId, Preferred = definition.Server, Sensitive = sensitive, Unattended = context.Unattended,
                            Home = context.FleetHome, Pool = poolIds, SensitiveChat = context.SensitiveChat, Owner = context.ProcessOwner,
                        }, cancellationToken).ConfigureAwait(false);
                    }
                    catch (FleetUnavailableException unavailable)
                    {
                        if (runId is not null) roster!.Finish(runId, AgentRunStatus.Failed, unavailable.Message);
                        return Outcome(false, unavailable.Message, firstServer);
                    }
                    finally
                    {
                        context.Claims?.WaitsForServer(claimant, false);
                    }
                    target = lease.Target;
                    firstServer ??= lease.Handle;
                    if (runId is not null && choice) roster!.SetServer(runId, lease.Label);
                    placement = Placement(lease, movedNote, choice || pin is not null);
                    if (runId is not null)
                        roster!.SetPlacement(runId, lease.Label, target.Model, reason: placement.Reason?.Code(),
                            note: PlacementNote(definition, lease, fleet, placement.Note));
                    // It has its place: until its first tool call that is all there is to say of it.
                    if (runId is not null) roster!.Note(runId, "thinking");
                }
                else
                {
                    // No fleet: it would run on the chat's own model — for a sensitive task, only if that is private (as a
                    // Sensitive chat counts it: own hardware, Guardian, Bedrock in your account).
                    if (sensitive && !(context.Client is IProviderClient provider && SensitivityPolicy.Admission(provider.Profile, shieldOn: false) is RouteAdmission.Private))
                    {
                        if (runId is not null) roster!.Finish(runId, AgentRunStatus.Failed, NoPrivateServerException.Text);
                        return Outcome(false, NoPrivateServerException.Text, null);
                    }
                    target = new FleetTarget(context.Client, context.Model, context.ContextWindow);
                    if (runId is not null) roster!.SetPlacement(runId, ThisChatsModel, context.Model);
                }

                try
                {
                    held = StillHeld(held, claimant, context);
                    var company = Company(claimant, files, held, context);
                    var (ok, report) = target.External is { } external
                        // An engine of its own (Claude Code): one job in the chat's folder, its report back like any.
                        ? await RunExternalAsync(external, prompt, definition, target, context, runId, trace, cancellationToken).ConfigureAwait(false)
                        // With one server there is nowhere to fail over to: wait it out as long as the main agent would.
                        : await RunEngineAsync(prompt, definition, target, context, runId, boundedRetries: spare, trace, cancellationToken,
                            claimant, company, spare && failovers < MaxFailovers ? LongestServerWait : null).ConfigureAwait(false);
                    lease?.Dispose();
                    if (runId is not null) roster!.Finish(runId, ok ? AgentRunStatus.Done : AgentRunStatus.Failed, report);
                    return Outcome(ok, report, lease?.Handle ?? firstServer);
                }
                catch (OperationCanceledException)
                {
                    lease?.Abandon();
                    lease?.Dispose();
                    throw;
                }
                catch (Exception error) when (spare && lease is not null && AgentFleet.IsServerFault(error) && failovers < MaxFailovers)
                {
                    // The server, not the task, was the problem: another one may not have it.
                    lease.Fail(error);
                    lease.Dispose();
                    failovers++;
                    movedNote = SubagentPlacement.MovedNote(lease.Handle, error.Message);
                    // The task starts again from the top on the next server — after work that already changed things, it
                    // has to look before it repeats a step (a migration, a commit, a deploy).
                    if (trace.Mutated) prompt = InterruptedNote + task;
                    if (runId is not null) roster!.Note(runId, $"{lease.Label} failed — trying another server");
                }
                catch (Exception error)
                {
                    lease?.Fail(error);
                    lease?.Dispose();
                    if (runId is not null) roster!.Finish(runId, AgentRunStatus.Failed, error.Message);
                    return Outcome(false, error.Message, lease?.Handle ?? firstServer);
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (runId is not null) roster!.Finish(runId, AgentRunStatus.Stopped, "Stopped before it finished.");
            throw;
        }
    }

    /// <summary>Where a subagent runs when there is no fleet: the chat's own client.</summary>
    public const string ThisChatsModel = "this chat's model";

    /// <summary>How the lease's server was chosen, as the roster and the report say it: after a failover, a fallback "moved
    /// here"; with no choice of servers (and no pick), nothing.</summary>
    internal static (PlacementReason? Reason, string? Note) Placement(FleetLease lease, string? movedNote, bool choice)
    {
        if (movedNote is not null) return (PlacementReason.Fallback, movedNote);
        if (!choice) return (null, null);
        return (lease.Reason, lease.Reason == PlacementReason.Fallback ? lease.Note : null);
    }

    /// <summary>Why a subagent runs where it does when that isn't the obvious place: the main agent's pick or its agent file
    /// asked for a server it didn't get, or servers tried first couldn't take it. Null when it runs where it was meant to.</summary>
    internal static string? PlacementNote(AgentDefinition definition, FleetLease lease, AgentFleet fleet, string? note = null)
    {
        var notes = new List<string>();
        if (note is not null)
        {
            notes.Add(note);
        }
        else if (definition.Server is { Length: > 0 } wanted && !AgentFleet.Matches(lease.Server, wanted))
        {
            notes.Add(fleet.Servers.Any(s => AgentFleet.Matches(s, wanted)) ? SubagentPlacement.AgentFileBusy(wanted) : SubagentPlacement.AgentFileMissing(wanted));
        }
        if (lease.Skipped.Count > 0) notes.Add("tried first: " + string.Join("; ", lease.Skipped));
        return notes.Count == 0 ? null : string.Join(" · ", notes);
    }

    /// <summary>A task on a server that runs its own agent (Claude Code): one job in the chat's folder, under the chat's
    /// permissions (Plan only for a read-only type), its steps on the roster, its report back like any subagent's.</summary>
    private static async Task<(bool Ok, string Report)> RunExternalAsync(IExternalSubagent external, string prompt, AgentDefinition definition,
                                                                          FleetTarget target, ToolContext context, string? runId,
                                                                          SubagentTrace trace, CancellationToken cancellationToken)
    {
        var note = ClaudeCodeSubagent.Note;
        if (definition.Prompt is { Length: > 0 } typePrompt) note += "\n\n" + typePrompt;
        var roster = context.Roster;
        var job = new ExternalSubagentJob
        {
            Prompt = prompt,
            SystemNote = note,
            Workspace = context.Workspace,
            Preset = definition.IsReadOnly ? PermissionPreset.Plan : context.Policy.Preset,
            ReadOnly = definition.IsReadOnly,
            MaxSteps = definition.MaxSteps ?? DefaultMaxSteps,
            Activity = (text, step) =>
            {
                if (runId is not null) roster?.Note(runId, text, step);
            },
            NoteMutation = () => trace.Mutated = true,
            Checkpoint = context.Checkpoint,
            Changed = files =>
            {
                trace.Note(files);
                if (runId is not null) roster?.NoteEdit(runId);
            },
            RequestPermission = context.RequestPermission,
        };
        var result = await external.RunAsync(job, cancellationToken).ConfigureAwait(false);
        if (result.Mutated) trace.Mutated = true;
        if (runId is not null && roster is not null)
        {
            roster.AddTokens(runId, result.PromptTokens, result.CompletionTokens);
            if (result.CostUsd is { } cost)
                roster.Note(runId, "≈ " + (cost < 0.01 ? "under $0.01" : "$" + cost.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture))
                                   + " at API prices (paid by your Claude plan)");
        }
        return (result.Ok, result.Report);
    }

    /// <summary>The model settings a subagent sends: a target on another route uses that route's own (null = its provider's
    /// default) — never the parent chat's temperature, output limit or thinking level; the primary (or no fleet) shares the
    /// parent's.</summary>
    internal static (double? Temperature, int? MaxOutputTokens, ThinkingLevel? Thinking) Settings(FleetTarget target, ToolContext context) =>
        target.OwnSettings
            ? (target.Temperature, target.MaxOutputTokens, target.Thinking)
            : (target.Temperature ?? context.Temperature, target.MaxOutputTokens ?? context.MaxOutputTokens, context.Thinking);

    private const string InterruptedNote =
        "[Note: an earlier attempt at this task was cut short when its model server failed, after it had already changed things. " +
        "Look at the current state of the workspace first and do not repeat steps that are already done.]\n\n";

    /// <summary>A tool as the subagent's registry holds it: it notes which files the call was refused because another agent had
    /// them (the files it changed come with the engine's events), and what a program it started evidently changes.</summary>
    private sealed class TracingTool(IToolExecutor inner, SubagentTrace trace) : IToolExecutor
    {
        public string Name => inner.Name;
        public ToolSpec Spec => inner.Spec;

        /// <summary>The tools of <paramref name="registry"/> traced. A browser tool is kept as it is: the engine gives its calls a
        /// longer time limit by its type, and it changes no file another agent could have.</summary>
        public static ToolRegistry Wrapping(ToolRegistry registry, SubagentTrace trace) =>
            new(registry.Tools.Select(tool => tool is BrowserTool ? tool : new TracingTool(tool, trace)));

        public async Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
        {
            var result = await inner.ExecuteAsync(arguments, context, cancellationToken).ConfigureAwait(false);
            trace.NoteRefused(result.Refused);
            // A started program keeps files from the other agents as a command does (it asks the same way), so what its command
            // evidently changes is reported too. (The engine works that out for shell commands and patches.)
            if (inner.Name == ProcessStartTool.ToolName && !result.Output.StartsWith("Error:", StringComparison.Ordinal)
                && JsonArgs.String(arguments, "command") is { Length: > 0 } command)
            {
                var cwd = context.Policy.Resolve(JsonArgs.String(arguments, "cwd") is { Length: > 0 } raw ? raw : ".").Path;
                trace.Note(Changes(ShellEdits.For(command, cwd, context.Shell.Kind), context));
            }
            return result;
        }
    }

    /// <summary>The files a finished call changed, as the engine worked them out (the ones the tool reported, and for a shell
    /// command or a patch the ones its text evidently changes), without a path that holds a credential's value (the call ran with
    /// the real values, and the agent that started this one gets to read the list).</summary>
    internal static IReadOnlyList<FileChange> Changes(IReadOnlyList<FileEdit>? edits, ToolContext context)
    {
        if (edits is not { Count: > 0 }) return [];
        var secrets = context.Vault?.ValuesForRedaction() ?? [];
        return edits.Where(e => FileEdits.IsWindowsRooted(e.Path) || e.Path.StartsWith('/'))
            .Where(e => !secrets.Any(s => s.Value.Length > 0 && e.Path.Contains(s.Value, StringComparison.Ordinal)))
            .Select(e => new FileChange(e.Path, e.Operation switch
            {
                FileEditOperation.Created => FileChangeKind.Created,
                FileEditOperation.Deleted => FileChangeKind.Deleted,
                _ => FileChangeKind.Modified,
            })).ToList();
    }

    private static async Task<(bool Ok, string Report)> RunEngineAsync(string prompt, AgentDefinition definition, FleetTarget target,
                                                                        ToolContext context, string? runId, bool boundedRetries,
                                                                        SubagentTrace trace, CancellationToken cancellationToken,
                                                                        Claimant? claimant = null, string? company = null,
                                                                        TimeSpan? longestWait = null)
    {
        // On a server with few request slots, the chat the user is talking to goes before its subagents. (Set for this method's
        // flow only: it ends with it.)
        ModelRequestGate.IsSubagent = true;
        // Same capabilities as the parent, minus the agent tools themselves: start from the parent's registry
        // and drop them. That way a process the parent launched is readable here, and a "debug this game
        // window" task can screenshot and drive without the parent relaying every observation.
        var registry = context.Registry.Removing(ToolName, DelegateTool.ToolName, AgentStatusTool.ToolName, AgentStopTool.ToolName,
            QueueAddTool.ToolName, GoalCompleteTool.ToolName, GoalBlockedTool.ToolName);
        if (definition.Tools is { Count: > 0 } allowed) registry = registry.Only(allowed);
        if (definition.DisallowedTools is { Count: > 0 } denied) registry = registry.Removing([.. denied]);
        registry = TracingTool.Wrapping(registry, trace);

        var window = target.ContextWindow ?? context.ContextWindow;
        var settings = Settings(target, context);
        var config = new EngineConfig(target.Model)
        {
            MaxIterations = definition.MaxSteps ?? DefaultMaxSteps,
            ToolTimeout = TimeSpan.FromSeconds(300),
            ContextWindow = window,
            Thinking = settings.Thinking,
            Shell = context.Shell,
            Depth = context.Depth + 1,
            // The leased server's own settings when it has them (a worker without vision must not be sent screenshots, a Kimi
            // worker not the main route's temperature).
            VisionEnabled = target.Vision ?? context.VisionEnabled,
            Temperature = settings.Temperature,
            MaxOutputTokens = settings.MaxOutputTokens,
            // Out of steps, a subagent still owes its caller a report.
            WrapUpAtLimit = true,
            // The processes it starts belong to its chat, like its parent's: it sees and stops the same ones.
            ProcessOwner = context.ProcessOwner,
            // On a fleet, a server that keeps failing should hand the task on, not be waited on for ever:
            // two quick retries, then the task moves to another server.
            Retry = boundedRetries
                ? (context.Retry ?? RetryPolicy.Standard with { Delay = n => TimeSpan.FromSeconds(Math.Min(n, 2)) }) with { MaxFailures = 2, LongestWait = longestWait }
                : context.Retry ?? RetryPolicy.Standard,
        };
        var client = target.Client;
        var engine = new Engine(client, registry, SubagentPrompt(context.Workspace, context.Policy.Preset, context.Shell, definition, company,
                                                                  planTool: registry.Names.Contains(TodoWriteTool.ToolName)),
            config, context.Workspace, context.Policy, context.RequestPermission)
        {
            // Who it is to the other agents in the folder, and which files are whose.
            Claims = context.Claims,
            Claimant = claimant,
            Vault = context.Vault,
            VaultGrants = context.VaultGrants,
            // Its edits belong to the turn that started it: they rewind with it.
            Checkpoints = context.Checkpoint is { } turn ? new CheckpointSlot { Current = turn } : null,
            Sensitive = context.Sensitive,
            PrivateSubagentsOnly = context.PrivateSubagentsOnly,
            // Same window the parent resolved — without this, a long subagent task runs uncompacted
            // until it hits the server's hard limit. A subagent's run is one user message followed
            // by many tool round-trips, so it opts into the assistant-boundary rule (which still
            // never orphans a call from its own result).
            Compactor = async (used, messages, ct) =>
            {
                if (window is not { } limit
                    || Compaction.MakePlan(used, limit, messages, allowAssistantBoundary: true) is not { } plan)
                    return messages;
                var summary = await Compaction.SummarizeAsync(client, plan, model: target.Model,
                    cancellationToken: ct).ConfigureAwait(false);
                if (summary is null) return messages;
                return [LlmMessage.SystemText(Compaction.SummaryHeader + summary), .. plan.ToKeep];
            },
        };

        void Sink(EngineEvent ev)
        {
            // Only a call that really ran can have changed anything (not one that was denied, refused or left unrun).
            if (ev is EngineEvent.ToolRunning { Name: var tool } && !ToolCache.IsReadOnlyTool(tool)) trace.Mutated = true;
            // What it changed shows in the chat that started it, and is named in its report.
            if (ev is EngineEvent.ToolFinished { Edits: { Count: > 0 } edits }) trace.Note(Changes(edits, context));
            if (runId is null || context.Roster is not { } roster) return;
            switch (ev)
            {
                case EngineEvent.ToolFinished { Edits.Count: > 0 }:
                    roster.NoteEdit(runId);
                    break;
                case EngineEvent.ToolStarted started:
                    roster.Note(runId, $"{started.Name}: {TextUtil.Prefix(started.Preview, 60)}", step: true);
                    break;
                case EngineEvent.Retrying retrying:
                    roster.Note(runId, $"server not answering ({retrying.Reason}) — retrying");
                    break;
                case EngineEvent.WaitingForModelSlot { Ahead: { } ahead }:
                    roster.Note(runId, ahead == 0 ? "waiting for a free model slot (next in line)" : $"waiting for a free model slot ({ahead} ahead)");
                    break;
                case EngineEvent.WaitingForModelSlot:
                    // It has its slot: the wait must not stay on its row for the whole reply.
                    roster.Note(runId, "working");
                    break;
                case EngineEvent.AssistantMessage { Calls.Count: 0 }:
                    roster.Note(runId, "writing the report");
                    break;
            }
        }

        var result = await engine.RunAsync([], prompt, sink: Sink, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (runId is not null && result.Usage is { } usage) context.Roster?.AddTokens(runId, usage.PromptTokens, usage.CompletionTokens);
        if (result.Stalled)
            return (false, result.LastReplyText);
        return Outcome(result);
    }

    /// <summary>What a subagent's run comes to for whoever gave it the task. One that was asked to go on and didn't must not be
    /// taken for the finished work: it stopped answering, or ran into its output limit before it wrote a report.</summary>
    internal static (bool Ok, string Report) Outcome(RunResult result)
    {
        var reported = result.FinalText.Trim().Length > 0;
        var text = reported ? result.FinalText : result.LastReplyText;
        var blank = text.Trim().Length == 0;
        const string applied = "Its tool work (if any) has already been applied in the workspace.";
        (bool, string) Stopped(string how) => (false, how + " " + applied + (blank ? "" : " The last it said:\n" + text));
        return result.Unfinished switch
        {
            FollowThrough.Gap.Silent or FollowThrough.Gap.UnreadableToolCall => Stopped("It stopped answering before it was done."),
            FollowThrough.Gap.CutOff => reported
                ? (true, text + "\n\n[The report was cut off here by the output-token limit.]")
                : Stopped("It ran into the output-token limit before it was done."),
            FollowThrough.Gap.Announced => (true, text + "\n\n[It ended here, without doing what it says last.]"),
            _ => (true, blank ? "Subagent completed without a final report. " + applied : text),
        };
    }

    public static string SubagentPrompt(string workspace, PermissionPreset preset, AgentShell shell, AgentDefinition? definition = null,
                                        string? company = null, bool planTool = false)
    {
        var text = "You are a focused subagent. Work autonomously: read and run tools as needed to answer the task in the user message. " +
                   "Do not ask questions — make reasonable assumptions and state them in your final answer. Keep your final answer " +
                   "concise and factual; it is returned to the main agent, not to a human.\n" +
                   $"Workspace: {workspace}\n" +
                   $"Platform: {PlatformInfo.Description}; run_shell_command uses {shell.DisplayName}.\n" +
                   $"Permission preset: {preset.RawValue()}. If a tool is denied, do not retry the same action; note the limitation in your report instead.";
        // A shorter word on plans than the chat's: nobody watches a subagent's.
        if (planTool) text += "\n\n" + WorkingRules.SubagentPlan;
        // Who else is at work, and which files are whose.
        if (company is { Length: > 0 }) text += "\n\n" + company;
        if (definition is { Prompt.Length: > 0 }) text += "\n\n" + definition.Prompt;
        return text;
    }
}

/// <summary>How a subagent's run ended.</summary>
internal sealed record SubagentOutcome(bool Ok, string Report, string AgentType, string? Server, TimeSpan Elapsed)
{
    public int Failovers { get; init; }
    /// <summary>How its server was chosen (null when there was no choice).</summary>
    public PlacementReason? Reason { get; init; }
    /// <summary>Why it ran where it did, for a fallback.</summary>
    public string? Note { get; init; }
    /// <summary>The server the main agent picked, when it ran somewhere else.</summary>
    public string? Pinned { get; init; }
    /// <summary>The files it changed, each once, in the order it first touched them — also when it failed half way.</summary>
    public IReadOnlyList<FileChange> Files { get; init; } = [];
    /// <summary>The files it was refused because another agent had them, and didn't get to change later.</summary>
    public IReadOnlyList<RefusedFile> Refused { get; init; } = [];

    /// <summary>"Ran on bedrock instead of spark-2: spark-2 stayed busy for 2 minutes." — when it didn't run where the main
    /// agent picked.</summary>
    public string? FallbackLine() =>
        Reason == PlacementReason.Fallback && Pinned is { } pinned && Server is { } server && server != pinned && Note is { } note
            ? $"Ran on {server} instead of {pinned}: {note}."
            : null;

    /// <summary>"(explore agent · on spark-2 · 34s)" — the server as the main agent names it; empty for a plain general agent on
    /// the only server.</summary>
    public string Details()
    {
        var parts = new List<string>();
        if (!string.Equals(AgentType, AgentDefinition.General, StringComparison.OrdinalIgnoreCase)) parts.Add(AgentType + " agent");
        if (Server is not null) parts.Add("on " + Server);
        if (Failovers > 0) parts.Add($"after {Failovers} server failure{(Failovers == 1 ? "" : "s")}");
        if (parts.Count > 0) parts.Add(Elapsed.FormattedDuration());
        return parts.Count == 0 ? "" : "(" + string.Join(" · ", parts) + ")";
    }
}

// MARK: - delegate (parallel fan-out)

/// <summary>Runs several subtasks at once, each in its own subagent, and returns every report together. With more than one model
/// server the tasks spread across them; a task (or all of them) may name its server. Tasks that change the same files, or need
/// each other's results, run one after the other (see <see cref="DelegatePlan"/>).</summary>
public sealed class DelegateTool : IToolExecutor
{
    public const string ToolName = "delegate";
    public string Name => ToolName;
    public ToolSpec Spec { get; }

    private const int MaxTasks = 12;
    private const int DefaultParallel = 6;
    private const int ReportChars = 8_000;
    /// <summary>How much of the reports a task waited for goes with its prompt: at most this much of one, and of all together.</summary>
    private const int PassedOnOne = 4_000, PassedOnAll = 12_000;

    /// <summary>The description names the agent types; the servers are listed once, in the agent tool.</summary>
    public DelegateTool(AgentCatalog? catalog = null) =>
        Spec = new ToolSpec(ToolName,
            "Run several subtasks at the same time, each by its own subagent, and get all their reports back together. Use it when a job has parts that stand on their own — investigate three modules, review four files, implement three separate changes. Do small jobs yourself. Subtasks can't see this conversation or talk to each other, so write each prompt complete: the goal, what you already know, where to look, what to report. " +
            "Name the `files` each one will change and give each its own: tasks that share a file run one after the other. When a task needs another's result, name that one in `after`: it starts when that is done and is given its report. Look at what was changed and run the checks before you build on the reports. " +
            "Give each an agent_type: " + (catalog ?? AgentCatalog.Default).Describe() + ". Without a server, tasks spread across the subagent servers by load; give a task `server` (an id listed in the agent tool) to choose where it runs.",
            Parameters);

    /// <summary>The description of a task's <c>after</c> parameter.</summary>
    public const string AfterParameter = "The numbers of the tasks that must finish first (the first task in the list is 1)";

    /// <summary>The parameters (the same as the Mac's; compared structurally by the shared fixture).</summary>
    public static readonly string Parameters =
        """{"type":"object","properties":{"tasks":{"type":"array","minItems":1,"maxItems":12,"items":{"type":"object","properties":{"description":{"type":"string","description":"A short name for the subtask"},"prompt":{"type":"string","description":"The complete task"},"agent_type":{"type":"string","description":"The kind of subagent (default: general)"},"files":{"type":"array","items":{"type":"string"},"description":""" + JsonArgs.Quote(AgentTool.FilesParameter) + """},"after":{"type":"array","items":{"type":"integer"},"description":""" + JsonArgs.Quote(AfterParameter) + """},"server":{"type":"string","description":""" + JsonArgs.Quote(SubagentServers.ServerParameter + " (This task only.)") + """},"step":{"type":"string","description":""" + JsonArgs.Quote(AgentTool.StepParameter) + """},"sensitive":{"type":"boolean","description":""" + JsonArgs.Quote(SubagentServers.SensitiveParameter + " (This task only.)") + """}},"required":["description","prompt"]},"description":"The subtasks to run in parallel"},"max_parallel":{"type":"integer","description":"At most this many at once (default 6)"},"server":{"type":"string","description":""" + JsonArgs.Quote(SubagentServers.ServerParameter + " (Every task without its own.)") + """},"sensitive":{"type":"boolean","description":""" + JsonArgs.Quote(SubagentServers.SensitiveParameter + " (Every task.)") + """}},"required":["tasks"]}""";

    private sealed record Task1(string Description, string Prompt, AgentDefinition Definition, bool Sensitive, string? Step, SubagentPool.Entry? Pin,
                                IReadOnlyList<ClaimPath> Files);

    /// <summary>How one subtask ended.</summary>
    private sealed record Ending(SubagentOutcome Outcome, bool Skipped = false)
    {
        /// <summary>It never started: nothing came of any of the tasks it needed.</summary>
        public string Word => Skipped ? "skipped" : Outcome.Ok ? "finished" : "failed";
    }

    public async Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        if (context.Depth >= 1) return "Error: nested subagents are not allowed (depth limit).";
        var args = JsonArgs.Object(arguments);
        JsonArray? array = args["tasks"] as JsonArray;
        // Some models send the list as a JSON string.
        if (array is null && JsonArgs.String(args, "tasks") is { } encoded)
        {
            try { array = JsonNode.Parse(encoded) as JsonArray; } catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException or InvalidOperationException) { }
        }
        if (array is null || array.Count == 0) return "Error: tasks must be a non-empty array of {description, prompt} objects.";
        if (array.Count > MaxTasks) return $"Error: at most {MaxTasks} tasks at once; split the rest into a second delegate call.";

        var catalog = context.AgentTypes ?? AgentCatalog.Default;
        // Where the main agent wants them: every server named is checked before any task starts.
        var allChoice = AgentTool.ServerChoice(JsonArgs.String(args, "server"), context);
        if (allChoice?.Error is { } wrongServer) return wrongServer;
        var allSensitive = JsonArgs.Bool(args, "sensitive", false) || context.PrivateSubagentsOnly;
        var tasks = new List<Task1>();
        var index = 0;
        foreach (var node in array)
        {
            index++;
            if (node is not JsonObject item) return $"Error: task {index} is not an object.";
            var prompt = (JsonArgs.String(item, "prompt") ?? "").Trim();
            if (prompt.Length == 0) return $"Error: task {index} has no prompt.";
            var typeName = JsonArgs.String(item, "agent_type");
            if (catalog.Find(typeName) is not { } definition)
                return $"Error: task {index} has an unknown agent_type '{typeName}'. Available: {catalog.Describe()}.";
            var pin = allChoice?.Entry;
            if (AgentTool.ServerChoice(JsonArgs.String(item, "server"), context) is { } own)
            {
                if (own.Error is { } error) return $"Error: task {index}: " + (error.StartsWith("Error: ", StringComparison.Ordinal) ? error["Error: ".Length..] : error);
                pin = own.Entry;
            }
            var description = (JsonArgs.String(item, "description") ?? "").Trim();
            tasks.Add(new Task1(description.Length > 0 ? description : $"task {index}", prompt, definition,
                JsonArgs.Bool(item, "sensitive", allSensitive) || context.PrivateSubagentsOnly, AgentTool.StepArgument(item), pin,
                AgentTool.FilesToChange(item["files"], definition, context)));
        }

        // The order: what each task waits for.
        var names = tasks.Select(t => t.Description).ToList();
        var after = new List<IReadOnlyList<int>>();
        for (var i = 0; i < array.Count; i++)
        {
            var (first, problem) = DelegatePlan.AfterFrom((array[i] as JsonObject)?["after"], i, names);
            if (problem is not null) return "Error: " + problem;
            after.Add(first!);
        }
        var (plan, planProblem) = DelegatePlan.Make(after, tasks.Select(t => t.Files).ToList());
        if (plan is null) return "Error: " + planProblem;
        // A task is given the reports of those it waits for: after a sensitive one, it has to stay private too.
        for (var round = 0; round < tasks.Count; round++)
        {
            for (var i = 0; i < tasks.Count; i++)
            {
                if (!tasks[i].Sensitive && plan.After[i].Any(t => tasks[t].Sensitive)) tasks[i] = tasks[i] with { Sensitive = true };
            }
        }

        var parallel = Math.Clamp(JsonArgs.Int(args, "max_parallel", DefaultParallel), 1, MaxTasks);
        // (Stopped half way, the engine reads what the subtasks had changed from ToolContext.FilesSoFar: each one's trace passes
        // its changes on.)
        var traces = tasks.Select(_ => new SubagentTrace(context.FilesSoFar)).ToList();
        var claimants = tasks.Select(t => AgentTool.ClaimantFor(t.Description, t.Sensitive, context)).ToList();
        IReadOnlyList<Ending> endings;
        try
        {
            endings = await RunAllAsync(tasks, plan, claimants, traces, parallel, context, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopped, but what the subtasks had changed by then stays changed, and shows as changed.
            return new ToolResult("Error: cancelled by user.") { Files = SubagentFiles.Merged(traces.Select(t => t.Files)) };
        }
        finally
        {
            // A task gives back what it had when it ends. One that had its files kept and was stopped before it got to work has
            // nobody else to do that.
            foreach (var claimant in claimants) context.Claims?.End(claimant);
        }
        // What the subtasks changed shows in the chat like the chat's own changes.
        return new ToolResult(Report(tasks, endings, context)) { Files = SubagentFiles.Merged(endings.Select(e => e.Outcome.Files)) };
    }

    /// <summary>Every report in the order the tasks were given, each with the files it changed; then what is left to do because
    /// agents had to keep off each other's files.</summary>
    private static string Report(List<Task1> tasks, IReadOnlyList<Ending> endings, ToolContext context)
    {
        var done = endings.Count(e => e.Outcome.Ok);
        var skipped = endings.Count(e => e.Skipped);
        var text = new StringBuilder($"Delegated {tasks.Count} task{(tasks.Count == 1 ? "" : "s")}: {done} finished, {tasks.Count - done - skipped} failed"
                                     + (skipped > 0 ? $", {skipped} skipped" : "") + ".\n");
        // How busy each server is now, after the header (results only: the descriptions stay stable).
        if (AgentTool.LoadLine(context) is { } load) text.Append('\n').Append(load).Append('\n');
        for (var i = 0; i < tasks.Count; i++)
        {
            var ending = endings[i];
            var details = ending.Outcome.Details();
            text.Append($"\n## {i + 1}. {tasks[i].Description} — {ending.Word}{(details.Length > 0 && !ending.Skipped ? " " + details : "")}\n");
            if (ending.Outcome.FallbackLine() is { } moved) text.Append(moved).Append('\n');
            text.Append(Clipped(ending.Outcome.Report, ReportChars)).Append('\n');
            if (SubagentFiles.Changed(ending.Outcome.Files, context.Workspace) is { } changed) text.Append('\n').Append(changed).Append('\n');
        }
        var left = endings.SelectMany((ending, i) => ending.Outcome.Refused.Select(r => $"- {r.Path}: task {i + 1} was to change it, but “{r.Holder}” had it")).ToList();
        if (left.Count > 0)
            text.Append("\n## Left for you\nThese files were not changed, because another agent had them at the time. See to them yourself:\n")
                .Append(string.Join("\n", left)).Append('\n');
        return text.ToString().TrimEnd();
    }

    private static string Clipped(string report, int limit) => report.Length > limit ? report[..limit] + "\n[… report truncated]" : report;

    /// <summary>Every subtask, at most <paramref name="parallel"/> at a time, in the order they were given as far as
    /// <paramref name="plan"/> allows. The others wait for their turn before they so much as register with the roster.</summary>
    private static async Task<IReadOnlyList<Ending>> RunAllAsync(List<Task1> tasks, DelegatePlan plan, List<Claimant> claimants,
                                                                 List<SubagentTrace> traces, int parallel, ToolContext context,
                                                                 CancellationToken cancellationToken)
    {
        var endings = new Ending?[tasks.Count];
        var waiting = Enumerable.Range(0, tasks.Count).ToList();
        var running = new Dictionary<Task<SubagentOutcome>, int>();
        while (true)
        {
            // Whose turn it is. (Again after a task is skipped: another may have waited for just that one.)
            var starting = new List<int>();
            var skipped = true;
            while (skipped)
            {
                skipped = false;
                var ended = endings.Select(e => e?.Outcome.Ok).ToList();
                foreach (var i in waiting)
                {
                    if (starting.Contains(i)) continue;
                    switch (plan.TurnOf(i, ended))
                    {
                        case DelegatePlan.Turn.Start:
                            if (running.Count + starting.Count < parallel) starting.Add(i);
                            break;
                        case DelegatePlan.Turn.Skip:
                            endings[i] = new Ending(Skipping(i, plan, tasks), Skipped: true);
                            ended[i] = false;
                            skipped = true;
                            break;
                    }
                }
                waiting.RemoveAll(i => endings[i] is not null);
            }
            waiting.RemoveAll(starting.Contains);
            // All of them entered first, so that each is told of the others and whose files are whose.
            foreach (var i in starting)
                AgentTool.Enter(claimants[i], tasks[i].Prompt, AgentTool.Kept(tasks[i].Files, context), background: false, tasks[i].Sensitive, context);
            foreach (var i in starting)
            {
                var task = tasks[i];
                var prompt = task.Prompt + Reports(i, plan, tasks, endings, context.Workspace);
                running[AgentTool.RunCoreAsync(prompt, task.Description, task.Definition, background: false, context, cancellationToken,
                    task.Sensitive, task.Step, task.Pin, task.Files, claimants[i], traces[i])] = i;
            }
            if (running.Count == 0) break;
            var finished = await Task.WhenAny(running.Keys).ConfigureAwait(false);
            var index = running[finished];
            running.Remove(finished);
            try
            {
                endings[index] = new Ending(await finished.ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                // Stopped: the others are stopped by the same token; wait for them so nothing still runs in this call's name.
                try { await Task.WhenAll(running.Keys).ConfigureAwait(false); } catch (Exception) { }
                throw;
            }
        }
        return endings.Select(e => e!).ToList();
    }

    /// <summary>The outcome of a task that isn't worth starting: it was to build on others, and none of those got done.</summary>
    private static SubagentOutcome Skipping(int index, DelegatePlan plan, List<Task1> tasks)
    {
        var needed = string.Join(", ", plan.After[index].Select(t => $"{t + 1}. {tasks[t].Description}"));
        var why = plan.After[index].Count == 1 ? "the task it had to wait for didn't get done" : "none of the tasks it had to wait for got done";
        return new SubagentOutcome(false, $"Not started: {why} ({needed}).", tasks[index].Definition.Name, null, TimeSpan.Zero);
    }

    /// <summary>What goes with the prompt of a task that waited for others: how each of those ended, and what it reported.</summary>
    private static string Reports(int index, DelegatePlan plan, List<Task1> tasks, Ending?[] endings, string workspace)
    {
        var needed = plan.After[index];
        if (needed.Count == 0) return "";
        var limit = Math.Min(PassedOnOne, PassedOnAll / needed.Count);
        var text = new StringBuilder($"\n\n[This task had to wait for {(needed.Count == 1 ? "another one, which has" : "others, which have")} ended. What they changed is in the workspace already. Their reports:]");
        foreach (var other in needed)
        {
            if (endings[other] is not { } ending) continue;
            text.Append($"\n\n## {tasks[other].Description} — {ending.Word}\n").Append(Clipped(ending.Outcome.Report, limit));
            if (SubagentFiles.Changed(ending.Outcome.Files, workspace) is { } changed) text.Append('\n').Append(changed);
        }
        return text.ToString();
    }
}
