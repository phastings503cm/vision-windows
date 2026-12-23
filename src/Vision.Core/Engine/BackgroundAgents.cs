namespace Vision.Core;

// MARK: - Background subagents
//
// agent with run_in_background: true starts a subagent that works while the main agent carries on
// (several can run in parallel — "explore the API layer" + "audit the tests" at once). Each chat owns
// one pool. The main agent checks on them with agent_status (optionally waiting), stops one with
// agent_stop, and is told automatically — as an automatic message in its next step — when one
// finishes. Stopping the chat stops its background agents too.

public enum BackgroundAgentStatus { Running, Done, Failed, Stopped }

/// <summary>One background subagent, as the pool reports it.</summary>
public sealed record BackgroundAgentJob(string Id, string Description, DateTimeOffset StartedAt)
{
    public DateTimeOffset? FinishedAt { get; init; }
    public BackgroundAgentStatus Status { get; init; } = BackgroundAgentStatus.Running;
    /// <summary>The subagent's final report (or the failure).</summary>
    public string? Report { get; init; }
    /// <summary>The files it changed, known once it has ended (also when it failed or was stopped).</summary>
    public IReadOnlyList<FileChange> Files { get; init; } = [];
    /// <summary>The files it could not change because another agent had them.</summary>
    public IReadOnlyList<RefusedFile> Refused { get; init; } = [];

    public TimeSpan Elapsed => (FinishedAt ?? DateTimeOffset.Now) - StartedAt;

    /// <summary>"running", "done", ... — the word the tools and notices use.</summary>
    public string StatusWord => Status.ToString().ToLowerInvariant();
}

public sealed class BackgroundAgents
{
    /// <summary>How many may run at once — the model servers have finite throughput. Asked anew for each launch: the servers can
    /// change while a chat is open.</summary>
    public int MaxConcurrent => Math.Max(1, _limit());
    private readonly Func<int> _limit;

    /// <summary>How many finished jobs a pool remembers. An orchestrating chat that runs for hours can start hundreds; past
    /// this, the oldest ones the main agent has already been given go (their reports are in its transcript).</summary>
    public const int MaxFinishedKept = 50;
    /// <summary>The longest report a job keeps, in characters. The notice the main agent gets clips at 6,000 anyway; the rest
    /// is kept for agent_status with an id, within reason.</summary>
    public const int MaxReportLength = 20_000;
    /// <summary>What a report cut to <see cref="MaxReportLength"/> ends with.</summary>
    public const string TruncatedNote = "\n[… report truncated]";

    /// <summary>Raised (on any thread) whenever a job starts, finishes or is stopped.</summary>
    public event Action<BackgroundAgentJob>? Changed;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, BackgroundAgentJob> _jobs = new();
    private readonly List<string> _order = [];
    private readonly Dictionary<string, CancellationTokenSource> _cancellers = new();
    /// <summary>Finished jobs whose result the main agent hasn't been given yet.</summary>
    private readonly List<string> _unreported = [];
    /// <summary>Says which files each running job has changed so far, and which it was refused.</summary>
    private readonly Dictionary<string, (Func<IReadOnlyList<FileChange>>? Files, Func<IReadOnlyList<RefusedFile>>? Refused)> _traces = new();
    /// <summary>Stopped jobs whose work hasn't come to its end yet: until then it may still have files (see <see cref="SettledAsync"/>).</summary>
    private readonly HashSet<string> _ending = new(StringComparer.Ordinal);
    private int _counter;

    public BackgroundAgents(int maxConcurrent = 4)
    {
        _limit = () => maxConcurrent;
    }

    /// <summary>A pool whose limit can change while it is in use: <paramref name="limit"/> is asked at each launch (on any
    /// thread, never with the pool's lock held).</summary>
    public BackgroundAgents(Func<int> limit) => _limit = limit;

    /// <summary>How many one chat may have in the background when the model servers take <paramref name="capacity"/> subagents
    /// at once: that many, but at least 4 (more than fit wait for a server) and at most 12.</summary>
    public static int Limit(int capacity) => Math.Min(Math.Max(capacity, 4), 12);

    public IReadOnlyList<BackgroundAgentJob> All
    {
        get
        {
            lock (_lock) return _order.Select(id => _jobs[id]).ToList();
        }
    }

    public IReadOnlyList<BackgroundAgentJob> Running => All.Where(j => j.Status == BackgroundAgentStatus.Running).ToList();

    public BackgroundAgentJob? Job(string id)
    {
        lock (_lock) return _jobs.GetValueOrDefault(id);
    }

    /// <summary>Start <paramref name="work"/> in the background. Returns the job, or an error message
    /// when too many are already running. The work gets a token that Stop cancels. <paramref name="files"/> is asked, as the job
    /// ends, which files it changed, and <paramref name="refused"/> which it could not.</summary>
    public (BackgroundAgentJob? Job, string? Error) Launch(string description,
                                                         Func<CancellationToken, Task<(bool Ok, string Report)>> work,
                                                         Func<IReadOnlyList<FileChange>>? files = null,
                                                         Func<IReadOnlyList<RefusedFile>>? refused = null)
    {
        BackgroundAgentJob job;
        var cts = new CancellationTokenSource();
        var maxConcurrent = MaxConcurrent;
        lock (_lock)
        {
            if (_jobs.Values.Count(j => j.Status == BackgroundAgentStatus.Running) >= maxConcurrent)
            {
                cts.Dispose();
                return (null, TooMany(maxConcurrent));
            }
            _counter++;
            job = new BackgroundAgentJob($"bg-{_counter}", description, DateTimeOffset.Now);
            _jobs[job.Id] = job;
            _order.Add(job.Id);
            _cancellers[job.Id] = cts;
            _traces[job.Id] = (files, refused);
        }
        Listeners.Raise(Changed, job);
        _ = Task.Run(async () =>
        {
            (bool Ok, string Report) outcome;
            try
            {
                outcome = await work(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                outcome = (false, "Stopped before it finished.");
            }
            catch (Exception ex)
            {
                outcome = (false, ex.Message);
            }
            Finish(job.Id, cts.IsCancellationRequested ? BackgroundAgentStatus.Stopped
                           : outcome.Ok ? BackgroundAgentStatus.Done : BackgroundAgentStatus.Failed, outcome.Report);
            Ended(job.Id);
        });
        return (job, null);
    }

    public static string TooMany(int max) =>
        $"{max} background agents are already running — wait for one (agent_status with wait_seconds) or stop one first.";

    /// <summary>Stop one job. Returns false when there is no such running job.</summary>
    public bool Stop(string id)
    {
        CancellationTokenSource? cts;
        lock (_lock)
        {
            if (_jobs.GetValueOrDefault(id)?.Status != BackgroundAgentStatus.Running) return false;
            cts = _cancellers.GetValueOrDefault(id);
            if (cts is not null) _ending.Add(id);
        }
        cts?.Cancel();
        Finish(id, BackgroundAgentStatus.Stopped, "Stopped before it finished.");
        return true;
    }

    public void StopAll()
    {
        foreach (var job in Running) Stop(job.Id);
    }

    /// <summary>Wait a moment for a stopped job's work to come to its end: only then has it given back the files it had, and
    /// whoever stopped it is likely to want one. False when it takes longer than <paramref name="timeout"/> (3 seconds).</summary>
    public async Task<bool> SettledAsync(string id, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromSeconds(3));
        while (IsEnding(id) && DateTimeOffset.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(20, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        return !IsEnding(id);
    }

    private bool IsEnding(string id)
    {
        lock (_lock) return _ending.Contains(id);
    }

    private void Ended(string id)
    {
        lock (_lock)
        {
            _ending.Remove(id);
            // The work is over: what it changed is known for good (a stopped job's list is read again here).
            if (_jobs.GetValueOrDefault(id) is { Status: BackgroundAgentStatus.Stopped } stopped && _traces.Remove(id, out var trace))
                _jobs[id] = stopped with { Files = trace.Files?.Invoke() ?? stopped.Files, Refused = trace.Refused?.Invoke() ?? stopped.Refused };
            else _traces.Remove(id);
        }
    }

    /// <summary>Wait until the job finishes or <paramref name="timeout"/> passes (cancellable).</summary>
    public async Task<BackgroundAgentJob?> WaitAsync(string id, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = DateTimeOffset.Now + (timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout);
        while (Job(id) is { Status: BackgroundAgentStatus.Running } && DateTimeOffset.Now < deadline
               && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        return Job(id);
    }

    /// <summary>The finished jobs the main agent hasn't seen yet, without marking them seen.</summary>
    public IReadOnlyList<BackgroundAgentJob> WaitingToReport
    {
        get
        {
            lock (_lock) return _unreported.Select(id => _jobs[id]).ToList();
        }
    }

    /// <summary>Finished jobs the main agent hasn't seen yet (marks them seen).</summary>
    public IReadOnlyList<BackgroundAgentJob> TakeUnreported()
    {
        lock (_lock)
        {
            var list = _unreported.Select(id => _jobs[id]).ToList();
            _unreported.Clear();
            return list;
        }
    }

    /// <summary>Jobs that were taken for the main agent but never reached it (the request failed before the model saw
    /// them): announce them again with the next message.</summary>
    public void Requeue(IEnumerable<BackgroundAgentJob> jobs)
    {
        lock (_lock)
        {
            foreach (var job in jobs)
            {
                var current = _jobs.GetValueOrDefault(job.Id);
                if (current is null || current.Status is BackgroundAgentStatus.Running or BackgroundAgentStatus.Stopped) continue;
                if (!_unreported.Contains(job.Id)) _unreported.Add(job.Id);
            }
        }
    }

    /// <summary>True when finished jobs are waiting to be handed to the main agent.</summary>
    public bool HasUnreported
    {
        get
        {
            lock (_lock) return _unreported.Count > 0;
        }
    }

    /// <summary>The main agent read this job's result (agent_status): don't announce it again.</summary>
    public void MarkReported(string id)
    {
        lock (_lock) _unreported.Remove(id);
    }

    private void Finish(string id, BackgroundAgentStatus status, string report)
    {
        BackgroundAgentJob? job;
        // Asked without the lock held: whoever answers may have a lock of its own.
        (Func<IReadOnlyList<FileChange>>? Files, Func<IReadOnlyList<RefusedFile>>? Refused) trace;
        lock (_lock) trace = _traces.GetValueOrDefault(id);
        var files = trace.Files?.Invoke() ?? [];
        var refused = trace.Refused?.Invoke() ?? [];
        lock (_lock)
        {
            if (_jobs.GetValueOrDefault(id) is not { Status: BackgroundAgentStatus.Running } current) return;
            job = current with { Status = status, FinishedAt = DateTimeOffset.Now, Report = Capped(report), Files = files, Refused = refused };
            _jobs[id] = job;
            if (_cancellers.Remove(id, out var cts)) cts.Dispose();
            if (status != BackgroundAgentStatus.Stopped) _unreported.Add(id);
            PruneFinishedLocked();
        }
        Listeners.Raise(Changed, job);
    }

    /// <summary>A report cut to <see cref="MaxReportLength"/> characters, saying so at the end (never between the two halves
    /// of a surrogate pair).</summary>
    public static string Capped(string report)
    {
        if (report.Length <= MaxReportLength) return report;
        var length = MaxReportLength;
        if (char.IsHighSurrogate(report[length - 1])) length--;
        return report[..length] + TruncatedNote;
    }

    /// <summary>Forget the oldest finished jobs beyond <see cref="MaxFinishedKept"/>, but never one still waiting to be given
    /// to the main agent. The caller holds the lock.</summary>
    private void PruneFinishedLocked()
    {
        var finished = _order.Where(id => _jobs[id].Status != BackgroundAgentStatus.Running).ToList();
        var excess = finished.Count - MaxFinishedKept;
        if (excess <= 0) return;
        var dropped = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in finished)
        {
            if (excess == 0) break;
            if (_unreported.Contains(id)) continue;
            dropped.Add(id);
            excess--;
        }
        if (dropped.Count == 0) return;
        _order.RemoveAll(dropped.Contains);
        foreach (var id in dropped) _jobs.Remove(id);
    }

    /// <summary>The jobs a chat shows (its background agents bar), bounded like the pool: every running job, and the newest
    /// <see cref="MaxFinishedKept"/> finished ones, in their order.</summary>
    public static IReadOnlyList<BackgroundAgentJob> TrimmedForDisplay(IReadOnlyList<BackgroundAgentJob> jobs)
    {
        var finished = jobs.Where(j => j.Status != BackgroundAgentStatus.Running).ToList();
        if (finished.Count <= MaxFinishedKept) return jobs;
        var dropped = finished.Take(finished.Count - MaxFinishedKept).Select(j => j.Id).ToHashSet(StringComparer.Ordinal);
        return jobs.Where(j => !dropped.Contains(j.Id)).ToList();
    }

    /// <summary>The automatic message the main agent gets when jobs finish: each one's report, and which files it changed and
    /// which it had to leave (named relative to <paramref name="workspace"/>).</summary>
    public static string Notice(IReadOnlyList<BackgroundAgentJob> finished, string? workspace = null)
    {
        var lines = new List<string>
        {
            $"[Automatic message: {(finished.Count == 1 ? "a background agent" : $"{finished.Count} background agents")} finished. Not from the user.]",
        };
        foreach (var job in finished)
        {
            var report = job.Report ?? "";
            var clipped = report.Length > 6_000 ? report[..6_000] + "\n[… report truncated]" : report;
            lines.Add($"\n## {job.Id} “{job.Description}” — {job.StatusWord} after {job.Elapsed.FormattedDuration()}\n{clipped}");
            if (SubagentFiles.Notes(job.Files, job.Refused, workspace) is { Length: > 0 } notes) lines.Add(notes);
        }
        return string.Join("\n", lines);
    }
}

// MARK: - Tools

public sealed class AgentStatusTool : IToolExecutor
{
    public const string ToolName = "agent_status";
    public string Name => ToolName;
    public ToolSpec Spec { get; } = new(ToolName,
        "Check on background subagents started with agent(run_in_background: true). Without an id, lists them all and how busy each subagent server is. With an id, returns that agent's full report when it has finished; pass wait_seconds to wait for it (up to 600) instead of polling.",
        """{"type":"object","properties":{"id":{"type":"string","description":"A background agent id, e.g. bg-1"},"wait_seconds":{"type":"integer","description":"Wait up to this many seconds for it to finish (max 600)"}}}""");

    public async Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        if (context.BackgroundAgents is not { } pool) return "Error: background agents aren't available here.";
        var args = JsonArgs.Object(arguments);
        var id = (JsonArgs.String(args, "id") ?? "").Trim();
        if (id.Length == 0)
        {
            var jobs = pool.All;
            if (jobs.Count == 0) return AgentTool.WithLoad("No background agents have been started in this chat.", context);
            var lines = jobs.Select(j =>
            {
                var line = $"- {j.Id} “{j.Description}”: {j.StatusWord}, {j.Elapsed.FormattedDuration()}";
                if (j.Status != BackgroundAgentStatus.Running && j.Report is { } r)
                    line += " — " + TextUtil.Prefix(r.Split('\n')[0], 120);
                return line;
            });
            return AgentTool.WithLoad("Background agents:\n" + string.Join("\n", lines)
                                      + "\nPass an id for a full report (and wait_seconds to wait for a running one).", context);
        }
        var wait = Math.Clamp(JsonArgs.Int(args, "wait_seconds", 0), 0, 600);
        if (await pool.WaitAsync(id, TimeSpan.FromSeconds(wait), cancellationToken).ConfigureAwait(false) is not { } job)
            return $"Error: no background agent {id}. agent_status without an id lists them.";
        if (job.Status == BackgroundAgentStatus.Running)
            return $"{job.Id} “{job.Description}” is still running ({job.Elapsed.FormattedDuration()}). Carry on with other work, or wait with wait_seconds.";
        pool.MarkReported(job.Id);
        var notes = SubagentFiles.Notes(job.Files, job.Refused, context.Workspace);
        return $"{job.Id} “{job.Description}” {job.StatusWord} after {job.Elapsed.FormattedDuration()}.\n\n{job.Report ?? "(no report)"}"
               + (notes.Length == 0 ? "" : "\n\n" + notes);
    }
}

public sealed class AgentStopTool : IToolExecutor
{
    public const string ToolName = "agent_stop";
    public string Name => ToolName;
    public ToolSpec Spec { get; } = new(ToolName,
        "Stop a running background subagent (e.g. it's no longer needed, or it's going the wrong way).",
        """{"type":"object","properties":{"id":{"type":"string","description":"The background agent id, e.g. bg-2"}},"required":["id"]}""");

    public async Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        if (context.BackgroundAgents is not { } pool) return "Error: background agents aren't available here.";
        var id = (JsonArgs.String(arguments, "id") ?? "").Trim();
        if (!pool.Stop(id)) return $"Error: {id} isn't a running background agent.";
        // What it had changed by now is there to stay, and its files are free once it is really gone.
        var gone = await pool.SettledAsync(id, cancellationToken: cancellationToken).ConfigureAwait(false);
        var job = pool.Job(id);
        var notes = SubagentFiles.Notes(job?.Files ?? [], job?.Refused ?? [], context.Workspace);
        return $"Stopped {id}." + (gone ? "" : " It is still finishing a step, so files it was changing may stay taken for a moment.")
               + (notes.Length == 0 ? "" : "\n\n" + notes);
    }
}

/// <summary>Adds work to this chat's task list — tasks the chat works by itself, one at a time, after
/// what it is doing now.</summary>
public sealed class QueueAddTool(Func<string, string, bool, bool, Task<string>> add) : IToolExecutor
{
    public const string ToolName = "queue_task";
    public string Name => ToolName;
    public ToolSpec Spec { get; } = new(ToolName,
        "Add a task to this chat's task list. Tasks on the list run in this chat, one after another, once the current work is done — each unattended, round after round, until the model declares it complete. Use it for follow-up work, e.g. 'write tests for the parser'. Give clear instructions: the task runs in this conversation, but later, possibly after it has been summarized. Set start to true to start working the list if it isn't running.",
        """{"type":"object","properties":{"title":{"type":"string","description":"Short title"},"details":{"type":"string","description":"Clear instructions for the task"},"front":{"type":"boolean","description":"Put it before the other waiting tasks"},"start":{"type":"boolean","description":"Start working the list if it isn't running"}},"required":["title","details"]}""");

    /// <summary>(title, details, front, start) → a message for the model.</summary>
    public Func<string, string, bool, bool, Task<string>> Add { get; } = add;

    public async Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var args = JsonArgs.Object(arguments);
        var title = (JsonArgs.String(args, "title") ?? "").Trim();
        var details = (JsonArgs.String(args, "details") ?? "").Trim();
        if (title.Length == 0) return "Error: title is required.";
        return await Add(title, details, JsonArgs.Bool(args, "front", false), JsonArgs.Bool(args, "start", false))
            .ConfigureAwait(false);
    }
}
