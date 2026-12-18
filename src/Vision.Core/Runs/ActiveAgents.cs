namespace Vision.Core;

// MARK: - Active agents
//
// Everything that is working right now, across every chat and every mode: chats and code chats running a turn, Agent mode
// threads, task-list runs and automations, and the subagents and background agents those started. The sidebar's "Active
// Agents" list shows it, grouped, with a stop for each that can be stopped.
//
// Nothing here keeps its own bookkeeping: the app describes each chat as an ActiveAgentSource (what it already knows about the
// chat, its subagents and its background agents) and ActiveAgents.Collect turns that into the rows. It is pure, so the same
// chats always give the same list, in the same order. The same shape and words as Vision for macOS (ActiveAgents.swift).

/// <summary>Where an agent is listed. The order of the values is the order of the groups.</summary>
public enum ActiveAgentGroup
{
    Chats,
    Code,
    AgentThreads,
    Unattended,
    Subagents,
}

public static class ActiveAgentGroups
{
    /// <summary>The group's heading.</summary>
    public static string Label(this ActiveAgentGroup group) => group switch
    {
        ActiveAgentGroup.Chats => "Chats",
        ActiveAgentGroup.Code => "Code Agents",
        ActiveAgentGroup.AgentThreads => "Agent Threads",
        ActiveAgentGroup.Unattended => "Queue & Automations",
        _ => "Subagents & Background",
    };

    /// <summary>Every group, in display order.</summary>
    public static IReadOnlyList<ActiveAgentGroup> All { get; } =
        [ActiveAgentGroup.Chats, ActiveAgentGroup.Code, ActiveAgentGroup.AgentThreads, ActiveAgentGroup.Unattended, ActiveAgentGroup.Subagents];
}

/// <summary>How an agent is stopped, when it can be on its own.</summary>
public abstract record ActiveAgentStop
{
    /// <summary>Stop the chat's turn (and everything it started).</summary>
    public sealed record Session(string ChatId) : ActiveAgentStop;

    /// <summary>Stop the chat's task list (its running task goes back in line).</summary>
    public sealed record Queue(string ChatId) : ActiveAgentStop;

    /// <summary>Stop one background agent of a chat.</summary>
    public sealed record BackgroundJob(string ChatId, string JobId) : ActiveAgentStop;
}

/// <summary>One thing that is working right now, as the "Active Agents" list shows it. A record, so a list that didn't change
/// compares equal and the view can skip redrawing it.</summary>
/// <param name="Id">Unique across the list: the chat's id, or the chat's id and the run's.</param>
/// <param name="SessionId">The chat that opens when the row is clicked: the agent's own, or the chat that started the subagent.</param>
public sealed record ActiveAgent(string Id, ActiveAgentGroup Group, string Title, string SessionId)
{
    /// <summary>A second line of context: the subagent's type and its chat, "Queue task", "Automation".</summary>
    public string? Detail { get; init; }
    /// <summary>The model (or, for a subagent, the model server) it runs on, when known.</summary>
    public string? Model { get; init; }
    /// <summary>When it started working, for the elapsed time; null when unknown.</summary>
    public DateTimeOffset? StartedAt { get; init; }
    /// <summary>What it is doing right now ("Execution", "Running bash", "Waiting for your permission").</summary>
    public string? Phase { get; init; }
    /// <summary>Null when it can't be stopped on its own (a foreground subagent stops with its chat's turn).</summary>
    public ActiveAgentStop? Stop { get; init; }
    /// <summary>It is waiting for a yes or no.</summary>
    public bool NeedsAttention { get; init; }
    /// <summary>Set when its turn has shown no sign of life for a while (nothing streamed, no tool, no retry): when the last
    /// one came. The row says "no activity for N min" from it.</summary>
    public DateTimeOffset? QuietSince { get; init; }

    /// <summary>"no activity for 3 min", once the turn has been quiet for at least a minute at <paramref name="now"/>; null
    /// otherwise.</summary>
    public string? Inactivity(DateTimeOffset now) => RunActivity.Inactivity(QuietSince, now);
}

/// <summary>Which of the app's lists a chat belongs to.</summary>
public enum ActiveAgentPlace
{
    Chat,
    Code,
    AgentThread,
}

/// <summary>One chat, as the active-agents list needs to see it. The app fills it in from what it already tracks.</summary>
public sealed record ActiveAgentSource(string Id, string Title)
{
    public ActiveAgentPlace Place { get; init; } = ActiveAgentPlace.Chat;
    /// <summary>A turn is running in the chat.</summary>
    public bool Running { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    /// <summary>What the turn is doing (see <see cref="ActiveAgents.Phase"/>).</summary>
    public string? Phase { get; init; }
    public string? Model { get; init; }
    /// <summary>The task the chat's list is working, while it is one.</summary>
    public string? QueueTaskTitle { get; init; }
    /// <summary>The chat is an automation's run.</summary>
    public bool IsAutomation { get; init; }
    public bool WaitingForPermission { get; init; }
    /// <summary>When the turn last showed a sign of life, once it has been quiet for a while (see <see cref="ActiveAgent.QuietSince"/>).</summary>
    public DateTimeOffset? QuietSince { get; init; }
    /// <summary>The chat's subagents (running and finished; only the running ones are listed).</summary>
    public IReadOnlyList<AgentRunInfo> Runs { get; init; } = [];
    /// <summary>The chat's background agents (running and finished).</summary>
    public IReadOnlyList<BackgroundAgentJob> BackgroundJobs { get; init; } = [];

    /// <summary>Anything in this chat is working: its turn, a subagent, or a background agent.</summary>
    public bool HasActivity => Running || Runs.Any(r => r.IsRunning) || BackgroundJobs.Any(j => j.Status == BackgroundAgentStatus.Running);
}

public static class ActiveAgents
{
    /// <summary>Every agent working in <paramref name="sources"/>, grouped (in <see cref="ActiveAgentGroup"/> order) and, within
    /// a group, longest-running first (a known start before an unknown one, and otherwise in the order given), so a list that is
    /// open doesn't reshuffle as agents start.</summary>
    public static IReadOnlyList<ActiveAgent> Collect(IEnumerable<ActiveAgentSource> sources)
    {
        var agents = new List<ActiveAgent>();
        foreach (var source in sources)
        {
            if (!source.HasActivity) continue;
            if (source.Running) agents.Add(ChatAgent(source));
            agents.AddRange(Subagents(source));
        }
        return agents
            .Select((agent, index) => (Agent: agent, Index: index))
            .OrderBy(a => a.Agent.Group)
            .ThenBy(a => a.Agent.StartedAt is null ? 1 : 0)
            .ThenBy(a => a.Agent.StartedAt ?? DateTimeOffset.MinValue)
            .ThenBy(a => a.Index)
            .Select(a => a.Agent)
            .ToList();
    }

    /// <summary>The agents in group order, one section per group that has any.</summary>
    public static IReadOnlyList<(ActiveAgentGroup Group, IReadOnlyList<ActiveAgent> Agents)> Grouped(IReadOnlyList<ActiveAgent> agents)
    {
        var sections = new List<(ActiveAgentGroup, IReadOnlyList<ActiveAgent>)>();
        foreach (var group in ActiveAgentGroups.All)
        {
            var members = agents.Where(a => a.Group == group).ToList();
            if (members.Count > 0) sections.Add((group, members));
        }
        return sections;
    }

    /// <summary>What a chat's turn is doing, in a few words: the most telling thing it knows, first match wins.
    /// <paramref name="turnPhase"/> is the phase card's phase (null when the turn has none running); <paramref name="goalRound"/>
    /// is the /goal round.</summary>
    public static string Phase(bool waitingForPermission = false, bool stopping = false, int? retryAttempt = null, string? activity = null,
                               int? goalRound = null, TurnPhase? turnPhase = null, string? runningTool = null, bool thinking = false)
    {
        if (waitingForPermission) return "Waiting for your permission";
        if (stopping) return "Stopping…";
        if (retryAttempt is { } attempt) return $"Retrying (attempt {attempt})";
        if (activity?.Trim() is { Length: > 0 } doing) return doing;
        var parts = new List<string>();
        if (goalRound is { } round) parts.Add($"Goal round {round}");
        if (turnPhase is { } phase && phase != TurnPhase.Results) parts.Add(phase.Label());
        if (runningTool is { Length: > 0 } tool) parts.Add($"Running {tool}");
        else if (thinking) parts.Add("Thinking");
        return parts.Count == 0 ? "Working" : string.Join(" · ", parts);
    }

    // MARK: - Pieces

    private static ActiveAgent ChatAgent(ActiveAgentSource source)
    {
        ActiveAgentGroup group;
        string? detail = null;
        ActiveAgentStop stop;
        if (source.QueueTaskTitle is { } task)
        {
            group = ActiveAgentGroup.Unattended;
            detail = task == source.Title ? "Queue task" : $"Queue task: {task}";
            stop = new ActiveAgentStop.Queue(source.Id);
        }
        else if (source.IsAutomation)
        {
            group = ActiveAgentGroup.Unattended;
            detail = "Automation";
            stop = new ActiveAgentStop.Session(source.Id);
        }
        else
        {
            group = source.Place switch
            {
                ActiveAgentPlace.Code => ActiveAgentGroup.Code,
                ActiveAgentPlace.AgentThread => ActiveAgentGroup.AgentThreads,
                _ => ActiveAgentGroup.Chats,
            };
            stop = new ActiveAgentStop.Session(source.Id);
        }
        return new ActiveAgent(source.Id, group, source.Title, source.Id)
        {
            Detail = detail,
            Model = source.Model,
            StartedAt = source.StartedAt,
            Phase = source.Phase,
            Stop = stop,
            NeedsAttention = source.WaitingForPermission,
            QuietSince = source.QuietSince,
        };
    }

    /// <summary>The chat's running subagents, then any running background agent the subagent list doesn't know about. A
    /// background subagent is in both (the subagent list knows its server and what it is doing; the background pool can stop
    /// it); they share the description, so each pool job is matched once.</summary>
    private static IEnumerable<ActiveAgent> Subagents(ActiveAgentSource source)
    {
        var unmatched = source.BackgroundJobs.Where(j => j.Status == BackgroundAgentStatus.Running).ToList();
        var agents = new List<ActiveAgent>();
        foreach (var run in source.Runs.Where(r => r.IsRunning))
        {
            ActiveAgentStop? stop = null;
            if (run.Background && unmatched.FindIndex(j => j.Description == run.Description) is var index and >= 0)
            {
                stop = new ActiveAgentStop.BackgroundJob(source.Id, unmatched[index].Id);
                unmatched.RemoveAt(index);
            }
            var kind = run.Background ? $"{run.AgentType}, in the background" : run.AgentType;
            agents.Add(new ActiveAgent($"{source.Id}/{run.Id}", ActiveAgentGroup.Subagents, run.Description, source.Id)
            {
                Detail = $"{kind} · from “{source.Title}”",
                Model = run.PlacementLabel,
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
                Stop = new ActiveAgentStop.BackgroundJob(source.Id, job.Id),
            });
        }
        return agents;
    }
}

// MARK: - A turn the app quit in the middle of

/// <summary>What a chat cut off mid-turn by a quit or crash says at the next launch (Vision for macOS's interruptedNotice).</summary>
public static class InterruptedTurn
{
    public const string Prefix = "Interrupted:";

    /// <param name="taskResumes">The chat's task list picks its task back up by itself at this launch.</param>
    /// <param name="steerRestored">What was sent into the turn and not read yet is back in the chat's box.</param>
    public static string Notice(bool taskResumes, bool steerRestored)
    {
        var text = Prefix + " the app quit or crashed while this chat was working, so its last reply may be incomplete.";
        text += taskResumes
            ? " Its task is back in line and this chat's task list picks it up by itself."
            : " Send “continue” to pick it back up.";
        if (steerRestored) text += " What you sent into the turn that the agent hadn't read yet is back in the box.";
        return text;
    }
}
