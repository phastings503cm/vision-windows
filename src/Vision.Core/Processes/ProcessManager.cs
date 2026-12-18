namespace Vision.Core;

// MARK: - The registry of live processes

/// <summary>Shared across engines and subagents: a process started by the main agent is readable by a
/// subagent, and survives engine rebuilds between turns. Each process belongs to the chat that started it
/// (its owner): the tools see only their own chat's, and the app ends a chat's processes when the chat is
/// deleted, when a task-list run in it ends, and with Stop all (<see cref="StopAll(string)"/>). A chat's own
/// Stop leaves them running on purpose — a dev server the user asked for keeps serving. The app calls
/// <see cref="StopAll()"/> on exit so nothing it started outlives it.</summary>
public sealed class ProcessManager
{
    public static ProcessManager Shared { get; } = new();

    /// <summary>The default output ring per process.</summary>
    public const int DefaultRingLimit = 512_000;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, BackgroundProcess> _processes = new(StringComparer.Ordinal);
    private readonly IProcessBackend _backend;
    private int _nextId = 1;
    /// <summary>Starts under way per owner, counted against the limits before their process is registered, so starts
    /// running at the same moment can't overshoot.</summary>
    private readonly Dictionary<string, int> _pending = new(StringComparer.Ordinal);
    private int _pendingTotal;

    public ProcessManager(IProcessBackend? backend = null)
    {
        _backend = backend ?? ProcessBackends.ForThisPlatform();
    }

    /// <summary>Output bytes kept per process; older output is dropped.</summary>
    public int RingLimit { get; init; } = DefaultRingLimit;

    /// <summary>Exited processes stay listed (and readable) for this long, then are dropped.</summary>
    public TimeSpan Retention { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>How long process_start waits for first output before returning (less when the process
    /// exits sooner).</summary>
    public TimeSpan StartSettle { get; init; } = TimeSpan.FromMilliseconds(700);

    /// <summary>How often a process_read `until` wait looks for new output.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>The most processes one chat may have running at once. Each holds a pseudo console (a conhost), a reader
    /// thread, an output ring of up to <see cref="RingLimit"/> bytes and whatever the program itself uses: past this, a
    /// model that keeps starting servers without stopping the old ones is told so instead of piling them up.</summary>
    public int PerOwnerLimit { get; init; } = 8;

    /// <summary>The most processes the whole app may have running at once.</summary>
    public int GlobalLimit { get; init; } = 40;

    /// <summary>The most exited processes one chat keeps listed (the newest), whatever their age. A chat that runs a test
    /// with process_start every minute would otherwise keep thirty of them, each with its output.</summary>
    public int ExitedPerOwner { get; init; } = 20;

    private static string Key(string? owner) => owner ?? "";

    /// <summary>Launch <paramref name="command"/> in <paramref name="shell"/> on its own terminal of the
    /// given size, for <paramref name="owner"/> (the chat starting it). Throws
    /// <see cref="ProcessLimitException"/> when the chat or the app already has as many running as it may,
    /// and another exception when the process cannot be started.</summary>
    public BackgroundProcess Start(string command, string workingDirectory,
                                   IReadOnlyDictionary<string, string>? environment = null,
                                   int cols = 160, int rows = 50, AgentShell? shell = null, string? description = null,
                                   string? owner = null)
    {
        var slot = Key(owner);
        string id;
        lock (_lock)
        {
            PruneLocked();
            var live = _processes.Values.Where(p => p.IsRunning).ToList();
            if (live.Count + _pendingTotal >= GlobalLimit) throw new ProcessLimitException(ProcessLimitKind.App, GlobalLimit);
            var mine = live.Count(p => Key(p.Owner) == slot) + _pending.GetValueOrDefault(slot);
            if (mine >= PerOwnerLimit) throw new ProcessLimitException(ProcessLimitKind.Chat, PerOwnerLimit);
            _pending[slot] = _pending.GetValueOrDefault(slot) + 1;
            _pendingTotal++;
            id = $"p{_nextId++}";
        }
        BackgroundProcess process;
        try
        {
            process = new BackgroundProcess(id, command, description, RingLimit, owner);
            var launch = new ProcessLaunch(command, workingDirectory, environment ?? new Dictionary<string, string>(),
                                           cols, rows, shell ?? AgentShell.Default);
            // The process is the sink, so output that arrives before Start returns is kept.
            var handle = _backend.Start(launch, process);
            process.Attach(handle);
            // The chat this process runs for owns it and what it starts (see ChatProcesses).
            ChatProcesses.Record(handle.ProcessId);
        }
        catch
        {
            lock (_lock) ReleaseLocked(slot);
            throw;
        }
        lock (_lock)
        {
            ReleaseLocked(slot);
            PruneLocked();
            _processes[id] = process;
        }
        return process;
    }

    private void ReleaseLocked(string slot)
    {
        var left = _pending.GetValueOrDefault(slot) - 1;
        if (left > 0) _pending[slot] = left;
        else _pending.Remove(slot);
        _pendingTotal--;
    }

    /// <summary>Any process by id, whoever owns it.</summary>
    public BackgroundProcess? Get(string id)
    {
        lock (_lock) return _processes.GetValueOrDefault(id.Trim());
    }

    /// <summary>The process with this id when <paramref name="owner"/> owns it. Another chat's id reads as unknown.</summary>
    public BackgroundProcess? Get(string id, string? owner) =>
        Get(id) is { } process && Key(process.Owner) == Key(owner) ? process : null;

    /// <summary>Every listed process, oldest first.</summary>
    public IReadOnlyList<BackgroundProcess> All()
    {
        lock (_lock)
        {
            PruneLocked();
            return _processes.Values.OrderBy(p => p.StartedAt).ThenBy(p => NumericId(p.Id)).ToList();
        }
    }

    /// <summary><paramref name="owner"/>'s processes, oldest first.</summary>
    public IReadOnlyList<BackgroundProcess> All(string? owner) => All().Where(p => Key(p.Owner) == Key(owner)).ToList();

    /// <summary>Stop one process; false when there is no such id.</summary>
    public bool Stop(string id, bool kill)
    {
        if (Get(id) is not { } process) return false;
        process.Stop(kill);
        return true;
    }

    /// <summary>Stop one of <paramref name="owner"/>'s processes; false when it has none by that id.</summary>
    public bool Stop(string id, bool kill, string? owner)
    {
        if (Get(id, owner) is not { } process) return false;
        process.Stop(kill);
        return true;
    }

    /// <summary>Everything <paramref name="owner"/> started: Ctrl+C, then the whole tree a moment later for what ignores
    /// it. They leave the list too — the chat they belonged to is gone or done, and nothing will read them again.
    /// Returns how many were still running.</summary>
    public int StopAll(string owner)
    {
        List<BackgroundProcess> mine;
        lock (_lock)
        {
            mine = _processes.Values.Where(p => string.Equals(p.Owner, owner, StringComparison.Ordinal)).ToList();
            foreach (var process in mine) _processes.Remove(process.Id);
        }
        var running = 0;
        foreach (var process in mine)
        {
            if (process.IsRunning) running++;
            process.Stop(kill: false);
        }
        return running;
    }

    /// <summary>What <paramref name="owner"/> started at or after <paramref name="since"/>, stopped and dropped as
    /// <see cref="StopAll(string)"/> does; what it started before keeps running. A task-list task runs in the user's own chat
    /// on Windows, so its end takes only what the task started, never a server the user had running there already.
    /// Returns how many were still running.</summary>
    public int StopAll(string owner, DateTimeOffset since)
    {
        List<BackgroundProcess> mine;
        lock (_lock)
        {
            mine = _processes.Values.Where(p => string.Equals(p.Owner, owner, StringComparison.Ordinal) && p.StartedAt >= since).ToList();
            foreach (var process in mine) _processes.Remove(process.Id);
        }
        var running = 0;
        foreach (var process in mine)
        {
            if (process.IsRunning) running++;
            process.Stop(kill: false);
        }
        return running;
    }

    /// <summary>End every running process at once (the app is quitting).</summary>
    public void StopAll()
    {
        List<BackgroundProcess> all;
        lock (_lock) all = [.. _processes.Values];
        foreach (var process in all) process.Stop(kill: true);
    }

    /// <summary>Drops processes that exited more than <see cref="Retention"/> ago (measured from the exit, so a
    /// long-running server that just crashed stays readable for the whole window), then, past each chat's
    /// <see cref="ExitedPerOwner"/>, the ones that exited longest ago.</summary>
    private void PruneLocked()
    {
        var now = DateTimeOffset.Now;
        var exitedByOwner = new Dictionary<string, List<(string Id, DateTimeOffset At)>>(StringComparer.Ordinal);
        foreach (var (id, process) in _processes.ToList())
        {
            if (process.ExitedAt is not { } exited) continue;
            if (now - exited > Retention)
            {
                _processes.Remove(id);
                continue;
            }
            var slot = Key(process.Owner);
            if (!exitedByOwner.TryGetValue(slot, out var list)) exitedByOwner[slot] = list = [];
            list.Add((id, exited));
        }
        foreach (var list in exitedByOwner.Values)
        {
            if (list.Count <= ExitedPerOwner) continue;
            foreach (var old in list.OrderByDescending(e => e.At).ThenByDescending(e => NumericId(e.Id)).Skip(Math.Max(0, ExitedPerOwner)))
                _processes.Remove(old.Id);
        }
    }

    private static int NumericId(string id) => int.TryParse(id.AsSpan(1), out var n) ? n : int.MaxValue;
}

/// <summary>Which limit stopped a process from starting.</summary>
public enum ProcessLimitKind
{
    /// <summary>The chat already has <see cref="ProcessManager.PerOwnerLimit"/> running.</summary>
    Chat,
    /// <summary>The app as a whole has <see cref="ProcessManager.GlobalLimit"/> running.</summary>
    App,
}

/// <summary>A background process was not started because a limit was reached; <see cref="Exception.Message"/> is what
/// the model is told.</summary>
public sealed class ProcessLimitException(ProcessLimitKind kind, int limit) : InvalidOperationException(Describe(kind, limit))
{
    public ProcessLimitKind Kind { get; } = kind;
    public int Limit { get; } = limit;

    public static string Describe(ProcessLimitKind kind, int limit) => kind == ProcessLimitKind.Chat
        ? $"Error: this chat already has {limit} background processes running, the most it may have. Stop one it no longer needs with process_stop (process_list shows them), then start this again."
        : $"Error: {limit} background processes are running across all chats, the most the app allows. Stop one this chat no longer needs with process_stop (process_list shows them), or try again later.";
}
