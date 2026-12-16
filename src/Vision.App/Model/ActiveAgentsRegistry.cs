using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Threading;
using Vision.Core;

namespace Vision.App.Model;

/// <summary>Everything working right now, across every chat and mode, for the sidebar's Active Agents list.
///
/// It keeps no bookkeeping of its own: each refresh reads what the chats already track (<see cref="AgentHost.ActiveAgentSources"/>)
/// and hands it to <see cref="ActiveAgents.Collect"/>. A change to any of it — a turn starting or stopping, its phase, the tool in
/// flight, a subagent, a background agent, the task lists — schedules the next refresh; no timer polls. Refreshes come at most
/// one per <see cref="RefreshThrottle.Interval"/> whatever streams in between, and <see cref="Changed"/> is raised only when the
/// list really changed, so a chat streaming its answer doesn't redraw the sidebar on every token. UI thread only.
///
/// It follows the chats only between <see cref="Start"/> and <see cref="Stop"/> (while the sidebar shows). Each Start looks
/// afresh: the first-seen times are forgotten (a chat may have finished and started again unseen meanwhile) and the list is
/// announced even when it is what it was, so whoever shows it picks up again.</summary>
public sealed class ActiveAgentsRegistry
{
    private readonly AgentHost _host;
    private readonly Func<DateTimeOffset> _now;
    private readonly RunningClock _clock;
    private readonly RefreshThrottle _throttle;
    private readonly DispatcherTimer _timer;
    private readonly HashSet<SessionVM> _watched = [];
    private DateTimeOffset _watchingSince = DateTimeOffset.MinValue;
    private bool _running;

    /// <summary>The chat properties that can change a row. (Not the streamed text, the reasoning or the token counts.)</summary>
    private static readonly HashSet<string> Relevant =
    [
        nameof(SessionVM.Running), nameof(SessionVM.Stopping), nameof(SessionVM.Activity), nameof(SessionVM.Goal),
        nameof(SessionVM.RunningTool), nameof(SessionVM.Retry), nameof(SessionVM.Title), nameof(SessionVM.RouteId),
        nameof(SessionVM.ReasoningStarted), nameof(SessionVM.TurnPhase), nameof(SessionVM.IsAgent),
        nameof(SessionVM.RunningBackgroundJobs),
    ];

    /// <param name="now">The wall clock for first sightings (tests pass their own).</param>
    public ActiveAgentsRegistry(AgentHost host, TimeSpan? interval = null, Func<DateTimeOffset>? now = null)
    {
        _host = host;
        _now = now ?? (() => DateTimeOffset.Now);
        _clock = new RunningClock(_now);
        _throttle = new RefreshThrottle(interval ?? TimeSpan.FromMilliseconds(500));
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = _throttle.Interval };
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            if (_throttle.Pending) Refresh();
        };
    }

    /// <summary>The agents working now, grouped and ordered (see <see cref="ActiveAgents.Collect"/>).</summary>
    public IReadOnlyList<ActiveAgent> Agents { get; private set; } = [];

    /// <summary>Raised (on the UI thread) when <see cref="Agents"/> changed.</summary>
    public event Action? Changed;

    /// <summary>Follow the chats until <see cref="Stop"/>. <see cref="Changed"/> is raised at once, changed or not.</summary>
    public void Start()
    {
        if (_running) return;
        _running = true;
        _watchingSince = _now();
        // A chat seen running before the last Stop may have finished and started again unseen since (Mac 319ee89).
        _clock.Clear();
        _host.Sessions.CollectionChanged += OnSessionsChanged;
        _host.QueueChanged += Schedule;
        _host.AutomationStarted += OnAutomationStarted;
        foreach (var vm in _host.Sessions) Watch(vm);
        // Nobody followed the list while it was stopped (a hidden sidebar's clock stood still too): announce it even
        // when it is what it was.
        if (!Refresh()) Changed?.Invoke();
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        _host.Sessions.CollectionChanged -= OnSessionsChanged;
        _host.QueueChanged -= Schedule;
        _host.AutomationStarted -= OnAutomationStarted;
        foreach (var vm in _watched.ToList()) Unwatch(vm);
        _throttle.Cancel();
        _timer.Stop();
    }

    /// <summary>Read the chats now. True when the list changed (and <see cref="Changed"/> was raised).</summary>
    public bool Refresh()
    {
        if (!_running) return false;
        _throttle.Refreshed();
        _timer.Stop();
        _clock.Keep(_host.Sessions.Select(s => s.Id));
        var next = ActiveAgents.Collect(_host.ActiveAgentSources(_clock.Seen), _watchingSince);
        if (ActiveAgents.Same(next, Agents)) return false;
        Agents = next;
        Changed?.Invoke();
        return true;
    }

    /// <summary>Something that can change the list changed: refresh soon, but not sooner than the interval after the last one,
    /// and only once however many changes arrive meanwhile.</summary>
    private void Schedule()
    {
        if (!_running || _throttle.Changed() is not { } wait) return;
        _timer.Interval = wait;
        _timer.Start();
    }

    private void OnAutomationStarted(Automation automation, string chatId) => Schedule();

    private void OnSessionsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var vm in _watched.Where(w => !_host.Sessions.Contains(w)).ToList()) Unwatch(vm);
            foreach (var vm in _host.Sessions) Watch(vm);
        }
        foreach (SessionVM vm in e.OldItems ?? Array.Empty<SessionVM>()) Unwatch(vm);
        foreach (SessionVM vm in e.NewItems ?? Array.Empty<SessionVM>()) Watch(vm);
        Schedule();
    }

    private void Watch(SessionVM vm)
    {
        if (!_watched.Add(vm)) return;
        vm.PropertyChanged += OnSessionChanged;
        vm.PhaseChanged += Schedule;
        vm.Agents.CollectionChanged += OnListChanged;
        vm.BackgroundJobs.CollectionChanged += OnListChanged;
        vm.PendingGates.CollectionChanged += OnListChanged;
    }

    private void Unwatch(SessionVM vm)
    {
        if (!_watched.Remove(vm)) return;
        vm.PropertyChanged -= OnSessionChanged;
        vm.PhaseChanged -= Schedule;
        vm.Agents.CollectionChanged -= OnListChanged;
        vm.BackgroundJobs.CollectionChanged -= OnListChanged;
        vm.PendingGates.CollectionChanged -= OnListChanged;
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is { } name && Relevant.Contains(name)) Schedule();
    }

    private void OnListChanged(object? sender, NotifyCollectionChangedEventArgs e) => Schedule();
}
