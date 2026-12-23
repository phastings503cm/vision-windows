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
                    // The user's own words: a note a status reply added is for the agent only (AgentHost.StatusReply.cs).
                    LogReadSteering(id, message with { Text = StatusReply.WithoutRelayNote(message.Text) });
                });
                // What waits is kept on disk until the agent reads it (AgentHost.SteeringKept.cs).
                inbox.Changed += () => _dispatcher.BeginInvoke(() => KeepWaitingSteers(id));
                _steering[sessionId] = inbox;
            }
            return inbox;
        }
    }

    /// <summary>Whether something the user sent into the chat's run is still waiting for the agent to read it. (No inbox is made for
    /// asking.)</summary>
    private bool HasWaitingSteers(string sessionId)
    {
        lock (_steering) return _steering.TryGetValue(sessionId, out var inbox) && inbox.HasWaiting;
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
        // The user is here, as when they send a prompt (AgentHost.GoalScreenshot.cs).
        NoteSteered(vm);
        ShowSteeringAttachments(vm, message.Id, text, attachments);
        // (It reaches the chat's log once the agent reads it — LogReadSteering — as part of the turn.)
        // Not read within a few seconds, it gets a status reply (AgentHost.StatusReply.cs). Not one carrying files or pictures:
        // those are for the agent, and an answer must never take them back from it.
        if (message.Attachments.Count == 0 && message.Text.Length > 0) _ = StatusReplyAsync(vm, message.Id, message.Text, canRelay: true);
        return message.Id;
    }
}
