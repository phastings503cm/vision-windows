using Vision.Core;

namespace Vision.App.Model;

// MARK: - Steering: what the person types while the agent is working
//
// The composer stays open during a turn (Vision for macOS 0.21): what is sent goes to the model at its next step, not
// after the turn. This is the app's side of it — one inbox per chat, the bubble that says when it was read, and the
// rules for the runs that don't take messages (a task-queue run, a compaction).

public sealed partial class AgentHost
{
    private readonly Dictionary<string, SteeringInbox> _steering = new(StringComparer.Ordinal);

    /// <summary>The chat's steering inbox (made on demand; it outlives an engine rebuild so a message queued mid-run is
    /// still read by the next step).</summary>
    public SteeringInbox SteeringFor(string sessionId)
    {
        lock (_steering)
        {
            if (!_steering.TryGetValue(sessionId, out var inbox))
            {
                inbox = new SteeringInbox();
                var id = sessionId;
                inbox.OnDelivered = message => _dispatcher.BeginInvoke(() =>
                {
                    Session(id)?.MarkSteeringRead(message.Id);
                    LogReadSteering(id, message);
                });
                _steering[sessionId] = inbox;
            }
            return inbox;
        }
    }

    /// <summary>Whether the chat's current run takes messages sent while it works.</summary>
    public bool AcceptsSteering(string sessionId) =>
        Session(sessionId) is { Running: true, Activity: not "Compacting conversation…" } && !_queueSessions.ContainsKey(sessionId);

    /// <summary>
    /// Send <paramref name="text"/> into the chat's running turn. Returns the bubble's id, or null when the run takes no
    /// messages (not running, compacting, or a task-list run — its tasks run unattended).
    /// </summary>
    public string? Steer(string sessionId, string text, IReadOnlyList<MessageAttachment>? attachments = null)
    {
        if (!AcceptsSteering(sessionId) || Session(sessionId) is not { } vm) return null;
        if (text.Trim().Length == 0 && attachments is not { Count: > 0 }) return null;
        var message = SteeringFor(sessionId).Post(text, attachments);
        vm.AppendSteering(message.Id, text, DateTimeOffset.Now);
        // (It reaches the chat's log once the agent reads it — LogReadSteering — as part of the turn.)
        return message.Id;
    }

    /// <summary>A run that ends before reading what is waiting hands it back: it becomes the next prompt rather than
    /// being lost.</summary>
    private void ReturnUnreadSteering(string sessionId)
    {
        if (!_steering.TryGetValue(sessionId, out var inbox) || !inbox.HasWaiting) return;
        var remaining = inbox.TakeRemaining();
        if (Session(sessionId) is not { } vm) return;
        foreach (var message in remaining) vm.MarkSteeringReturned(message.Id);
        // The words go back in the composer, so sending them again is one keystroke.
        if (remaining.Count > 0 && vm.Id == SelectedId)
            LastReturnedDraft = string.Join("\n\n", remaining.Select(m => m.Text).Where(t => t.Length > 0));
    }

    /// <summary>What a stopped run handed back to the composer (null when there is nothing).</summary>
    public string? LastReturnedDraft { get; private set; }
}
