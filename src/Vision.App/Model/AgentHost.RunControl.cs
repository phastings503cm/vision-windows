using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - Run control
//
// The bookkeeping around a chat's runs, the way Vision for macOS keeps it (AppTransport's run control, RunControl.swift):
//  * the run token — each run gets one when it begins; whatever ends a run checks it first, so a run Force Stop (or deleting
//    the chat) let go of can't clear or write into what the chat does next
//  * Force Stop — a run still stopping 10 seconds after Stop is let go of at once: a fresh engine, a fresh steering inbox,
//    its task back in line
//  * keeping the PC awake — one hold, worked out from what is working every time, never counted up and down
//  * chats that need the user — a permission question waiting, an error nobody has seen — and how many there are
//  * the Active Agents list, the quit question's count, and what a launch settles after a quit or crash
// UI thread only, like the rest of AgentHost.

public sealed partial class AgentHost
{
    // MARK: Runs and the run token

    /// <summary>The token of the run whose engine works on this flow (set where the engine starts), so what the engine reports
    /// on its own thread — its todo list — is dropped once that run has been let go of.</summary>
    private static readonly AsyncLocal<int?> FlowRunToken = new();

    /// <summary>A chat starts working (a turn, a /goal, a task, /compact): it shows as running, and the run gets a token of its
    /// own. A <paramref name="turn"/> is also marked in the chat's file until it ends, so a quit or crash in the middle is
    /// noticed at the next launch.</summary>
    private int BeginRun(SessionVM vm, bool turn = true)
    {
        vm.Running = true;
        vm.Stopping = false;
        vm.StopRequestedAt = null;
        vm.RunGeneration++;
        if (turn) Log.SetTurnStarted(vm.Id, DateTimeOffset.Now);
        // While it runs, a long chat's changes are gathered for longer (ConversationLog.BeginTurn).
        Log.BeginTurn(vm.Id);
        ReconcileKeepAwake();
        // A picture-taking run Force Stop let go of gives back the screen access it was lent (AgentHost.GoalScreenshot.cs).
        DropStaleShotRun(vm);
        return vm.RunGeneration;
    }

    /// <summary>Whether the run that got <paramref name="generation"/> is still the chat's own.</summary>
    public bool IsCurrentRun(SessionVM vm, int generation) => vm.RunGeneration == generation;

    /// <summary>The live state every kind of run leaves behind, reset (and the turn's mark in the chat's file cleared).</summary>
    private void EndRun(SessionVM vm)
    {
        vm.Running = false;
        vm.Stopping = false;
        vm.StopRequestedAt = null;
        vm.Goal = null;
        vm.Activity = null;
        vm.Retry = null;
        vm.RunningTool = null;
        vm.ClearReasoning();
        vm.EndStreaming();
        if (Log.Session(vm.Id)?.TurnStartedAt is not null) Log.SetTurnStarted(vm.Id, null);
        // What the run did is written now, not after the delay.
        Log.EndTurn(vm.Id);
        ReconcileKeepAwake();
        // A goal the run left unfinished is offered again (AgentHost.GoalResume.cs).
        RefreshResumableGoal(vm);
    }

    /// <summary>An engine event, applied only while the run that sent it is still the chat's own.</summary>
    private void ApplyIfCurrent(EngineEvent evt, string sessionId, int generation)
    {
        if (Session(sessionId) is { } vm && IsCurrentRun(vm, generation)) Apply(evt, sessionId);
    }

    /// <summary>The engine's todo list, applied only while the run it came from is still the chat's own (the engine reports it on
    /// its own thread, where <see cref="FlowRunToken"/> says which run that is).</summary>
    private void ApplyTodosIfCurrent(string sessionId, IReadOnlyList<TodoItem> todos)
    {
        var token = FlowRunToken.Value;
        _dispatcher.BeginInvoke(() =>
        {
            // The text the run streamed before it set the plan shows first.
            DeliverRunEvents(sessionId);
            if (Session(sessionId) is { } vm && (token is null || IsCurrentRun(vm, token.Value)))
            {
                // Shown with a line for each step ticked off, and kept with the chat (AgentHost.Plan.cs).
                PlanArrived(vm, todos);
                // A step list is planned work: the plan card, and the plan panel once per chat (AgentHost.ConversationLook.cs).
                TodosArrived(vm, todos);
            }
        });
    }

    // MARK: The end of a run, as whoever waits for it sees it

    /// <summary>Chat id → the end of its run as a task list (or a prompt task) waits for it: the run finishing, or Force Stop (or
    /// deleting the chat) letting it go — after which the run itself may never finish. A completion source already resumes every
    /// waiter once, and a wait after it has finished returns at once.</summary>
    private readonly Dictionary<string, TaskCompletionSource> _runEnds = new(StringComparer.Ordinal);

    private TaskCompletionSource BeginRunEnd(string chatId)
    {
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _runEnds[chatId] = end;
        return end;
    }

    /// <summary>Whoever waits on the chat's run moves on now (Force Stop, the chat deleted).</summary>
    private void FinishRunEnd(string chatId)
    {
        if (_runEnds.Remove(chatId, out var end)) end.TrySetResult();
    }

    /// <summary>The run, or its end when it was let go of first.</summary>
    private async Task UntilRunEndsAsync(string chatId, Task run, TaskCompletionSource end)
    {
        try
        {
            if (await Task.WhenAny(run, end.Task) == run) await run;
        }
        finally
        {
            if (_runEnds.TryGetValue(chatId, out var current) && ReferenceEquals(current, end)) _runEnds.Remove(chatId);
        }
    }

    // MARK: Force Stop

    /// <summary>How long a run may wind down after Stop before Force Stop is offered.</summary>
    public static TimeSpan ForceStopDelay { get; set; } = TimeSpan.FromSeconds(10);

    public const string ForceStoppedNotice =
        "Force-stopped. Whatever was stuck may still finish in the background; nothing it does now reaches this chat.";

    /// <summary>Whether the chat has been stopping long enough that Force Stop is offered.</summary>
    public static bool OffersForceStop(SessionVM vm, DateTimeOffset now) =>
        vm is { Running: true, Stopping: true, StopRequestedAt: { } asked } && now - asked >= ForceStopDelay;

    /// <summary>Force Stop: the last resort for a run that Stop couldn't end (something in it ignores cancellation). The chat is
    /// let go of now — ready for the next message, with a fresh engine and its model memory rebuilt from the transcript — and the
    /// stuck run is left to finish by itself in the background. Its token no longer matches the chat's, so nothing it does
    /// afterwards reaches the chat: not its results, not its clean-up.</summary>
    public void ForceStopSession(string id)
    {
        if (Session(id) is not { Running: true } vm) return;
        vm.RunGeneration++;
        // Letting a run go is the user's own doing too: nothing it had to offer (a finished goal's picture) comes up later.
        NoteAskedRun(vm, vm.RunGeneration);
        ResolveAllGates(id, false);
        if (_runs.Remove(id, out var cts)) cts.Cancel();
        if (_backgroundPools.TryGetValue(id, out var pool)) pool.StopAll();
        DropDueMerge(id);
        // Unattended work ends here, so the servers and watchers it started go too, as when it ends by itself (FinishTaskSession,
        // EndAutomationRun) — whose clean-up a let-go run no longer reaches.
        if (_queueSessions.ContainsKey(id)) StopTaskProcesses(id);
        else if (IsAutomationChat(id)) StopChatProcesses(id);
        PhasesAbandon(vm, "Force-stopped.", completed: false);
        FinishPrompt(vm, PromptOutcome.Stopped, "Force-stopped.");
        FinishCheckpoint(vm);
        // A deliberate stop is not a pause for an answer.
        vm.BlockedGoal = null;
        EndAutomationRun(vm, "stopped", "Force-stopped.");
        // Whatever the stuck run had in hand is gone: the next turn builds its engine afresh and replays the transcript (which
        // shows everything the run did) as the model's memory.
        _engines.Remove(id);
        _engineKeys.Remove(id);
        _transcripts.Remove(id);
        _systemPrompts.Remove(id);
        _retryRoute.Remove(id);
        EndRun(vm);
        Vision.Windows.MachineControl.Activity.EndRun(id);
        Log.Touch(id);
        vm.UpdatedAt = DateTimeOffset.Now;
        SortSessions();
        vm.Note(ForceStoppedNotice);
        Log.RecordItem(id, "notice", ForceStoppedNotice);
        RefreshResumableGoal(vm);
        SettleLeftoverSteering(vm, sendNow: false);
        // The stuck engine still holds the chat's inbox: the next run gets one of its own, so a message sent into it can't be
        // taken by the old engine (whose events no longer reach the chat) and vanish.
        lock (_steering) _steering.Remove(id);
        // An automatic continuation that got stuck doesn't count against the user's next turn.
        _autoContinuations[id] = 0;
        // A task list waiting on this run moves on now: its task goes back in line.
        FinishRunEnd(id);
    }

    /// <summary>A chat is being deleted: it lets go of its run now, finished or not, so whatever is still unwinding can't write
    /// into it, an automation it ran can run again, and a task list waiting on it moves on.</summary>
    private void LetGoOfDeletedChat(string id)
    {
        if (Session(id) is { } vm)
        {
            vm.RunGeneration++;
            EndAutomationRun(vm, "stopped", "The chat was deleted.");
            // The run it let go no longer resets the chat on its way out, so it stops showing as working here. Its half-written
            // reply is not read aloud as it goes.
            Voice.SpeechReader.Shared.Hush(id);
            vm.Running = false;
            vm.Stopping = false;
            vm.StopRequestedAt = null;
            vm.Activity = null;
            vm.EndStreaming();
        }
        FinishRunEnd(id);
        lock (_steering) _steering.Remove(id);
        ForgetWaitingSteers(id);
        _returnedDrafts.Remove(id);
        _runningSince.Remove(id);
    }

    /// <summary>How long an unattended chat's permission question (a task-list task, an automation) waits before it is answered
    /// "no" — the same setting as <see cref="QueueGateTimeout"/>, by the name Vision for macOS gives it.</summary>
    public static TimeSpan UnattendedGateTimeout
    {
        get => QueueGateTimeout;
        set => QueueGateTimeout = value;
    }

    // MARK: Keeping the PC awake

    /// <summary>Whether one chat's work should hold off sleep: a turn that is working, its subagents, or background agents it
    /// launched. A turn that is only waiting for the user to answer a permission question doesn't: a question nobody answers for
    /// hours shouldn't keep the PC up that long. (Task lists and automations stay covered: their questions are answered for them
    /// after a few minutes.)</summary>
    public static bool KeepsPcAwake(bool running, bool waitingForPermission, bool subagentsWorking, int backgroundJobs) =>
        (running && (!waitingForPermission || subagentsWorking)) || backgroundJobs > 0;

    /// <summary>Whether anything should hold off sleep right now: a chat's work, a task list (between its tasks too), or an
    /// automation. Not a task list that can't go on until the user says what to do with the chat's first message (its worktree
    /// couldn't be made). Worked out from the state each time, never counted up and down, so nothing missed can keep the PC awake
    /// for good.</summary>
    public bool NeedsToStayAwake =>
        _chatQueues.Keys.Any(id => Session(id)?.WorktreeSetup is not WorktreeSetup.Failed) || AutomationChatIds.Count > 0
        || Sessions.Any(vm => KeepsPcAwake(vm.Running, vm.PendingGates.Count > 0, vm.Agents.Any(a => a.IsRunning), vm.RunningBackgroundJobs.Count));

    /// <summary>Holding off sleep right now.</summary>
    public bool IsKeepingAwake { get; private set; }

    /// <summary>Tests: called instead of Windows with true to hold off sleep and false to let go.</summary>
    public Action<bool>? KeepAwakeSetterForTesting { get; set; }

    private bool _watchingAwake;
    private DispatcherTimer? _keepAwakeCheck;

    /// <summary>Keep the hold in step with the work from now on (once; the app does this at launch): again whenever something
    /// <see cref="NeedsToStayAwake"/> reads changes, and every <paramref name="safety"/> (a minute) whatever happens, in case a
    /// change was missed.</summary>
    public void WatchKeepAwake(TimeSpan? safety = null)
    {
        if (_watchingAwake) return;
        _watchingAwake = true;
        _keepAwakeCheck = new DispatcherTimer(safety ?? TimeSpan.FromSeconds(60), DispatcherPriority.Background,
            (_, _) => ReconcileKeepAwake(), _dispatcher);
        _keepAwakeCheck.Start();
        ReconcileKeepAwake();
    }

    /// <summary>Stop following the work and let the PC sleep (the app closing, tests).</summary>
    public void StopWatchingKeepAwake()
    {
        _keepAwakeCheck?.Stop();
        _keepAwakeCheck = null;
        if (IsKeepingAwake) HoldAwake(false);
        _watchingAwake = false;
    }

    /// <summary>Begin or end the one hold when <see cref="NeedsToStayAwake"/> flips. The system doesn't idle-sleep while agents
    /// work, but the screen still turns off (no display request). Cheap and safe to call any number of times.</summary>
    public void ReconcileKeepAwake()
    {
        if (!_watchingAwake) return;
        // The hold belongs to the thread that sets it, so it is only ever set (and let go) on the UI thread.
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(ReconcileKeepAwake);
            return;
        }
        var needed = NeedsToStayAwake;
        if (needed != IsKeepingAwake) HoldAwake(needed);
    }

    private void HoldAwake(bool on)
    {
        IsKeepingAwake = on;
        if (KeepAwakeSetterForTesting is { } setter)
        {
            setter(on);
            return;
        }
        // The execution state belongs to the thread that sets it: always the UI thread, which lives as long as the app. One call
        // carries both holds — this one and Keep computer awake's (AgentHost.KeepAwake.cs) — since each call replaces the last.
        ApplyExecutionState();
        // Windows' power throttling (EcoQoS) slows a background window's threads; agents at work run at full speed.
        try
        {
            var state = new PowerThrottlingState { Version = 1, ControlMask = on ? PowerThrottlingExecutionSpeed : 0, StateMask = 0 };
            SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf<PowerThrottlingState>());
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            // Older Windows: no power throttling to opt out of.
        }
    }

    [Flags]
    private enum ExecutionState : uint
    {
        SystemRequired = 0x00000001,
        DisplayRequired = 0x00000002,
        Continuous = 0x80000000,
    }

    [DllImport("kernel32.dll")]
    private static extern ExecutionState SetThreadExecutionState(ExecutionState flags);

    private const int ProcessPowerThrottling = 4;
    private const uint PowerThrottlingExecutionSpeed = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr process, int informationClass, ref PowerThrottlingState information, uint size);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    // MARK: Chats that need the user

    /// <summary>Whether a chat needs the user: a permission question waiting for an answer, or a turn that ended in an error
    /// they haven't looked at yet.</summary>
    public static bool NeedsAttention(bool waitingForPermission, bool unseenError) => waitingForPermission || unseenError;

    /// <summary>How many chats need the user right now.</summary>
    public int ChatsNeedingAttention => Sessions.Count(vm => NeedsAttention(vm.PendingGates.Count > 0, vm.UnseenError));

    /// <summary><see cref="ChatsNeedingAttention"/>, kept: it changes only when the count does. The taskbar button's badge and
    /// its one flash follow it, so a chat waiting on the user is seen with the window in the background.</summary>
    public int AttentionCount { get; private set; }

    /// <summary>The old and the new count, whenever <see cref="AttentionCount"/> changes.</summary>
    public event Action<int, int>? AttentionChanged;

    /// <summary>Whether the user can see this chat right now (it is the open one and the window is in front): an error there needs
    /// no badge. The app sets it; tests replace it.</summary>
    public Func<string, bool> UserIsLooking { get; set; } = _ => false;

    private void RecountAttention()
    {
        var now = ChatsNeedingAttention;
        if (now == AttentionCount) return;
        var old = AttentionCount;
        AttentionCount = now;
        OnPropertyChanged(nameof(AttentionCount));
        AttentionChanged?.Invoke(old, now);
    }

    /// <summary>A turn in this chat ended in an error: unless the user is looking at it, it counts until the chat is opened.</summary>
    private void NoteUnseenError(SessionVM vm)
    {
        if (!UserIsLooking(vm.Id)) vm.UnseenError = true;
    }

    /// <summary>The user opened (or is looking at) the chat: its error has been seen.</summary>
    public void NoteOpened(SessionVM vm)
    {
        if (vm.UnseenError) vm.UnseenError = false;
    }

    // MARK: What quitting would cut off

    /// <summary>What quitting now would cut off, for the quit question: chats working (turns, tasks, automations), and background
    /// agents working in chats that aren't.</summary>
    public (int Chats, int BackgroundAgents) WorkAtRisk
    {
        get
        {
            var chats = 0;
            var agents = 0;
            foreach (var vm in Sessions)
            {
                if (vm.Running) chats++;
                else agents += vm.RunningBackgroundJobs.Count;
            }
            return (chats, agents);
        }
    }

    // MARK: Active Agents

    /// <summary>How far apart "first seen running" and a turn's own phase start may be before that phase is taken for an older
    /// turn's (the Mac's refresh interval plus two seconds).</summary>
    private static readonly TimeSpan ActiveAgentSlack = TimeSpan.FromSeconds(3);

    /// <summary>When each running chat began running: the elapsed clock for a run that doesn't say when it began.</summary>
    private readonly Dictionary<string, DateTimeOffset> _runningSince = new(StringComparer.Ordinal);
    /// <summary>When this host began watching the chats: a chat already running then may have started any time before.</summary>
    private DateTimeOffset _activeWatchingSince = DateTimeOffset.Now;

    /// <summary>Everything working right now, in every mode, grouped and ordered (see <see cref="ActiveAgents.Collect"/>).</summary>
    public IReadOnlyList<ActiveAgent> ActiveAgentList() =>
        ActiveAgents.Collect(ActiveAgentSources(Sessions,
            vm => _queueSessions.TryGetValue(vm.Id, out var taskId) ? Queue.Find(taskId)?.Title : null,
            ModelInUse, RunningSince, IsAutomationChat, _activeWatchingSince, ActiveAgentSlack));

    /// <summary>The model a chat is running on: a retry's backup, else what its turn resolved, else its own route's.</summary>
    public string? ModelInUse(SessionVM vm) =>
        _retryRoute.TryGetValue(vm.Id, out var moved) ? moved.Model
        : vm.TurnModel ?? (ChatRoute(vm) is { } route ? Effective(route).Model : null);

    /// <summary>When the chat's running turn began, by its phase card — null when the card is over, or is an earlier turn's (it
    /// began well before this run did: a stopped turn keeps its card, and /compact or /skill new begin none of their own).</summary>
    private DateTimeOffset? CurrentPhaseStart(SessionVM vm)
    {
        if (vm.TurnPhase is not { IsOver: false, StartedAt: { } start }) return null;
        return _runningSince.TryGetValue(vm.Id, out var since) && since > _activeWatchingSince + ActiveAgentSlack && start < since - ActiveAgentSlack
            ? null
            : start;
    }

    /// <summary>When <paramref name="id"/> began running; null forgets it (it stopped).</summary>
    private DateTimeOffset? RunningSince(string id, bool running)
    {
        if (!running)
        {
            _runningSince.Remove(id);
            return null;
        }
        if (_runningSince.TryGetValue(id, out var since)) return since;
        var now = DateTimeOffset.Now;
        _runningSince[id] = now;
        return now;
    }

    /// <summary>Which list a chat is in: an Agent mode thread, a chat with a project (Code), or a plain chat.</summary>
    public static ActiveAgentPlace PlaceOf(SessionVM vm) =>
        vm.IsAgent ? ActiveAgentPlace.AgentThread : vm.WorkspacePath is not null ? ActiveAgentPlace.Code : ActiveAgentPlace.Chat;

    /// <summary>Each chat as <see cref="ActiveAgents"/> sees it. An idle chat costs a few properties; the rest is read only once a
    /// chat works.</summary>
    internal static IReadOnlyList<ActiveAgentSource> ActiveAgentSources(IEnumerable<SessionVM> sessions, Func<SessionVM, string?> queueTask,
        Func<SessionVM, string?> model, Func<string, bool, DateTimeOffset?> runningSince, Func<string, bool> isAutomation,
        DateTimeOffset watchingSince, TimeSpan slack, Func<DateTimeOffset>? now = null)
    {
        var sources = new List<ActiveAgentSource>();
        foreach (var vm in sessions)
        {
            var running = vm.Running;
            var since = runningSince(vm.Id, running);
            var runs = vm.Agents.Where(a => a.IsRunning).ToList();
            var jobs = vm.RunningBackgroundJobs;
            if (!running && runs.Count == 0 && jobs.Count == 0) continue;
            var source = new ActiveAgentSource(vm.Id, vm.Title) { Place = PlaceOf(vm), Running = running, Runs = runs, BackgroundJobs = jobs };
            if (running)
            {
                var waiting = vm.PendingGates.Count > 0;
                // A turn's phase card stays after it ends, and some runs (/compact, /skill new) begin none of their own: a phase that
                // is over, or that started well before this run was seen starting, is the last turn's, not this one's.
                var phase = vm.TurnPhase is { IsOver: false } state
                            && !(since is { } seen && seen > watchingSince + slack && state.StartedAt is { } start && start < seen - slack)
                    ? state
                    : null;
                source = source with
                {
                    StartedAt = vm.Goal?.Started ?? phase?.StartedAt ?? since,
                    Phase = ActiveAgents.Phase(waiting, vm.Stopping, vm.Retry?.Attempt, vm.Activity, vm.Goal?.Round, vm.TurnPlanned ? phase?.Phase : null,
                        vm.RunningTool?.Name, vm.ReasoningStarted is not null),
                    Model = model(vm),
                    WaitingForPermission = waiting,
                    QueueTaskTitle = queueTask(vm),
                    IsAutomation = isAutomation(vm.Id),
                    // Only once the quiet is long enough to mention, so the list changes when a chat crosses that line.
                    QuietSince = vm.QuietFor(now?.Invoke() ?? DateTimeOffset.Now, SessionVM.InactiveAfter) is not null ? vm.LastProgressAt : null,
                };
            }
            sources.Add(source);
        }
        return sources;
    }

    /// <summary>Stop an active agent, the way its own controls would.</summary>
    public void StopActiveAgent(ActiveAgent agent)
    {
        switch (agent.Stop)
        {
            case ActiveAgentStop.Session session:
                StopSession(session.ChatId);
                break;
            case ActiveAgentStop.Queue queue:
                // Stopping the list stops its task's chat; a task still winding down after a Stop needs its chat stopped too.
                StopQueue(queue.ChatId);
                StopSession(queue.ChatId);
                break;
            case ActiveAgentStop.BackgroundJob job:
                StopBackgroundAgent(job.ChatId, job.JobId);
                break;
        }
    }

    // MARK: Following the chats

    /// <summary>At construction, once the chats and task lists are loaded: follow every chat's run state from now on, and settle
    /// what the last launch left behind — prompts still "running", messages sent into a turn that weren't read, turns cut off.</summary>
    private void InitRunControl()
    {
        _activeWatchingSince = DateTimeOffset.Now;
        foreach (var vm in Sessions) HookRunControl(vm);
        Sessions.CollectionChanged += OnSessionsChangedForRunControl;
        // Nothing runs yet, so every prompt still "running" is one the app quit or crashed during (off the UI thread: it reads
        // every chat's timeline file).
        var launch = DateTimeOffset.Now;
        var store = PromptStore;
        _ = Task.Run(() => store.SettleUnfinished(launch));
        var restored = RestoreWaitingSteers();
        MarkInterruptedTurns(restored);
        RecountAttention();
    }

    private void OnSessionsChangedForRunControl(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Move) return;
        foreach (SessionVM vm in e.NewItems ?? Array.Empty<SessionVM>()) HookRunControl(vm);
        foreach (SessionVM vm in e.OldItems ?? Array.Empty<SessionVM>())
        {
            UnhookRunControl(vm);
            _runningSince.Remove(vm.Id);
        }
        ReconcileKeepAwake();
        RecountAttention();
    }

    private void HookRunControl(SessionVM vm)
    {
        vm.PropertyChanged += OnRunControlSessionChanged;
        vm.PendingGates.CollectionChanged += OnRunControlWorkChanged;
        vm.Agents.CollectionChanged += OnRunControlWorkChanged;
        vm.BackgroundJobs.CollectionChanged += OnRunControlWorkChanged;
        if (vm.Running) _runningSince.TryAdd(vm.Id, DateTimeOffset.Now);
    }

    private void UnhookRunControl(SessionVM vm)
    {
        vm.PropertyChanged -= OnRunControlSessionChanged;
        vm.PendingGates.CollectionChanged -= OnRunControlWorkChanged;
        vm.Agents.CollectionChanged -= OnRunControlWorkChanged;
        vm.BackgroundJobs.CollectionChanged -= OnRunControlWorkChanged;
    }

    private void OnRunControlSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not SessionVM vm) return;
        switch (e.PropertyName)
        {
            case nameof(SessionVM.Running):
                if (vm.Running) _runningSince[vm.Id] = DateTimeOffset.Now;
                else _runningSince.Remove(vm.Id);
                ReconcileKeepAwake();
                break;
            case nameof(SessionVM.WorktreeSetup):
                // What the chat's list waits for changed (a list waiting on the user doesn't keep the PC awake).
                if (_chatQueues.ContainsKey(vm.Id)) QueueStateChanged();
                break;
            case nameof(SessionVM.UnseenError):
                RecountAttention();
                break;
        }
    }

    private void OnRunControlWorkChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        ReconcileKeepAwake();
        RecountAttention();
    }

    // MARK: What a launch settles

    /// <summary>At launch: chats whose file still says a turn was working (<see cref="LogSession.TurnStartedAt"/>) were cut off
    /// by a quit or crash. Each says so where it stopped — rather than ending at a tool call or an unanswered question as if it
    /// were finished — and the mark is cleared.</summary>
    private void MarkInterruptedTurns(IReadOnlySet<string> steersRestored)
    {
        foreach (var row in Log.List().Where(r => r.TurnStartedAt is not null).ToList())
        {
            // Its task list picks the task back up by itself when the list was running at the quit (and isn't a prompt task, which
            // waits for Resume).
            var resumes = Config.QueueResumeChats.Contains(row.Id)
                          && Queue.Tasks.Any(t => t.SessionId == row.Id && t is { Status: QueueTaskStatus.Queued, AsPrompt: false });
            var text = InterruptedTurn.Notice(resumes, steersRestored.Contains(row.Id));
            Log.RecordItem(row.Id, "notice", text);
            Log.SetTurnStarted(row.Id, null);
            // Already on screen (the chat opened at launch): the notice shows there too.
            if (Session(row.Id) is { } vm && vm.Entries.Count > 0) vm.Note(text);
        }
    }
}
