using System.Windows.Threading;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - A run's events, batched on their way to the screen
//
// Vision for macOS 0.22 (fb1e3a2). The engine reports from its own thread for every chunk the model streams, often a hundred
// times a second; each used to be a dispatcher operation of its own (a whole-reply string copy, the Markdown throttle, the
// follow logic, the planning draft). A run's events now go through one ordered buffer (EventCoalescer): adjacent chunks of the
// same kind are glued together, streamed text reaches the UI thread about 30 times a second, and anything else (a tool
// starting, the reply finishing) goes at once, in order with what is pending. Whatever is pending is applied before the turn
// is wrapped up, and before anything the run hands the UI by another way (a permission question, the plan) shows.

public sealed partial class AgentHost
{
    /// <summary>Chat id → how to show what its run has streamed and the screen hasn't shown yet.</summary>
    private readonly Dictionary<string, Action> _runEvents = new(StringComparer.Ordinal);

    /// <summary>The sink an engine run reports to, and how to deliver what it holds now (on the UI thread). Events from a run
    /// Force Stop let go of are dropped when they are delivered (<see cref="ApplyIfCurrent"/>).</summary>
    private (Action<EngineEvent> Sink, Action Deliver) RunEventSink(string sessionId, int generation)
    {
        var events = EngineEventCoalescing.Create();
        void Deliver()
        {
            foreach (var e in events.Drain()) ApplyIfCurrent(e, sessionId, generation);
        }
        void Sink(EngineEvent evt)
        {
            // Pictures a tool captured are made into thumbnails here, on the engine's thread (AgentHost.ToolThumbnails.cs).
            evt = WithThumbnails(evt);
            if (events.Push(evt) is not { } wait) return;
            if (wait <= TimeSpan.Zero) _dispatcher.BeginInvoke(DispatcherPriority.Normal, Deliver);
            else _ = Task.Delay(wait).ContinueWith(_ => _dispatcher.BeginInvoke(DispatcherPriority.Normal, Deliver), TaskScheduler.Default);
        }
        _runEvents[sessionId] = Deliver;
        return (Sink, Deliver);
    }

    /// <summary>What the chat's run has streamed, shown now: before something that came after it reaches the screen another
    /// way (a permission card, the plan).</summary>
    private void DeliverRunEvents(string sessionId)
    {
        if (_runEvents.TryGetValue(sessionId, out var deliver)) deliver();
    }

    /// <summary>The run returned (or threw): what it said last is on screen before the turn is wrapped up, and its buffer goes.</summary>
    private void EndRunEvents(string sessionId, Action deliver)
    {
        deliver();
        if (_runEvents.TryGetValue(sessionId, out var current) && current == deliver) _runEvents.Remove(sessionId);
    }
}
