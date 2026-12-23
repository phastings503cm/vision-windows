using CommunityToolkit.Mvvm.ComponentModel;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - Task lists, /goal loop, background agents, vault
//
// Every chat has its own task list. Start works that chat's tasks one at a time, top to bottom, in the
// chat itself, until the model declares each complete (or blocked): a task runs the same goal loop /goal
// does, with "decide and move on" wording, and sees the conversation so far. Lists in different chats
// are independent — several can run at once. Everything here runs on the UI thread, like the rest of
// AgentHost.

public sealed partial class AgentHost
{
    /// <summary>Every chat's task list (saved to %APPDATA%\Vision\task-queue.json).</summary>
    public TaskQueue Queue { get; private set; } = null!;
    /// <summary>Raised on the UI thread whenever a task list changes, or starts or stops running.</summary>
    public event Action? QueueChanged;

    /// <summary>One chat's task list being worked.</summary>
    private sealed class ChatQueueRun
    {
        /// <summary>False once Stop was pressed; the task in flight may still be winding down.</summary>
        public bool Running { get; set; } = true;
        public Task? Loop { get; set; }
        /// <summary>The task being worked right now (null while waiting for the chat to be free).</summary>
        public string? ActiveTaskId { get; set; }
        /// <summary>Started by itself for a task added with "Add to tasks" (not with Start): it says nothing when it runs dry.</summary>
        public bool Auto { get; init; }
    }

    /// <summary>Chat id → its list's run, while it runs or winds down.</summary>
    private readonly Dictionary<string, ChatQueueRun> _chatQueues = new();
    /// <summary>Session id → the task it is working.</summary>
    private readonly Dictionary<string, string> _queueSessions = new();
    /// <summary>When each chat's current task-list task began, so its end stops only the background processes the task
    /// started (keyed by chat; the task id guards against a newer task in the same chat).</summary>
    private readonly Dictionary<string, (string TaskId, DateTimeOffset Since)> _queueTaskSince = new();

    /// <summary>Some chat is working its task list.</summary>
    public bool QueueRunning => _chatQueues.Values.Any(r => r.Running);
    /// <summary>How many chats are working their task lists.</summary>
    public int QueueRunningCount => _chatQueues.Values.Count(r => r.Running);

    /// <summary><paramref name="chatId"/> is working its task list.</summary>
    public bool IsQueueRunning(string? chatId) => chatId is not null && _chatQueues.TryGetValue(chatId, out var run) && run.Running;

    /// <summary>Stop was pressed on <paramref name="chatId"/>'s list and its task in flight is still
    /// winding down; that task goes back in line when done.</summary>
    public bool IsQueueStopping(string? chatId) => chatId is not null && _chatQueues.TryGetValue(chatId, out var run) && !run.Running;

    /// <summary>The task <paramref name="chatId"/>'s list is working right now.</summary>
    public string? QueueActiveTask(string? chatId) =>
        chatId is not null && _chatQueues.TryGetValue(chatId, out var run) ? run.ActiveTaskId : null;

    /// <summary>After this many tasks in a row fail on errors, the chat's list pauses.</summary>
    public const int QueueMaxErroredTasks = 3;
    /// <summary>How many tasks one chat's agent may add to its list (queue_task).</summary>
    public const int MaxAgentQueuedTasksPerChat = 20;
    /// <summary>How many times in a row an idle chat picks itself up after background agents finish when that counts: with a turn
    /// cap, or when they bring nothing new (AgentHost.TurnCap.cs). Without a cap, agents that bring something new each time let
    /// a chat that coordinates subagents carry on as long as it needs; every message of the user's starts the count over.</summary>
    public const int MaxAutoContinuations = 3;

    /// <summary>Rounds in a row that may end because the agent kept repeating one action before a /goal gives
    /// up on it and asks the user for a different direction.</summary>
    public const int MaxStalledRounds = 3;

    /// <summary>How often a task waiting for its chat to be free looks again.</summary>
    public static TimeSpan QueueBusyPoll { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Pause before goal round n+1 after n errors (or empty replies) in a row.</summary>
    public Func<int, TimeSpan> GoalErrorBackoff { get; set; } = n => RequestRetry.Backoff(n + 1);

    // Credentials Vault
    public CredentialVault Vault { get; }
    /// <summary>Bumped whenever the vault changes, so open views reload.</summary>
    [ObservableProperty] private long _vaultRevision;
    private readonly Dictionary<string, VaultGrants> _vaultGrants = new();

    // Background agents
    private readonly Dictionary<string, BackgroundAgents> _backgroundPools = new();
    private readonly Dictionary<string, int> _autoContinuations = new();
    private readonly Dictionary<string, int> _agentQueuedCount = new();
    /// <summary>Chats the user pressed Stop in, or whose last turn stopped before its work was done (the turn cap, going in circles,
    /// short of what it said it would do), and that the user hasn't written to since: a background agent that finishes doesn't
    /// wake them.</summary>
    private readonly HashSet<string> _stoppedChats = new();
    /// <summary>Chats whose latest run ended by reporting a failure (its hand-back of finished agents is skipped).</summary>
    private readonly HashSet<string> _failedRuns = new();

    /// <summary>Session id → the route a retry moved the run onto (see <see cref="RerouteForRetryAsync"/>).</summary>
    private readonly Dictionary<string, ProviderProfile> _retryRoute = new();

    private readonly string _queueFile;

    /// <summary>The chat title tasks from before task lists were per chat are collected under.</summary>
    public const string EarlierTasksTitle = "📋 Earlier tasks";

    private void InitQueue()
    {
        Queue = new TaskQueue(_queueFile);
        Queue.Changed += () => _dispatcher.BeginInvoke(() => QueueChanged?.Invoke());
        if (Queue.LoadProblem is { } problem) Banner = problem;
        AdoptOrphanTasks();
        PausePromptTasksAtLaunch();
    }

    /// <summary>Tasks that belong to no chat — queued before task lists were per chat, or whose chat is
    /// gone — get a chat of their own (one per project folder), so they stay on a list that can run them.</summary>
    private void AdoptOrphanTasks()
    {
        var orphans = Queue.Tasks.Where(t => t.SessionId is null || Session(t.SessionId) is null).ToList();
        if (orphans.Count == 0) return;
        var homes = orphans.GroupBy(t => t.Cwd ?? "", StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var vm = NewSession(group.Key.Length == 0 ? null : group.Key, select: false);
                RenameSession(vm.Id, EarlierTasksTitle, TitleSource.Fixed);
                return (vm.Id, Tasks: group.ToList());
            })
            .ToList();
        Queue.Batch(q =>
        {
            foreach (var (chatId, tasks) in homes)
                foreach (var task in tasks)
                    q.AttachSession(task.Id, chatId);
        });
    }

    private void QueueStateChanged()
    {
        // A list running (or winding down) keeps the PC awake, between its tasks too.
        ReconcileKeepAwake();
        OnPropertyChanged(nameof(QueueRunning));
        OnPropertyChanged(nameof(QueueRunningCount));
        QueueChanged?.Invoke();
    }

    /// <summary>At launch: a chat's list that was running when the app quit (or crashed) resumes by itself;
    /// one the user deliberately stopped does not. Needs a configured model — a Spark that's down at
    /// launch must not fail a whole list.</summary>
    public void ResumeQueueIfNeeded()
    {
        if (!Config.IsConfigured) return;
        foreach (var chatId in Config.QueueResumeChats.ToList())
        {
            if (Session(chatId) is null || Queue.NextTaskFor(chatId) is null) Config.SetQueueResume(chatId, false);
            else StartQueue(chatId);
        }
    }

    // MARK: Editing a list

    /// <summary>Add a task to <paramref name="chatId"/>'s list (the back, or in front of its waiting tasks).</summary>
    public QueueTask QueueAdd(string chatId, string title, string details = "", bool atFront = false)
    {
        // The task runs in its chat: a project chat's folder is noted on it, while a chat without a project works in its
        // own scratch folder — the project open in the app has nothing to do with it.
        var cwd = Session(chatId) is { } chat ? chat.WorkspacePath : ProjectContext?.Root;
        var task = Queue.Add(title, details, atFront, cwd, chatId);
        return Queue.Find(task.Id) ?? task;
    }

    public void QueueUpdate(string id, string? title, string? details) => Queue.Update(id, title, details);

    public void QueueRemove(string id)
    {
        // A chat working this task stops it first. The store marks a running task skipped (keeping its
        // record), so the list moves on to the next task rather than pausing.
        var sessionId = _queueSessions.FirstOrDefault(p => p.Value == id).Key
                        ?? _chatQueues.FirstOrDefault(p => p.Value.ActiveTaskId == id).Key;
        var removed = Queue.Find(id);
        Queue.Remove(id);
        if (sessionId is not null) StopSession(sessionId, pauseTasks: false);
        // What a deleted prompt task kept goes with it (a running one stays as a skipped record and keeps them until then).
        if (removed is { Attachments.Count: > 0, SessionId: { } chat } && Queue.Find(id) is null)
            AttachmentStoreFor(chat).RemoveQueued(removed.Attachments);
    }

    /// <summary>Put a blocked, failed or skipped task back in line — at the front of its chat's list —
    /// without starting it.</summary>
    public void QueueRequeue(string id)
    {
        if (Queue.Find(id) is not { } task || task.Status is QueueTaskStatus.Running or QueueTaskStatus.Queued) return;
        Queue.Requeue(id, toFront: true);
    }

    public void QueueMoveBy(string id, int offset) => Queue.MoveBy(id, offset);
    public void QueueMoveBefore(string id, string? target) => Queue.MoveBefore(id, target);
    public void QueueMoveOnto(string id, string target) => Queue.MoveOnto(id, target);

    // MARK: Running a list

    /// <summary>Work <paramref name="chatId"/>'s task list: its waiting tasks one at a time, top to bottom,
    /// in that chat, until none are left, one is blocked, or the user stops it. A list that is already
    /// running is left alone; one still winding down from a Stop picks back up once that task has stopped.</summary>
    /// <param name="resumeOnLaunch">False when the list starts by itself for a task added with "Add to tasks": such a list
    /// never picks back up when Vision opens (its tasks wait for Resume).</param>
    public void StartQueue(string chatId, bool resumeOnLaunch = true)
    {
        if (Session(chatId) is not { } vm) return;
        // Start is also Resume for a paused list.
        _chatTasksPaused.Remove(chatId);
        if (!Config.IsConfigured)
        {
            ChatNote(vm, "No model is configured — run the setup wizard, then start the task list.", error: true);
            return;
        }
        // A plan whose terms allow only interactive use never works a task list (nor picks one up at the next launch) — except
        // the prompts the person queued with "Add to tasks", which run as their own next prompts.
        if (InteractiveOnlyRoute(vm) is { } interactive && Queue.NextTaskFor(chatId) is not { AsPrompt: true })
        {
            ChatNote(vm, QueueRefusal(interactive), error: true);
            Config.SetQueueResume(chatId, false);
            return;
        }
        if (IsQueueRunning(chatId)) return;
        var previous = _chatQueues.GetValueOrDefault(chatId);
        // A task still winding down from a Stop goes back in line, so a stopping list is not empty.
        if (Queue.NextTaskFor(chatId) is null && previous is null)
        {
            ChatNote(vm, "This chat's task list has nothing waiting — add a task first.");
            return;
        }
        var run = new ChatQueueRun { Auto = !resumeOnLaunch };
        _chatQueues[chatId] = run;
        Config.SetQueueResume(chatId, resumeOnLaunch);
        QueueStateChanged();
        run.Loop = RunAfterAsync(previous?.Loop);

        async Task RunAfterAsync(Task? before)
        {
            // A loop still winding down from a Stop finishes its cleanup first, so two loops never work
            // one chat's list at once.
            if (before is not null)
            {
                try
                {
                    await before;
                }
                catch (Exception)
                {
                    // Its own problem, already reported.
                }
            }
            await QueueRunLoopAsync(chatId, run);
        }
    }

    /// <summary>Stop <paramref name="chatId"/>'s list: cancel its task in flight and put it back in line. A
    /// deliberate stop is remembered, so a relaunch doesn't resume it.</summary>
    public void StopQueue(string chatId)
    {
        if (!_chatQueues.TryGetValue(chatId, out var run) || !run.Running) return;
        run.Running = false;
        Config.SetQueueResume(chatId, false);
        QueueStateChanged();
        // Only the list's own task: a turn the user started while the list waited is theirs to stop.
        if (run.ActiveTaskId is not null) StopSession(chatId);
    }

    /// <summary>Stop every chat's list.</summary>
    public void StopAllQueues()
    {
        foreach (var chatId in _chatQueues.Keys.ToList()) StopQueue(chatId);
    }

    /// <summary>Resume a blocked, failed (or skipped) task: it goes to the front of its chat's list and the
    /// list starts — or, if it is already running, the task is next.</summary>
    public void ResumeTask(string taskId)
    {
        if (Queue.Find(taskId) is not { } task || task.Status == QueueTaskStatus.Running || task.SessionId is not { } chatId
            || Session(chatId) is not { } vm) return;
        Queue.Requeue(taskId, toFront: true);
        Hydrate(vm);
        if (IsQueueRunning(chatId)) ChatNote(vm, $"“{task.Title}” is next on this chat's task list.");
        else StartQueue(chatId, resumeOnLaunch: !task.AsPrompt);
    }

    /// <summary>True while <paramref name="run"/> is still in charge of <paramref name="chatId"/>'s list.</summary>
    private bool QueueActive(string chatId, ChatQueueRun run) =>
        run.Running && _chatQueues.TryGetValue(chatId, out var current) && ReferenceEquals(current, run);

    private enum WorkOutcome { Finished, Errored, Blocked, Stopped }

    /// <summary>The prompt task that paused the list last, and why (shown by the list; the next Start clears it).</summary>
    private void PausePromptList(string chatId, string reason)
    {
        _chatTasksPaused[chatId] = reason;
        QueueStateChanged();
    }

    private async Task QueueRunLoopAsync(string chatId, ChatQueueRun run)
    {
        // (An unattended run must not stall because the PC went to sleep: a list that runs keeps it awake, see NeedsToStayAwake.)
        try
        {
            var erroredInARow = 0;
            while (QueueActive(chatId, run))
            {
                if (Queue.NextTaskFor(chatId) is not { } task) break;
                // A prompt added with "Add to tasks" runs as the chat's next prompt, as if the person sent it now; its ending
                // decides whether the list moves on.
                if (task.AsPrompt)
                {
                    // Held (a Stop, a failure, "Pause"): nothing new starts until Resume.
                    if (_chatTasksPaused.ContainsKey(chatId)) return;
                    var (promptOutcome, pause) = await WorkPromptTaskAsync(chatId, task.Id, run);
                    if (promptOutcome == WorkOutcome.Finished)
                    {
                        erroredInARow = 0;
                        continue;
                    }
                    if (pause is not null && QueueActive(chatId, run) && !_shuttingDown) PausePromptList(chatId, pause);
                    return;
                }
                // The chat's model was changed to an interactive-only plan while the list ran: stop before the next task (the
                // finally below forgets the list's resume-on-launch).
                if (InteractiveOnlyRoute(chatId) is { } interactive)
                {
                    ChatNote(chatId, QueueRefusal(interactive), error: true);
                    return;
                }
                var outcome = await WorkAsync(chatId, task.Id, run);
                switch (outcome)
                {
                    case WorkOutcome.Stopped:
                        // Stopped from the chat (Ctrl+.) rather than with the list's Stop: pause the same way.
                        if (QueueActive(chatId, run) && !_shuttingDown)
                            ChatNote(chatId, $"Task list paused — “{task.Title}” was stopped and is back in line. Press Start to continue.");
                        return;
                    case WorkOutcome.Blocked:
                        // The chat is waiting on the user's answer; the next task would talk over it.
                        return;
                    case WorkOutcome.Errored:
                        erroredInARow++;
                        if (erroredInARow >= QueueMaxErroredTasks && QueueActive(chatId, run))
                        {
                            ChatNote(chatId, $"Task list paused — {erroredInARow} tasks in a row failed on errors. " +
                                             "Check the errors above, then press Start to continue.", error: true);
                            return;
                        }
                        break;
                    case WorkOutcome.Finished:
                        erroredInARow = 0;
                        break;
                }
            }
            if (QueueActive(chatId, run) && !run.Auto && Queue.Stats(chatId) is { Finished: true } s)
                ChatNote(chatId, $"Task list done: {s.Completed} complete, {s.Failed} failed, {s.Blocked} blocked.");
            // Ran dry: a chat nobody is looking at lets its memory go once the list has let go of it (AgentHost.ChatLog.cs).
            if (QueueActive(chatId, run)) _ = _dispatcher.BeginInvoke(() => AfterTaskListRanDry(chatId), System.Windows.Threading.DispatcherPriority.Background);
        }
        catch (Exception error)
        {
            ChatNote(chatId, $"The task list stopped on an error: {Describe(error)}", error: true);
        }
        finally
        {
            if (_chatQueues.TryGetValue(chatId, out var current) && ReferenceEquals(current, run))
            {
                _chatQueues.Remove(chatId);
                // Ran dry, paused or stopped: nothing to pick up on relaunch (unless the app is quitting
                // mid-list).
                if (!_shuttingDown) Config.SetQueueResume(chatId, false);
                QueueStateChanged();
            }
        }
    }

    /// <summary>Something else is using this chat (a turn the user started, a command): the list waits
    /// rather than run two things in one chat.</summary>
    private bool IsBusy(SessionVM vm) => vm.Running || _runs.ContainsKey(vm.Id);

    /// <summary>The list may not start <paramref name="taskId"/> yet: the chat is busy, its first message still waits on its worktree
    /// (AgentHost.AutoWorktree.cs), or what its last turn finished is still to be merged (AgentHost.AutoMerge.cs) — and what the user
    /// sent too late for that turn to read goes right after it (AgentHost.SteeringKept.cs).</summary>
    private bool ListWaits(SessionVM vm, string taskId) =>
        IsBusy(vm) || FirstMessageWaits(vm, taskId) || MergePending(vm) || _leftoverAfterMerge.Contains(vm.Id);

    /// <summary>Wait for the chat to be free, then run one prompt task (see <see cref="WorkPromptAsync"/>).</summary>
    private async Task<(WorkOutcome, string?)> WorkPromptTaskAsync(string chatId, string taskId, ChatQueueRun run)
    {
        if (Session(chatId) is not { } vm) return (WorkOutcome.Stopped, null);
        // A long chat that was let go is read off the UI thread first (while its list runs it isn't let go again).
        await HydrateAwaitedAsync(vm);
        // Free means: no turn, no first message still waiting on its worktree, no finished work still to be merged, no permission
        // question waiting, no background agent still working, and the chat's own model server not switching models (another box
        // switching holds nothing back; this chat's box switching would refuse the prompt).
        while (ListWaits(vm, taskId) || vm.PendingGates.Count > 0 || vm.RunningBackgroundJobs.Count > 0 || ChatServerSwitching(vm))
        {
            if (!QueueActive(chatId, run) || !Sessions.Contains(vm) || _chatTasksPaused.ContainsKey(chatId)) return (WorkOutcome.Stopped, null);
            await Task.Delay(QueueBusyPoll);
        }
        if (!QueueActive(chatId, run) || !Sessions.Contains(vm) || _chatTasksPaused.ContainsKey(chatId)) return (WorkOutcome.Stopped, null);
        if (Queue.Find(taskId) is not { Status: QueueTaskStatus.Queued } task) return (WorkOutcome.Finished, null);
        // The task's own message, still waiting above the composer from the try before: this one takes its place.
        if (vm.WorktreeSetup is not null)
        {
            vm.WorktreeSetup = null;
            ForgetWaitingSend(chatId);
        }
        Hydrate(vm);
        return await WorkPromptAsync(vm, task, run);
    }

    /// <summary>Run one task's unattended goal loop in its chat, to a conclusion.</summary>
    private async Task<WorkOutcome> WorkAsync(string chatId, string taskId, ChatQueueRun run)
    {
        if (Session(chatId) is not { } vm) return WorkOutcome.Stopped;
        // A long chat that was let go is read off the UI thread first (while its list runs it isn't let go again).
        await HydrateAwaitedAsync(vm);
        // The user may be mid-turn in the chat, or have a first message waiting on its worktree: theirs goes first. So does the merge
        // of what the last turn finished.
        while (ListWaits(vm, taskId))
        {
            if (!QueueActive(chatId, run) || !Sessions.Contains(vm)) return WorkOutcome.Stopped;
            await Task.Delay(QueueBusyPoll);
        }
        if (!QueueActive(chatId, run) || !Sessions.Contains(vm)) return WorkOutcome.Stopped;
        if (Queue.Find(taskId) is not { Status: QueueTaskStatus.Queued } task) return WorkOutcome.Finished;

        // A chat the user hasn't opened since launch replays its timeline first.
        Hydrate(vm);
        // A task stopped, interrupted or blocked part-way picks up where it left off — if the model ever
        // got its kickoff (one that never arrived reads "not delivered", and the task starts afresh).
        var resuming = task.HasStarted && vm.Entries.Any(e => e is MessageEntryVM { Role: MessageRole.User } m
                                                              && (m.Text == TaskKickoffDisplay(task.GoalText, false)
                                                                  || m.Text == TaskKickoffDisplay(task.GoalText, true)));
        Queue.Start(taskId, chatId);
        _queueSessions[chatId] = taskId;
        _queueTaskSince[chatId] = (taskId, DateTimeOffset.Now);
        run.ActiveTaskId = taskId;
        QueueStateChanged();

        var generation = BeginRun(vm);
        // Somebody asked for this (the task list): an earlier goal's offer has passed.
        NoteAskedRun(vm, generation);
        var cts = new CancellationTokenSource();
        _runs[chatId] = cts;
        // The run finishing — or Force Stop (or deleting the chat) letting it go, when something in it never finishes.
        var end = BeginRunEnd(chatId);
        var finished = false;
        try
        {
            var work = RunTaskGoalAsync(vm, taskId, resuming, generation, cts.Token);
            finished = await Task.WhenAny(work, end.Task) == work;
            if (finished) await work;
        }
        finally
        {
            if (_runs.TryGetValue(chatId, out var current) && ReferenceEquals(current, cts)) _runs.Remove(chatId);
            if (_runEnds.TryGetValue(chatId, out var waiting) && ReferenceEquals(waiting, end)) _runEnds.Remove(chatId);
            // A run that was let go of may still be using its token: it is left to the garbage collector.
            if (finished) cts.Dispose();
        }

        var status = Queue.Find(taskId)?.Status;
        // Its timeline row ends with the task.
        var ended = status switch
        {
            QueueTaskStatus.Complete => vm.TurnPhase?.LastValidationFailure is not null ? PromptOutcome.Issues : PromptOutcome.Completed,
            QueueTaskStatus.Blocked => PromptOutcome.NeedsYou,
            QueueTaskStatus.Failed => PromptOutcome.Failed,
            _ => PromptOutcome.Stopped,
        };
        // (Force Stop closed the task's prompt itself; the chat may be on a new one by now.)
        if (IsCurrentRun(vm, generation))
        {
            if (ended == PromptOutcome.Stopped) PhasesAbandon(vm, "Stopped before finishing.", completed: false);
            FinishPrompt(vm, ended, Queue.Find(taskId)?.Log.LastOrDefault()?.Text);
        }
        FinishTaskSession(vm, taskId, run, generation);
        return status switch
        {
            QueueTaskStatus.Running => WorkOutcome.Stopped, // cancelled mid-way; FinishTaskSession requeued it
            QueueTaskStatus.Failed => WorkOutcome.Errored,
            QueueTaskStatus.Blocked => WorkOutcome.Blocked,
            _ => WorkOutcome.Finished,
        };
    }

    /// <summary>Stop the background processes <paramref name="taskId"/> (or, with null, the chat's current task) started in
    /// its chat, and only those. Returns how many were still running.</summary>
    private int StopTaskProcesses(string chatId, string? taskId = null) =>
        _queueTaskSince.TryGetValue(chatId, out var began) && (taskId is null || began.TaskId == taskId)
            ? ChatProcessManager.StopAll(chatId, began.Since)
            : 0;

    /// <summary>After a task's goal loop: reset the chat's live state and, if the task was cancelled
    /// mid-way, put it back in line exactly once. A run Force Stop already let go of only settles its task: the chat
    /// was reset then, and may be working again.</summary>
    private void FinishTaskSession(SessionVM vm, string taskId, ChatQueueRun run, int generation)
    {
        _queueSessions.Remove(vm.Id);
        if (IsCurrentRun(vm, generation))
        {
            EndRun(vm);
            Vision.Windows.MachineControl.Activity.EndRun(vm.Id);
            // The task is over: nothing it started in the background keeps going, servers included. A server the user
            // started in this chat before the task keeps serving (the task ran in the user's own chat).
            if (_backgroundPools.TryGetValue(vm.Id, out var pool)) pool.StopAll();
            StopTaskProcesses(vm.Id, taskId);
            Log.Touch(vm.Id);
            vm.UpdatedAt = DateTimeOffset.Now;
            SortSessions();
        }
        if (_queueTaskSince.TryGetValue(vm.Id, out var began) && began.TaskId == taskId) _queueTaskSince.Remove(vm.Id);
        if (run.ActiveTaskId == taskId) run.ActiveTaskId = null;
        if (Queue.Find(taskId)?.Status == QueueTaskStatus.Running) Queue.MarkStopped(taskId);
        QueueStateChanged();
    }

    /// <summary>Run the unattended goal loop for a task and record the outcome.</summary>
    private async Task RunTaskGoalAsync(SessionVM vm, string taskId, bool resuming, int generation, CancellationToken ct)
    {
        if (Queue.Find(taskId) is not { } task) return;
        // Tasks run the same phases as an interactive turn: the task's text is the prompt. A resumed task whose turn is still
        // on screen keeps it.
        if (!resuming || vm.TurnPhase is not { IsOver: false }) PhasesBegin(vm, task.GoalText);
        // A task-list task is planned work: it gets the plan card.
        MarkPlanned(vm, longRunning: true);
        BeginPrompt(vm, task.GoalText, PromptSource.Task);
        try
        {
            var outcome = await GoalLoopAsync(vm, generation, task.GoalText, auto: true, resuming, ct);
            // Deleted (skipped) while the last round finished: keep that verdict. Let go of by Force Stop or deleting the chat:
            // the task may already be running again in a newer run, whose verdict this isn't.
            if (!IsCurrentRun(vm, generation) || Queue.Find(taskId)?.Status != QueueTaskStatus.Running) return;
            switch (outcome)
            {
                case GoalOutcome.Complete:
                    Queue.Finish(taskId, QueueTaskStatus.Complete, sessionId: vm.Id);
                    PhasesAbandon(vm, "The task completed.", completed: true);
                    break;
                case GoalOutcome.Blocked blocked:
                    Queue.Finish(taskId, QueueTaskStatus.Blocked, blocked.Reason, vm.Id);
                    PhasesAbandon(vm, "Paused — the agent needs you: " + blocked.Reason, completed: false);
                    break;
                default:
                    return; // cancelled; FinishTaskSession puts it back in line
            }
            Settle(taskId, vm.Id);
        }
        catch (OperationCanceledException)
        {
            // Stopped by the user (or the chat was deleted): nothing to record.
        }
        catch (Exception error)
        {
            if (ct.IsCancellationRequested || !IsCurrentRun(vm, generation) || Queue.Find(taskId)?.Status != QueueTaskStatus.Running) return;
            var why = Describe(error);
            Queue.Finish(taskId, QueueTaskStatus.Failed, why, vm.Id);
            PhasesAbandon(vm, why, completed: false);
            vm.EndStreaming();
            vm.Note(why, MessageRole.Error);
            Log.RecordItem(vm.Id, "error", why, isError: true);
            NoteUnseenError(vm);
            Settle(taskId, vm.Id);
        }
    }

    /// <summary>Tell the chat how its task ended.</summary>
    private void Settle(string taskId, string sessionId)
    {
        if (Queue.Find(taskId) is not { } task || Session(sessionId) is not { } vm) return;
        string? text = task.Status switch
        {
            QueueTaskStatus.Complete =>
                $"✅ Task complete: “{task.Title}” — {task.Rounds} round{(task.Rounds == 1 ? "" : "s")}, {task.Duration()?.FormattedDuration() ?? "?"}"
                + (task.AvgTokensPerSecond() is { } rate ? $" · {Math.Round(rate):0} tokens/s avg" : "") + ".",
            QueueTaskStatus.Blocked =>
                $"⏸ Task blocked: “{task.Title}” — this chat's task list is paused. Answer here, then press Resume on the task (Task List panel, Ctrl+Shift+Q) to carry on.",
            QueueTaskStatus.Failed =>
                $"Task failed: “{task.Title}”. Fix what's needed in this chat, then press Resume on the task (Task List panel) to retry it.",
            _ => null,
        };
        if (text is null) return;
        ChatNote(vm, text, error: task.Status == QueueTaskStatus.Failed);
    }

    private void ChatNote(string chatId, string text, bool error = false)
    {
        if (Session(chatId) is { } vm) ChatNote(vm, text, error);
    }

    private void ChatNote(SessionVM vm, string text, bool error = false)
    {
        vm.Note(text, error ? MessageRole.Error : MessageRole.Notice);
        Log.RecordItem(vm.Id, error ? "error" : "notice", text, isError: error);
    }

    // MARK: - /goal

    /// <summary>How a goal loop ends. There is no round cap: only the model's verdict, the user's
    /// Stop, or an error retrying can't fix (thrown) end it.</summary>
    public abstract record GoalOutcome
    {
        public sealed record Complete : GoalOutcome;
        public sealed record Blocked(string Reason) : GoalOutcome;
        /// <summary>Cancelled by the user.</summary>
        public sealed record Stopped : GoalOutcome;
    }

    /// <summary>/goal: run rounds until the model writes GOAL_COMPLETE (or GOAL_BLOCKED), re-stating
    /// the goal every round so it survives compaction.</summary>
    /// <param name="progress">What the goal had done before it stopped (/goal-resume): the model is told, and the rounds
    /// carry on from there.</param>
    private async Task<GoalOutcome> RunGoalAsync(SessionVM vm, int generation, string goal, bool resuming, CancellationToken ct, string? reply = null,
                                                 IReadOnlyList<MessageAttachment>? attachments = null, GoalProgress? progress = null)
    {
        vm.LastGoal = goal;
        vm.BlockedGoal = null;
        var outcome = await GoalLoopAsync(vm, generation, goal, auto: false, resuming, ct, reply, attachments, progress);
        if (outcome is GoalOutcome.Complete) vm.LastGoal = null;
        // The agent needs the user: their next message is the answer, and the goal picks up from there.
        if (outcome is GoalOutcome.Blocked) vm.BlockedGoal = goal;
        // Stopped between rounds: report it like a Stop mid-round.
        if (outcome is GoalOutcome.Stopped) throw new OperationCanceledException(ct);
        return outcome;
    }

    /// <summary>The goal loop, interactive (/goal) or unattended (<paramref name="auto"/>, the task
    /// queue: "decide and move on" wording, and every round reports its tokens so the queue can log
    /// average speed).
    ///
    /// It keeps going round after round until the model declares the goal complete or blocked. Model
    /// outages never end it — the engine retries those until the server answers. Other errors (a
    /// request the server rejects, an overflow compaction couldn't fix) are retried as a fresh round
    /// after a pause; only <see cref="GoalProtocol.MaxConsecutiveErrors"/> of them in a row end the
    /// goal (thrown).</summary>
    /// <param name="generation">The token of the run the goal belongs to (<see cref="BeginRun"/>): once Force Stop has let that run go,
    /// nothing here touches the chat again. Handed down rather than read here, because the run may already have been let go.</param>
    private async Task<GoalOutcome> GoalLoopAsync(SessionVM vm, int generation, string goal, bool auto, bool resuming, CancellationToken ct,
                                                  string? reply = null, IReadOnlyList<MessageAttachment>? attachments = null,
                                                  GoalProgress? progress = null)
    {
        // Let go of before it started: no round.
        if (!IsCurrentRun(vm, generation)) return new GoalOutcome.Stopped();
        var started = DateTimeOffset.Now;
        // A goal brought back with /goal-resume counts on from the rounds it already ran.
        var round = progress is null ? 1 : progress.Rounds + 1;
        vm.Goal = new GoalState(goal, round, started);
        if (round > 1) PromptRound(vm, round);
        // (The PC stays awake while the chat works: see NeedsToStayAwake.)
        try
        {
            var kickedOff = false; // the kickoff reached the model's transcript
            var hitLimit = false;
            string? lastError = null;
            var errorsInARow = 0;
            var emptyInARow = 0; // rounds with no reply at all
            var markerMisplaced = false;
            var stalled = false;
            var stalledInARow = 0;
            // What the last round had already repeated when it used up its steps: the next one counts on from there, so a circle
            // that runs across rounds is noticed too (CircleWatch).
            CircleWatch? circles = null;
            // Validation sent the goal back: the next round is told why (see TurnValidation).
            string? validationFailure = null;
            (string? Failure, int Done, int Streak) lastValidation = (null, 0, 0);
            while (true)
            {
                if (ct.IsCancellationRequested) return new GoalOutcome.Stopped();
                // The chat was deleted, or Force Stop let this run go, while the last round finished: no more rounds.
                if (!Sessions.Contains(vm) || !IsCurrentRun(vm, generation)) return new GoalOutcome.Stopped();
                // Under an interactive-only plan, nothing runs without the user: a queue task not at all, a /goal one round at
                // a time (each reply of the user's takes it one round further).
                if ((auto || kickedOff) && InteractiveOnlyRoute(vm) is { } interactive)
                {
                    var why = auto ? QueueRefusal(interactive) : GoalRefusal(interactive);
                    Notice(why, error: auto);
                    return new GoalOutcome.Blocked(why);
                }
                string modelText, displayText;
                if (!kickedOff)
                {
                    if (auto)
                    {
                        modelText = resuming ? GoalProtocol.ResumeAuto(goal) : GoalProtocol.KickoffAuto(goal);
                        displayText = TaskKickoffDisplay(goal, resuming);
                    }
                    else if (reply is not null)
                    {
                        // The user answered the agent's question: their words are the message.
                        modelText = GoalProtocol.ResumeWithReply(goal, reply);
                        displayText = reply;
                    }
                    else
                    {
                        modelText = progress is not null ? GoalRecall.ResumeMessage(progress)
                            : resuming ? GoalProtocol.Resume(goal) : GoalProtocol.Kickoff(goal);
                        displayText = resuming ? $"🎯 /goal (resuming) {goal}" : $"🎯 /goal {goal}";
                    }
                }
                else if (validationFailure is not null)
                {
                    var attempt = (vm.TurnPhase?.Loopbacks ?? 1) + 1;
                    modelText = TurnValidation.LoopBackMessage(validationFailure, attempt) + "\n\n" +
                                (auto ? GoalProtocol.ContinuationAuto(goal, round, false, null, false, false)
                                      : GoalProtocol.Continuation(goal, round, false, null, false, false));
                    displayText = TurnValidation.LoopBackDisplay(attempt);
                    validationFailure = null;
                }
                else
                {
                    modelText = auto
                        ? GoalProtocol.ContinuationAuto(goal, round, hitLimit, lastError, markerMisplaced, stalled)
                        : GoalProtocol.Continuation(goal, round, hitLimit, lastError, markerMisplaced, stalled);
                    displayText = lastError is null ? $"↻ round {round}: keep going" : $"↻ round {round}: recover and keep going";
                }

                try
                {
                    // The first round looks up notes about the goal (or the user's answer); later ones don't.
                    var result = await TurnAsync(vm, generation, modelText, displayText, kickedOff ? [] : attachments ?? [], ct,
                        kickedOff ? null : reply ?? goal, circles,
                        planPart: kickedOff || resuming ? SessionVM.PlanPart.CarriesOn : SessionVM.PlanPart.SetsAside);
                    circles = result.HitIterationLimit ? result.Circles : null;
                    if (auto && _queueSessions.TryGetValue(vm.Id, out var taskId))
                        Queue.RecordRound(taskId, round, result.Usage?.PromptTokens ?? 0, result.Usage?.CompletionTokens ?? 0);
                    kickedOff = true;
                    errorsInARow = 0;
                    lastError = null;
                    hitLimit = result.HitIterationLimit;
                    stalled = result.Stalled;
                    stalledInARow = stalled ? stalledInARow + 1 : 0;
                    // A message the user sent while the round ended outranks its verdict: they asked for more (or for something
                    // else), so the goal goes another round, which reads the message first. (A round that only showed its work at
                    // the end, or whose last step had already looked for messages, leaves it waiting. Vision for macOS: goalLoop.)
                    // Not on Claude Code, which reads no messages while it works: no round would take it, so there it goes next once
                    // the goal is over, as after any turn, rather than send the goal round after round.
                    var steered = HasWaitingSteers(vm.Id) && !IsClaudeCodeChat(vm);
                    // A run cut off by the step limit is mid-work whatever it said.
                    if (!result.HitIterationLimit && !steered)
                    {
                        // The model's own signal (goal_complete / goal_blocked) first; the text markers are the
                        // fallback for models that don't call tools well.
                        var status = result.Goal ?? (stalled ? new GoalStatus.Working() : GoalProtocol.Status(result.LastReplyText));
                        switch (status)
                        {
                            case GoalStatus.Complete done:
                                // Validation first: an error the closing words report sends it back to work (unlimited by
                                // default, cappable, and stopped by the no-progress check).
                                var failed = PhasesValidateGoal(vm, done.Summary ?? result.LastReplyText, ref lastValidation, out var accept);
                                if (failed is not null && !accept)
                                {
                                    validationFailure = failed;
                                    Notice($"⚠️ Validation failed: {failed} — working on it again" +
                                           (vm.TurnPhase?.LoopbackCap is { } cap ? $" (capped at {cap} retries)." : "."));
                                    if (_queueSessions.TryGetValue(vm.Id, out var checkedTask)) Queue.Note(checkedTask, $"Validation failed ({failed}) — another round.");
                                    break;
                                }
                                if (!auto)
                                    Notice($"✅ Goal complete after {round} round{(round == 1 ? "" : "s")}" +
                                           (failed is null ? "." : $" — but validation still found a problem: {failed}.") +
                                           (done.Summary is { } summary ? "\n" + summary : ""));
                                // Something to look at? Offer a picture of it (AgentHost.GoalScreenshot.cs). All of the goal's work counts,
                                // also what it did before it was stopped and brought back.
                                OfferGoalScreenshot(vm, goal, GoalBegan(vm, goal, auto, started), generation);
                                return new GoalOutcome.Complete();
                            case GoalStatus.Blocked blocked:
                                if (!auto)
                                    Notice($"⏸ Goal paused — the agent needs you: {blocked.Reason}\nReply here and it carries on by itself (or send `/goal stop` to drop it).");
                                return new GoalOutcome.Blocked(blocked.Reason);
                        }
                    }
                    // Going in circles round after round: ask for a new direction rather than spin for ever.
                    if (stalledInARow >= MaxStalledRounds && !steered)
                    {
                        const string why = "I kept repeating the same action without getting anywhere. Tell me what to try differently.";
                        if (!auto) Notice($"⏸ Goal paused — the agent was going in circles.\nReply with a new direction and it carries on (or send `/goal stop` to drop it).");
                        return new GoalOutcome.Blocked(why);
                    }
                    // Named the marker but not where it counts: ask for it plainly.
                    markerMisplaced = !steered && !result.HitIterationLimit && GoalProtocol.MentionsMarker(result.LastReplyText);
                    // A model that keeps answering with nothing gets a growing pause between rounds
                    // instead of a hot loop.
                    if (string.IsNullOrWhiteSpace(result.LastReplyText) && !result.HitIterationLimit)
                    {
                        emptyInARow++;
                        if (emptyInARow >= 2) await Task.Delay(NonNegative(GoalErrorBackoff(emptyInARow - 1)), ct);
                    }
                    else
                    {
                        emptyInARow = 0;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (SensitivityRefusalException refused)
                {
                    // A Sensitive chat on a model it may not use: retrying can't help — the goal pauses until the person picks
                    // another model (or turns Sensitive off).
                    Notice(refused.Message, error: true);
                    return new GoalOutcome.Blocked(refused.Message);
                }
                catch (Exception error)
                {
                    if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                    // Retrying can't fix these: a Sensitive chat on a model it may not use, Claude Code missing, signed out, out
                    // of its plan's allowance, or in a folder whose own settings it can't leave out. Say so once.
                    if (error is SensitivityRefusalException or ClaudeCodeException { Failure.Permanent: true }) throw;
                    // The failed kickoff may still have reached the transcript (work was salvaged):
                    // carry on with continuations, not a restart.
                    if (!kickedOff && ReachedModel(vm.Id, modelText)) kickedOff = true;
                    markerMisplaced = false;
                    circles = null;
                    errorsInARow++;
                    var why = Describe(error);
                    if (errorsInARow >= GoalProtocol.MaxConsecutiveErrors)
                    {
                        // The user's answer to a paused goal never reached the model: the goal is still waiting for it. (One that
                        // did reach it is not — the goal failed after that, and a bare /goal picks it back up.)
                        if (!kickedOff && reply is not null) vm.BlockedGoal = goal;
                        throw;
                    }
                    var wait = NonNegative(GoalErrorBackoff(errorsInARow));
                    Notice($"Round {round} failed: {why}\nThe goal carries on — trying again in {(int)wait.TotalSeconds}s " +
                           $"({errorsInARow} of {GoalProtocol.MaxConsecutiveErrors - 1} retries).", error: true);
                    if (_queueSessions.TryGetValue(vm.Id, out var taskId))
                        Queue.Note(taskId, $"Round {round} failed ({TextUtil.Prefix(why, 160)}) — retrying.");
                    // Too long for the window even after in-run compaction: fold the conversation now
                    // so the next round fits.
                    if (error is LlmException { Kind: LlmErrorKind.Overflow })
                    {
                        try
                        {
                            await CompactSessionAsync(vm, null, ct);
                        }
                        catch (Exception) when (!ct.IsCancellationRequested)
                        {
                            // The next round reports whatever is still wrong.
                        }
                    }
                    lastError = why;
                    await Task.Delay(wait, ct);
                }
                round++;
                vm.Goal = new GoalState(goal, round, started);
                PromptRound(vm, round);
                PhasesStep(vm, $"Round {round} of the goal");
            }
        }
        finally
        {
            // Queue turns run outside RunTurnAsync, so clean up the same flags it does (only while the run is still the chat's).
            if (IsCurrentRun(vm, generation))
            {
                vm.Goal = null;
                vm.Activity = null;
                vm.Retry = null;
                vm.ClearReasoning();
                vm.EndStreaming();
            }
        }

        void Notice(string text, bool error = false)
        {
            vm.Note(text, error ? MessageRole.Error : MessageRole.Notice);
            Log.RecordItem(vm.Id, error ? "error" : "notice", text, isError: error);
        }
    }

    private static TimeSpan NonNegative(TimeSpan span) => span < TimeSpan.Zero ? TimeSpan.Zero : span;

    /// <summary>How a task's kickoff shows in its chat.</summary>
    private static string TaskKickoffDisplay(string goal, bool resuming) => resuming ? $"📋 Task (resuming): {goal}" : $"📋 Task: {goal}";

    /// <summary>The most recent /goal in a timeline (display form "🎯 /goal …"), so a bare /goal can
    /// resume it even after a relaunch.</summary>
    public static string? LastGoalIn(IEnumerable<ChatEntryVM> entries)
    {
        foreach (var entry in entries.Reverse())
        {
            if (entry is not MessageEntryVM message) continue;
            // The latest goal already finished, or was dropped or forgotten on purpose: nothing to resume.
            if (message.Role == MessageRole.Notice
                && (message.Text.StartsWith("✅ Goal complete", StringComparison.Ordinal) || message.Text.StartsWith("Dropped the goal", StringComparison.Ordinal)
                    || message.Text.StartsWith(GoalRecall.ForgottenPrefix, StringComparison.Ordinal)))
                return null;
            if (message.Role != MessageRole.User) continue;
            foreach (var prefix in new[] { "🎯 /goal (resuming) ", "🎯 /goal " })
            {
                if (!message.Text.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var goal = message.Text[prefix.Length..].Trim();
                return goal.Length == 0 ? null : goal;
            }
        }
        return null;
    }

    /// <summary>The goal a chat is paused on, read from its timeline (so it survives a restart): the newest goal notice is
    /// "⏸ Goal paused", and nothing came after it — no completion, drop or Stop, and no message from the user (a message sent
    /// while the goal is paused is its answer, so the pause is over even if the app closed before the goal finished).</summary>
    public static string? PausedGoalIn(IReadOnlyList<ChatEntryVM> entries)
    {
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            if (entries[i] is MessageEntryVM { Role: MessageRole.User }) return null;
            if (entries[i] is not MessageEntryVM { Role: MessageRole.Notice or MessageRole.Error } message) continue;
            if (message.Text.StartsWith("⏸ Goal paused", StringComparison.Ordinal)) return LastGoalIn(entries.Take(i));
            if (message.Text.StartsWith("✅ Goal complete", StringComparison.Ordinal)
                || message.Text.StartsWith("Dropped the goal", StringComparison.Ordinal)
                || message.Text.StartsWith(GoalRecall.ForgottenPrefix, StringComparison.Ordinal)
                || message.Text.StartsWith("Stopped.", StringComparison.Ordinal))
                return null;
        }
        return null;
    }

    /// <summary>How a prompt the model never received reads in the transcript.</summary>
    public const string UndeliveredPrefix = GoalRecall.UndeliveredPrefix;

    /// <summary>Turn a user entry the model never received into a notice. It keeps what the message carried: it is still the
    /// prompt's row, and Try Again sends its pictures again from there (<see cref="RetryPromptOf"/>).</summary>
    private void MarkUndelivered(SessionVM vm, string entryId)
    {
        var index = -1;
        for (var i = vm.Entries.Count - 1; i >= 0; i--)
        {
            if (vm.Entries[i].Id != entryId) continue;
            index = i;
            break;
        }
        if (index < 0 || vm.Entries[index] is not MessageEntryVM { Role: MessageRole.User } message) return;
        vm.Entries[index] = new MessageEntryVM(MessageRole.Notice, UndeliveredPrefix + message.Text, at: message.At) { Attachments = message.Attachments };
        if (vm.Loaded) Log.Resync(vm.Id, LogRows(vm.Entries, vm.Id));
        vm.NotifyContentChanged();
    }

    /// <summary>Between retries of a failed model call: ask the server again what it serves (a Spark
    /// swap changes the model id; the user may have fixed the provider in Settings). Returns a client
    /// for the new route when it differs from the one the run is on.</summary>
    private async Task<(ILlmClient Client, string Model)?> RerouteForRetryAsync(string sessionId)
    {
        ProviderProfile? profile;
        try
        {
            profile = await ResolveRouteAsync(Session(sessionId), force: true);
        }
        catch (Exception)
        {
            return null;
        }
        // The chat was deleted while the server was asked: nothing to move.
        if (profile is null || !IsLive(sessionId)) return null;
        var current = _retryRoute.TryGetValue(sessionId, out var moved) ? ProfileKey(moved)
            : _engineKeys.TryGetValue(sessionId, out var key) ? key.Profile : null;
        if (ProfileKey(profile) == current) return null;
        _retryRoute[sessionId] = profile;
        return (MakeChatClient(profile, sessionId), profile.Model);
    }

    // MARK: - Background agents

    private BackgroundAgents BackgroundPool(string sessionId)
    {
        if (_backgroundPools.TryGetValue(sessionId, out var existing)) return existing;
        // As many at once as the places that take this chat's subagents can work on (within reason), as they are set at the time.
        var pool = new BackgroundAgents(() => BackgroundAgents.Limit(SubagentPlaces(sessionId)));
        pool.Changed += job => _dispatcher.BeginInvoke(() => BackgroundJobChanged(job, sessionId));
        _backgroundPools[sessionId] = pool;
        return pool;
    }

    private void BackgroundJobChanged(BackgroundAgentJob job, string sessionId)
    {
        if (Session(sessionId) is not { } vm) return;
        vm.UpsertBackgroundJob(job);
        if (job.Status == BackgroundAgentStatus.Running) return;
        // What it changed belongs to the chat like the chat's own changes, also when it failed or was stopped.
        if (job.Files.Count > 0) BackgroundAgentChangedFiles(vm, job.Files);
        var verb = job.Status == BackgroundAgentStatus.Done ? "finished" : job.StatusWord;
        var text = $"🤖 Background agent {job.Id} “{job.Description}” {verb} after {job.Elapsed.FormattedDuration()}.";
        vm.Note(text);
        Log.RecordItem(sessionId, "notice", text);
        // A Stop never wakes the chat back up.
        if (job.Status != BackgroundAgentStatus.Stopped) ContinueAfterBackgroundAgents(vm);
        // The last of them is done, however it ended, and the chat doesn't carry on by itself: a merge that waited comes now.
        MergeWhenReady(sessionId);
    }

    /// <summary>An idle chat whose background agents have all finished picks the work back up by
    /// itself: the main agent gets their reports and carries on.</summary>
    private void ContinueAfterBackgroundAgents(SessionVM vm)
    {
        // Not while the chat is busy or on a server that is switching models: the reports stay unread and go to the model with
        // whatever happens next.
        if (vm.Running || _runs.ContainsKey(vm.Id) || _queueSessions.ContainsKey(vm.Id) || vm.RunningBackgroundJobs.Count > 0
            || !_backgroundPools.TryGetValue(vm.Id, out var pool) || !pool.HasUnreported
            || pool.WaitingToReport is not { Count: > 0 } waiting
            || ChatServerSwitching(vm)) return;
        // Waiting on the user (a paused goal, a Stop, a turn that stopped short), on an interactive-only plan, or the agents keep
        // bringing nothing new: the user is asked instead (AgentHost.TurnCap.cs).
        if (!MayCarryOnAfterAgents(vm, waiting)) return;
        // (The engine hands the reports over itself, at the start of the run: taken there they are put back if the run ends before
        // the model has replied, whatever ended it — a failure, a Stop.)
        StartRun(vm, ct => RunTurnAsync(vm, "🤖 Background agents finished — continuing", [], goal: null, modelText: AgentsFinishedModelText, ct, recall: false, automatic: true));
    }

    /// <summary>Whether a message's text is in the chat's model transcript (a turn that failed part-way may or may not have got it there).</summary>
    private bool ReachedModel(string sessionId, string modelText) =>
        _transcripts.GetValueOrDefault(sessionId) is { } transcript
        && transcript.Any(m => m.Role == Vision.Core.MessageRole.User && m.Content?.Contains(modelText, StringComparison.Ordinal) == true);

    public void StopBackgroundAgent(string sessionId, string id)
    {
        if (_backgroundPools.TryGetValue(sessionId, out var pool) && pool.Stop(id)) HearFinishedAgentsSoon(sessionId);
    }

    public void StopBackgroundAgents(string sessionId)
    {
        if (_backgroundPools.TryGetValue(sessionId, out var pool))
        {
            pool.StopAll();
            HearFinishedAgentsSoon(sessionId);
        }
    }

    /// <summary>Stopping an agent by hand ends the wait that kept the chat from hearing the others' reports: look again once the
    /// stop has been announced (a Stopped event itself never wakes a chat).</summary>
    private void HearFinishedAgentsSoon(string sessionId) =>
        _dispatcher.BeginInvoke(() =>
        {
            if (Session(sessionId) is { } vm) ContinueAfterBackgroundAgents(vm);
        });

    /// <summary>queue_task: the agent adds a task to its own chat's list.</summary>
    private string AgentQueueTask(string title, string details, bool front, bool start, string sessionId)
    {
        if (Session(sessionId) is not { } vm) return "Error: this chat is gone.";
        var count = _agentQueuedCount.GetValueOrDefault(sessionId);
        if (count >= MaxAgentQueuedTasksPerChat)
            return $"Error: this chat has already added {count} tasks to its list — the limit. Ask the user before adding more.";
        _agentQueuedCount[sessionId] = count + 1;
        var task = QueueAdd(sessionId, title, details, front);
        Queue.Note(task.Id, "Added by the agent.");
        var position = Queue.Position(task.Id) ?? 0;
        var output = $"Added “{task.Title}” to this chat's task list at #{position} ({Queue.QueuedCountFor(sessionId)} waiting).";
        if (IsQueueRunning(sessionId))
        {
            output += " The list is running; it gets to it in order, after the current task.";
        }
        else if (start)
        {
            StartQueue(sessionId);
            output += IsQueueRunning(sessionId) ? " Started the list: it begins once this turn is over."
                : InteractiveOnlyRoute(sessionId) is { } interactive ? $" The list couldn't start: {QueueRefusal(interactive)}"
                : " The list couldn't start (no model configured?).";
        }
        else
        {
            output += " The list isn't running — it starts when the user presses Start (or call queue_task with start: true).";
        }
        vm.Note($"📋 The agent added a task to this chat's list: “{task.Title}” (#{position}).");
        return output;
    }

    // MARK: - Vault

    private VaultGrants VaultGrantsFor(string sessionId)
    {
        if (_vaultGrants.TryGetValue(sessionId, out var existing)) return existing;
        var fresh = new VaultGrants();
        _vaultGrants[sessionId] = fresh;
        return fresh;
    }
}

/// <summary>Tool sets that live outside the core registry.</summary>
internal static class ExtraTools
{
    /// <summary>process_start/read/write/stop/list.</summary>
    public static IEnumerable<IToolExecutor> Processes() => ProcessTools.All();

    /// <summary>Screenshots, windows, UI trees, clicks and keystrokes, for one chat.</summary>
    public static IEnumerable<IToolExecutor> Machine(Vision.Windows.MachineChat chat) => Vision.Windows.MachineTools.All(chat);
}
