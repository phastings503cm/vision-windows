using System.IO;
using System.Windows.Threading;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - Running the automations
//
// The scheduler's math is in the core (AutomationScheduler); this is the app side: a timer that asks what is due, opens
// each run's own chat, sends the prompt as an unattended goal, and records how it went. A run is exactly a `/goal` —
// round after round until the model declares it done — in its own chat with its own context window, as on the Mac.
//
// AutomationRunner is deliberately small: it owns no UI. The Automations view observes StoreChanged and RunFinished.

public sealed partial class AgentHost
{
    private readonly AutomationScheduler _automationScheduler = new();
    private AutomationStore _automations = new();
    private System.Threading.Timer? _automationTimer;
    private readonly Lock _automationLock = new();
    private readonly Dictionary<string, (Automation Automation, string ChatId, DateTimeOffset Started)> _automationRuns = new(StringComparer.Ordinal);

    /// <summary>The automation list (the same object the Automations view edits).</summary>
    public AutomationStore Automations => _automations;

    /// <summary>The scheduler's pure math over the current list (the calendar asks it for what is coming).</summary>
    public AutomationScheduler AutomationSchedule => _automationScheduler;

    /// <summary>Where the list is saved (tests point it elsewhere).</summary>
    public string AutomationPath { get; private set; } = Vision.Core.AutomationFile.DefaultPath;

    /// <summary>Raised when the list changed (a run recorded, an automation added or edited).</summary>
    public event Action? AutomationsChanged;

    /// <summary>Raised when a run finishes: the automation, how it went, and its chat.</summary>
    public event Action<Automation, string, string?>? AutomationRunFinished;

    /// <summary>Raised when a run starts (the calendar and the list follow it).</summary>
    public event Action<Automation, string>? AutomationStarted;

    /// <summary>Turn the automation runner on: load the list and start polling. Off in tests that don't want a timer.</summary>
    public void StartAutomations(string? file = null, bool tick = true)
    {
        AutomationPath = file ?? Vision.Core.AutomationFile.DefaultPath;
        _automations = Vision.Core.AutomationFile.Load(AutomationPath) ?? new AutomationStore();
        _automationScheduler.ReplaceStore(_automations);
        if (!tick) return;
        // Every fifteen seconds is plenty for a minute-resolution schedule, and costs nothing while nothing is due.
        _automationTimer = new System.Threading.Timer(_ => TickAutomations(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15));
    }

    public void StopAutomations()
    {
        _disposed = true;
        _automationTimer?.Dispose();
        _automationTimer = null;
    }

    /// <summary>Save the list (the view calls this after an edit).</summary>
    public void SaveAutomations()
    {
        try { Vision.Core.AutomationFile.Save(_automations, AutomationPath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _dispatcher.BeginInvoke(() => Broadcast("The automations couldn't be saved: " + error.Message, error: true));
        }
        _automationScheduler.ReplaceStore(_automations);
        _dispatcher.BeginInvoke(() => AutomationsChanged?.Invoke());
    }

    /// <summary>Add or replace an automation, and save.</summary>
    public void PutAutomation(Automation automation)
    {
        if (_automations.Automation(automation.Id) is null) _automations.Add(automation);
        else _automations.Update(automation);
        SaveAutomations();
    }

    public void RemoveAutomation(string id)
    {
        _automations.Remove(id);
        SaveAutomations();
    }

    public void ToggleAutomation(string id)
    {
        _automations.Toggle(id);
        SaveAutomations();
    }

    /// <summary>Every automation with its next run, for `list_scheduled_tasks`.</summary>
    public IReadOnlyList<(Automation Automation, DateTimeOffset? Next)> ScheduledTasks() =>
        _automations.Automations
            .Select(a => (a, a.Enabled ? _automationScheduler.NextRun(a, DateTimeOffset.Now) : (DateTimeOffset?)null))
            .ToList();

    /// <summary>What is coming in the next <paramref name="days"/> (the calendar's data).</summary>
    public IReadOnlyList<(DateTimeOffset At, Automation Automation)> UpcomingAutomations(int days = 35) =>
        _automationScheduler.Upcoming(DateTimeOffset.Now, TimeSpan.FromDays(days));

    /// <summary>One poll: every enabled automation whose time has come is started in its own chat.</summary>
    public void TickAutomations()
    {
        if (_disposed) return;
        IReadOnlyList<Automation> due;
        lock (_automationLock) due = _automationScheduler.Due(DateTimeOffset.Now);
        foreach (var automation in due)
        {
            if (_dispatcher.CheckAccess()) StartAutomation(automation);
            else _dispatcher.InvokeAsync(() => StartAutomation(automation));
        }
    }

    /// <summary>Run an automation now, in its own chat (also what `automation_run` and the calendar's Run button do).</summary>
    public bool RunAutomation(string? id, string? name)
    {
        var automation = id is { Length: > 0 } ? _automations.Automation(id) : _automations.Named(name);
        if (automation is null) return false;
        _dispatcher.BeginInvoke(() => StartAutomation(automation));
        return true;
    }

    /// <summary>Open the automation's own chat and send its prompt as an unattended goal.</summary>
    private void StartAutomation(Automation automation)
    {
        if (_disposed) return;
        lock (_automationLock)
        {
            // A run that is still going is not started twice (a slow automation and a 15-second tick).
            if (_automationRuns.ContainsKey(automation.Id)) return;
        }
        // Its project, when the folder is still there; else the chat's own scratch folder (no project).
        var cwd = automation.ProjectPath is { Length: > 0 } project && System.IO.Directory.Exists(project) ? project : null;
        var vm = NewSession(cwd, Config.PresetFor(PresetSection.Automations), select: false);
        RenameSession(vm.Id, automation.Name, TitleSource.Fixed);
        vm.PhasesEnabled = true;
        var started = DateTimeOffset.Now;
        lock (_automationLock) _automationRuns[automation.Id] = (automation, vm.Id, started);
        vm.Note($"Automation “{automation.Name}” — {automation.Schedule.Label}. Running in this chat; its history lands in Automations.");
        Log.RecordItem(vm.Id, "notice", $"Automation “{automation.Name}” started ({automation.Schedule.Label}).");
        _automations.RecordRun(automation.Id, started, "running", null, vm.Id, "started");
        SaveAutomations();
        AutomationStarted?.Invoke(automation, vm.Id);

        // Watch the run: the chat's own turn ending is the run ending.
        vm.PropertyChanged += Handler;
        Dispatch(vm, "/goal " + automation.Prompt, []);

        void Handler(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(SessionVM.Running) || vm.Running) return;
            vm.PropertyChanged -= Handler;
            // The goal may end and be resumed (a round that paused): only a chat that is still idle a moment later counts.
            _dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => FinishAutomation(automation, vm, started));
        }
    }

    /// <summary>Record how a run ended. Called once the chat has stopped working.</summary>
    private void FinishAutomation(Automation automation, SessionVM vm, DateTimeOffset started)
    {
        if (vm.Running || vm.BlockedGoal is not null)
        {
            // A goal that paused for the user is not finished; the run's answer lands when the goal ends.
            if (vm.Running) { vm.PropertyChanged += Resume; return; }
        }
        var duration = (DateTimeOffset.Now - started).TotalSeconds;
        var failed = vm.Entries.LastOrDefault() is MessageEntryVM { Role: MessageRole.Error };
        var status = failed ? "failed" : "completed";
        var detail = vm.Entries.LastOrDefault(e => e is MessageEntryVM { Role: MessageRole.Assistant or MessageRole.Error }) is MessageEntryVM last
            ? TextUtil.Prefix(last.Text.Trim(), 200)
            : null;
        lock (_automationLock) _automationRuns.Remove(automation.Id);
        // The run is over: the servers and watchers it started go too, as when a task-list task's run ends.
        StopChatProcesses(vm.Id);
        var live = _automations.Automation(automation.Id);
        if (live is not null) _automations.RecordRun(live.Id, DateTimeOffset.Now, status, duration, vm.Id, detail);
        SaveAutomations();
        AutomationRunFinished?.Invoke(live ?? automation, status, detail);

        void Resume(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SessionVM.Running) && !vm.Running) FinishAutomation(automation, vm, started);
        }
    }

    /// <summary>Set once the app is closing: no new automation starts.</summary>
    private bool _disposed;

    /// <summary>The line `harness_info` adds about the automations (idle ones included, with their schedules).</summary>
    private string? AutomationSummary(string key)
    {
        if (key != "automations") return null;
        var list = _automations.Automations;
        if (list.Count == 0) return "none scheduled";
        return $"{list.Count} scheduled — " + string.Join("; ", list.Take(10).Select(a =>
            $" {a.Name} [{a.Schedule.Label}, {(a.Enabled ? "on" : "off")}]"));
    }

}
