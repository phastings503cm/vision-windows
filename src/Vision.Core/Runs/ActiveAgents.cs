using System.Diagnostics;

namespace Vision.Core;

// MARK: - Active agents
//
// Everything that is working right now, across every chat and every mode: chats running a turn, chats on Claude Code,
// Agent mode threads, task-list runs and automations, and the subagents and background agents those started. The
// sidebar's "Active Agents" list shows it, grouped, with a stop for each that can be stopped (Vision for macOS 0.22).
//
// Nothing here keeps its own bookkeeping: the app describes each chat as an `ActiveAgentSource` (what it already tracks
// about the chat, its subagent roster and its background pool) and `ActiveAgents.Collect` turns that into the rows. It is
// pure, so the same chats always give the same list, in the same order. `RunningClock` remembers when each chat was first
// seen running, and `RefreshThrottle` keeps the list from redrawing more than a few times a second.

/// <summary>Where an active agent is listed. The order of the values is the order of the groups.</summary>
public enum ActiveAgentGroup
{
    Chats,
    Code,
    AgentThreads,
    Unattended,
    Subagents,
}

/// <summary>How an active agent is stopped on its own.</summary>
public enum ActiveAgentStopKind
{
    /// <summary>Stop the chat's turn (and everything it started).</summary>
    Session,
    /// <summary>Stop the chat's task list (its running task goes back in line).</summary>
    Queue,
    /// <summary>Stop one background agent of a chat.</summary>
    BackgroundJob,
}

public sealed record ActiveAgentStop(ActiveAgentStopKind Kind, string SessionId, string? JobId = null);

/// <summary>One thing that is working right now, as the "Active Agents" list shows it.</summary>
/// <param name="Id">Unique across the list: the chat's id, or the chat's id and the run's.</param>
/// <param name="SessionId">The chat that opens when the row is clicked: the agent's own, or the chat that started it.</param>
public sealed record ActiveAgent(string Id, ActiveAgentGroup Group, string Title, string SessionId)
{
    /// <summary>A second line of context: the subagent's type and its chat, "Queue task", "Automation".</summary>
    public string? Detail { get; init; }
    /// <summary>The model (for a subagent, the model server) it runs on, when known.</summary>
    public string? Model { get; init; }
    /// <summary>When it started working, for the elapsed time; null when unknown.</summary>
    public DateTimeOffset? StartedAt { get; init; }
    /// <summary>What it is doing right now ("Execution · Running grep", "Waiting for your permission").</summary>
    public string? Phase { get; init; }
    /// <summary>What the row's stop does. A foreground subagent runs inside its chat's turn, so its stop is the chat's own (the
    /// turn, or the task list working it). Null when nothing here can stop it.</summary>
    public ActiveAgentStop? Stop { get; init; }
    /// <summary>It is waiting for a yes or no.</summary>
    public bool NeedsAttention { get; init; }
}

/// <summary>Which of the app's lists a chat belongs to, and so which mode shows it.</summary>
public enum ActiveAgentPlace
{
    Chat,
    /// <summary>A chat a coding agent of its own runs (Claude Code).</summary>
    Code,
    AgentThread,
}

/// <summary>One chat, as the active-agents list needs to see it. The app fills it in from what it already tracks.</summary>
public sealed record ActiveAgentSource(string Id, string Title)
{
    public ActiveAgentPlace Place { get; init; }
    /// <summary>A turn is running in the chat.</summary>
    public bool Running { get; init; }
    public bool Stopping { get; init; }
    public bool WaitingForPermission { get; init; }
    public int? RetryAttempt { get; init; }
    /// <summary>A transient status line ("Compacting conversation…").</summary>
    public string? Activity { get; init; }
    public int? GoalRound { get; init; }
    public DateTimeOffset? GoalStartedAt { get; init; }
    /// <summary>The chat's turn phases: this turn's, or — after a Stop — still the last one's (see <see cref="ActiveAgents.IsStale"/>).</summary>
    public TurnPhase? Phase { get; init; }
    public DateTimeOffset? PhaseStartedAt { get; init; }
    /// <summary>The phase state is over (results, or ended early): it describes no running turn.</summary>
    public bool PhaseOver { get; init; }
    /// <summary>The tool call in flight.</summary>
    public string? RunningTool { get; init; }
    /// <summary>The model is reasoning.</summary>
    public bool Thinking { get; init; }
    /// <summary>When the chat was first seen running (see <see cref="RunningClock"/>).</summary>
    public DateTimeOffset? SeenRunningAt { get; init; }
    public string? Model { get; init; }
    /// <summary>The task-list task the chat is working, while it is one.</summary>
    public string? QueueTaskTitle { get; init; }
    /// <summary>The chat is an automation's run.</summary>
    public bool IsAutomation { get; init; }
    /// <summary>The chat's subagent roster (only the running ones are listed).</summary>
    public IReadOnlyList<AgentRunInfo> Runs { get; init; } = [];
    /// <summary>The chat's background pool (only the running ones are listed).</summary>
    public IReadOnlyList<BackgroundAgentJob> BackgroundJobs { get; init; } = [];

    /// <summary>Anything in this chat is working: its turn, a subagent, or a background agent.</summary>
    public bool HasActivity =>
        Running || Runs.Any(r => r.IsRunning) || BackgroundJobs.Any(j => j.Status == BackgroundAgentStatus.Running);
}

/// <summary>One group's agents, as the list shows them under a heading.</summary>
public sealed record ActiveAgentSection(ActiveAgentGroup Group, IReadOnlyList<ActiveAgent> Agents);

public static class ActiveAgents
{
    /// <summary>How far apart "seen starting" and a phase's own start may be before the phase counts as the last turn's.</summary>
    public static readonly TimeSpan DefaultSlack = TimeSpan.FromSeconds(3);

    public static string Label(this ActiveAgentGroup group) => group switch
    {
        ActiveAgentGroup.Chats => "Chats",
        ActiveAgentGroup.Code => "Code Agents",
        ActiveAgentGroup.AgentThreads => "Agent Threads",
        ActiveAgentGroup.Unattended => "Task Lists & Automations",
        _ => "Subagents & Background",
    };

    /// <summary>Every agent working in <paramref name="sources"/>, grouped (in group order) and, within a group, longest-running
    /// first, so a list that is open doesn't reshuffle as agents start.</summary>
    /// <param name="watchingSince">When the list began watching: a chat already running then may have started any time before.</param>
    public static IReadOnlyList<ActiveAgent> Collect(IEnumerable<ActiveAgentSource> sources, DateTimeOffset? watchingSince = null,
                                                     TimeSpan? slack = null)
    {
        var agents = new List<ActiveAgent>();
        foreach (var source in sources)
        {
            if (!source.HasActivity) continue;
            ActiveAgentStop? turnStop = null;
            if (source.Running)
            {
                var chat = ChatAgent(source, watchingSince ?? DateTimeOffset.MinValue, slack ?? DefaultSlack);
                agents.Add(chat);
                turnStop = chat.Stop;
            }
            agents.AddRange(Subagents(source, turnStop));
        }
        return agents
            .Select((agent, index) => (agent, index))
            .OrderBy(x => x.agent.Group)
            // Known starts first, oldest first; unknown ones keep the order they came in.
            .ThenBy(x => x.agent.StartedAt is null ? 1 : 0)
            .ThenBy(x => x.agent.StartedAt ?? DateTimeOffset.MinValue)
            .ThenBy(x => x.index)
            .Select(x => x.agent)
            .ToList();
    }

    /// <summary>The agents in group order, one section per group that has any.</summary>
    public static IReadOnlyList<ActiveAgentSection> Grouped(IEnumerable<ActiveAgent> agents)
    {
        var list = agents.ToList();
        return Enum.GetValues<ActiveAgentGroup>()
            .Select(group => new ActiveAgentSection(group, list.Where(a => a.Group == group).ToList()))
            .Where(section => section.Agents.Count > 0)
            .ToList();
    }

    /// <summary>Two lists show the same thing (records compare by value; the list itself by its items).</summary>
    public static bool Same(IReadOnlyList<ActiveAgent> a, IReadOnlyList<ActiveAgent> b) => a.SequenceEqual(b);

    /// <summary>What a chat's turn is doing, in a few words: the most telling thing it knows, first match wins.</summary>
    public static string Phase(bool waitingForPermission = false, bool stopping = false, int? retryAttempt = null,
                               string? activity = null, int? goalRound = null, TurnPhase? turnPhase = null,
                               string? runningTool = null, bool thinking = false)
    {
        if (waitingForPermission) return "Waiting for your permission";
        if (stopping) return "Stopping…";
        if (retryAttempt is { } attempt) return $"Retrying (attempt {attempt})";
        if (activity?.Trim() is { Length: > 0 } line) return line;
        var parts = new List<string>();
        if (goalRound is { } round) parts.Add($"Goal round {round}");
        if (turnPhase is { } phase && phase != TurnPhase.Results) parts.Add(phase.Label());
        if (runningTool is { Length: > 0 } tool) parts.Add($"Running {tool}");
        else if (thinking) parts.Add("Thinking");
        return parts.Count == 0 ? "Working" : string.Join(" · ", parts);
    }

    /// <summary>A stopped turn keeps its phases (they close out only when a turn completes), and some runs — /compact, a
    /// skill — begin no phases of their own: a start well before the run was seen starting is the last turn's, not this
    /// one's. A chat already running when the list began watching may have started any time before, so it is trusted.</summary>
    public static bool IsStale(DateTimeOffset? started, DateTimeOffset? seenRunning, DateTimeOffset watchingSince, TimeSpan slack) =>
        started is { } start && seenRunning is { } seen && seen > watchingSince + slack && start < seen - slack;

    // MARK: - Pieces

    private static ActiveAgent ChatAgent(ActiveAgentSource source, DateTimeOffset watchingSince, TimeSpan slack)
    {
        var phaseCurrent = source.Phase is { } phase && phase != TurnPhase.Results && !source.PhaseOver
                           && !IsStale(source.PhaseStartedAt, source.SeenRunningAt, watchingSince, slack);
        ActiveAgentGroup group;
        string? detail = null;
        var stop = new ActiveAgentStop(ActiveAgentStopKind.Session, source.Id);
        if (source.QueueTaskTitle is { } task)
        {
            group = ActiveAgentGroup.Unattended;
            detail = task == source.Title ? "Task list" : $"Task: {task}";
            stop = new ActiveAgentStop(ActiveAgentStopKind.Queue, source.Id);
        }
        else if (source.IsAutomation)
        {
            group = ActiveAgentGroup.Unattended;
            detail = "Automation";
        }
        else
        {
            group = source.Place switch
            {
                ActiveAgentPlace.Code => ActiveAgentGroup.Code,
                ActiveAgentPlace.AgentThread => ActiveAgentGroup.AgentThreads,
                _ => ActiveAgentGroup.Chats,
            };
        }
        return new ActiveAgent(source.Id, group, source.Title, source.Id)
        {
            Detail = detail,
            Model = source.Model,
            StartedAt = source.GoalStartedAt ?? (phaseCurrent ? source.PhaseStartedAt : null) ?? source.SeenRunningAt,
            Phase = Phase(source.WaitingForPermission, source.Stopping, source.RetryAttempt, source.Activity, source.GoalRound,
                phaseCurrent ? source.Phase : null, source.RunningTool, source.Thinking),
            Stop = stop,
            NeedsAttention = source.WaitingForPermission,
        };
    }

    /// <summary>The chat's running subagents, then any running background agent the roster doesn't know about. A background
    /// subagent is in both the roster (which knows its server and what it is doing) and the background pool (which can stop
    /// it); they share the description, so each pool job is matched once. A foreground subagent is part of its chat's turn
    /// and stops with it: its row stops the turn (<paramref name="turnStop"/>), as the activity list's does.</summary>
    private static IEnumerable<ActiveAgent> Subagents(ActiveAgentSource source, ActiveAgentStop? turnStop)
    {
        var unmatched = source.BackgroundJobs.Where(j => j.Status == BackgroundAgentStatus.Running).ToList();
        var agents = new List<ActiveAgent>();
        foreach (var run in source.Runs.Where(r => r.IsRunning))
        {
            var stop = run.Background ? null : turnStop;
            if (run.Background && unmatched.FindIndex(j => j.Description == run.Description) is var index and >= 0)
            {
                stop = new ActiveAgentStop(ActiveAgentStopKind.BackgroundJob, source.Id, unmatched[index].Id);
                unmatched.RemoveAt(index);
            }
            var kind = run.Background ? $"{run.AgentType}, in the background" : run.AgentType;
            agents.Add(new ActiveAgent($"{source.Id}/{run.Id}", ActiveAgentGroup.Subagents, run.Description, source.Id)
            {
                Detail = $"{kind} · from “{source.Title}”",
                Model = run.Route ?? run.Server ?? run.Model,
                StartedAt = run.StartedAt,
                Phase = run.Activity,
                Stop = stop,
            });
        }
        foreach (var job in unmatched)
        {
            agents.Add(new ActiveAgent($"{source.Id}/{job.Id}", ActiveAgentGroup.Subagents, job.Description, source.Id)
            {
                Detail = $"Background agent · from “{source.Title}”",
                StartedAt = job.StartedAt,
                Phase = "Working",
                Stop = new ActiveAgentStop(ActiveAgentStopKind.BackgroundJob, source.Id, job.Id),
            });
        }
        return agents;
    }
}

/// <summary>When each chat was first seen running: the elapsed clock for a turn that doesn't say when it began. Seeing a chat
/// idle forgets it, so its next run starts a fresh clock.</summary>
public sealed class RunningClock(Func<DateTimeOffset>? now = null)
{
    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.Now);
    private readonly Dictionary<string, DateTimeOffset> _since = new(StringComparer.Ordinal);

    /// <summary>When <paramref name="id"/> began running as far as this clock has seen; null (and forgotten) when it isn't.</summary>
    public DateTimeOffset? Seen(string id, bool running)
    {
        if (!running)
        {
            _since.Remove(id);
            return null;
        }
        if (_since.TryGetValue(id, out var since)) return since;
        var at = _now();
        _since[id] = at;
        return at;
    }

    /// <summary>Forget every chat: watching starts again, and a chat seen running before may have finished and started again
    /// unseen since (Mac 319ee89).</summary>
    public void Clear() => _since.Clear();

    /// <summary>Forget every chat not in <paramref name="ids"/> (deleted ones).</summary>
    public void Keep(IEnumerable<string> ids)
    {
        var keep = ids.ToHashSet(StringComparer.Ordinal);
        foreach (var gone in _since.Keys.Where(k => !keep.Contains(k)).ToList()) _since.Remove(gone);
    }
}

/// <summary>Refreshes on change, but at most one per <see cref="Interval"/>, however many changes arrive meanwhile. Measured on
/// a monotonic clock: a wall clock set back can't hold refreshes off, and no wait is ever longer than the interval.</summary>
public sealed class RefreshThrottle
{
    private static readonly TimeSpan MinimumWait = TimeSpan.FromMilliseconds(50);
    private readonly Func<TimeSpan> _clock;
    private TimeSpan? _last;

    /// <param name="clock">Monotonic time (default: a <see cref="Stopwatch"/> timestamp); tests pass their own.</param>
    public RefreshThrottle(TimeSpan interval, Func<TimeSpan>? clock = null)
    {
        Interval = interval;
        if (clock is null)
        {
            var origin = Stopwatch.GetTimestamp();
            clock = () => Stopwatch.GetElapsedTime(origin);
        }
        _clock = clock;
    }

    /// <summary>The shortest gap between two refreshes.</summary>
    public TimeSpan Interval { get; }

    /// <summary>A refresh is scheduled and hasn't run yet.</summary>
    public bool Pending { get; private set; }

    /// <summary>Something changed: how long to wait before refreshing, or null when a refresh is already on its way.</summary>
    public TimeSpan? Changed()
    {
        if (Pending) return null;
        Pending = true;
        if (_last is not { } last) return MinimumWait;
        var wait = Interval - (_clock() - last);
        return wait < MinimumWait ? MinimumWait : wait > Interval ? Interval : wait;
    }

    /// <summary>A refresh ran (scheduled or not).</summary>
    public void Refreshed()
    {
        Pending = false;
        _last = _clock();
    }

    /// <summary>Stopped watching: a scheduled refresh is dropped.</summary>
    public void Cancel() => Pending = false;
}
