using Vision.Core;

namespace Vision.App.Model;

// MARK: - Active Agents: what the sidebar's list reads, and how a row stops
//
// The list keeps no bookkeeping of its own: each refresh reads what the chats already track (whether a turn runs, its phase,
// the tool in flight, the subagent roster, the background pool, the task list's task, the automation runs) and hands it to
// `ActiveAgents.Collect` in the core. `ActiveAgentsRegistry` decides when to read.

public sealed partial class AgentHost
{
    /// <summary>Each chat with anything working, as <see cref="ActiveAgents"/> sees it. An idle chat costs a few reads.</summary>
    /// <param name="seenRunning">When the chat was first seen running (see <see cref="RunningClock"/>).</param>
    public IReadOnlyList<ActiveAgentSource> ActiveAgentSources(Func<string, bool, DateTimeOffset?> seenRunning)
    {
        var sources = new List<ActiveAgentSource>();
        foreach (var vm in Sessions)
        {
            var running = vm.Running;
            var seen = seenRunning(vm.Id, running);
            var runs = vm.Agents.Where(a => a.IsRunning).ToList();
            var jobs = vm.RunningBackgroundJobs;
            if (!running && runs.Count == 0 && jobs.Count == 0) continue;
            var source = new ActiveAgentSource(vm.Id, vm.Title)
            {
                Place = vm.IsAgent ? ActiveAgentPlace.AgentThread : IsClaudeCodeChat(vm) ? ActiveAgentPlace.Code : ActiveAgentPlace.Chat,
                Running = running,
                Runs = runs,
                BackgroundJobs = jobs,
            };
            if (running)
            {
                var phase = vm.PhasesEnabled ? vm.TurnPhase : null;
                // The list's own task (not a turn the user started while the list waited).
                var task = QueueActiveTask(vm.Id) is { } taskId ? Queue.Find(taskId) : null;
                source = source with
                {
                    Stopping = vm.Stopping,
                    WaitingForPermission = vm.PendingGates.Count > 0,
                    RetryAttempt = vm.Retry?.Attempt,
                    Activity = vm.Activity,
                    GoalRound = vm.Goal?.Round,
                    GoalStartedAt = vm.Goal?.Started,
                    Phase = phase?.Phase,
                    PhaseStartedAt = phase?.StartedAt,
                    PhaseOver = phase?.IsOver ?? false,
                    RunningTool = vm.RunningTool?.Name,
                    Thinking = vm.ReasoningStarted is not null,
                    SeenRunningAt = seen,
                    Model = ActiveModel(vm),
                    QueueTaskTitle = task?.Title,
                    IsAutomation = IsAutomationRun(vm.Id),
                };
            }
            sources.Add(source);
        }
        return sources;
    }

    /// <summary>The model a running chat's turn is on: Claude Code by its own name, else the model the turn really went to (a
    /// retry may have moved it), else the chat's route's.</summary>
    private string? ActiveModel(SessionVM vm) =>
        IsClaudeCodeChat(vm) ? ModelLabelFor(vm) : vm.TurnModel ?? ModelLabelFor(vm);

    /// <summary>The chat is an automation's run, still going.</summary>
    public bool IsAutomationRun(string chatId)
    {
        lock (_automationLock) return _automationRuns.Values.Any(r => r.ChatId == chatId);
    }

    /// <summary>Stop one row of the Active Agents list, the way its own controls would.</summary>
    public void StopActiveAgent(ActiveAgent agent)
    {
        switch (agent.Stop)
        {
            case { Kind: ActiveAgentStopKind.Session, SessionId: var id }:
                StopSession(id);
                break;
            case { Kind: ActiveAgentStopKind.Queue, SessionId: var chatId }:
                // Stopping the list stops its task's turn; a task still winding down after an earlier Stop needs its chat stopped.
                StopQueue(chatId);
                StopSession(chatId);
                break;
            case { Kind: ActiveAgentStopKind.BackgroundJob, SessionId: var chatId, JobId: { } jobId }:
                StopBackgroundAgent(chatId, jobId);
                break;
        }
    }
}
