namespace Vision.Core;

// MARK: - Steering: messages sent to a run that is already working
//
// A message the user sent to a run that was already working ("steering"): it goes to the model at the run's next step
// instead of waiting for the run to finish. The same shape and words as Vision for macOS (Steering.swift).

/// <summary>One message sent mid-run.</summary>
public sealed record SteerMessage(string Id, string Text, IReadOnlyList<MessageAttachment> Attachments, DateTimeOffset At)
{
    public static string NewId() => Guid.NewGuid().ToString("N")[..12];

    public static SteerMessage Post(string text, IReadOnlyList<MessageAttachment>? attachments = null) =>
        new(NewId(), text.Trim(), attachments ?? [], DateTimeOffset.Now);
}

/// <summary>
/// Messages sent mid-run. The person types while the agent works; the engine takes what is waiting before each model
/// call (and before it would end the run), so the model reads it at once and adjusts — like a colleague you can
/// interrupt with "actually, use the other table" without stopping them.
///
/// Thread-safe: the UI posts from its thread, the engine drains from the run's task. A message is delivered once. What
/// is still waiting when a run ends (it arrived after the last check) is the caller's to send as the next turn —
/// <see cref="TakeRemaining"/>.
/// </summary>
public sealed partial class SteeringInbox
{
    private readonly Lock _lock = new();
    private readonly List<SteerMessage> _waiting = [];
    private Action<SteerMessage>? _delivered;

    /// <summary>Called (on the engine's thread) for each message the model is about to read.</summary>
    public Action<SteerMessage>? OnDelivered
    {
        get { lock (_lock) return _delivered; }
        set { lock (_lock) _delivered = value; }
    }

    public bool HasWaiting
    {
        get { lock (_lock) return _waiting.Count > 0; }
    }

    public int Count
    {
        get { lock (_lock) return _waiting.Count; }
    }

    /// <summary>What is waiting, oldest first, left in place: the app keeps a copy on disk until the model reads it.</summary>
    public IReadOnlyList<SteerMessage> WaitingMessages
    {
        get { lock (_lock) return [.. _waiting]; }
    }

    /// <summary>Raised (outside the lock, on whichever thread changed it) whenever what is waiting changes: a post, a delivery to
    /// the model, what was left taken, or a clear.</summary>
    public event Action? Changed;

    /// <summary>Queue a message for the run's next step; its id lets the UI match the delivery to its bubble.</summary>
    public SteerMessage Post(string text, IReadOnlyList<MessageAttachment>? attachments = null)
    {
        var message = SteerMessage.Post(text, attachments);
        lock (_lock) _waiting.Add(message);
        Changed?.Invoke();
        return message;
    }

    /// <summary>Everything waiting, oldest first, each reported as delivered. The engine calls this.</summary>
    internal IReadOnlyList<SteerMessage> Deliver()
    {
        List<SteerMessage> taken;
        Action<SteerMessage>? handler;
        lock (_lock)
        {
            taken = [.. _waiting];
            _waiting.Clear();
            handler = _delivered;
        }
        if (handler is not null) foreach (var message in taken) handler(message);
        if (taken.Count > 0) Changed?.Invoke();
        return taken;
    }

    /// <summary>What never reached the model (the run ended first): the caller sends it as the next turn.</summary>
    public IReadOnlyList<SteerMessage> TakeRemaining()
    {
        List<SteerMessage> taken;
        lock (_lock)
        {
            taken = _waiting.ToList();
            _waiting.Clear();
        }
        if (taken.Count > 0) Changed?.Invoke();
        return taken;
    }

    /// <summary>Drop what is waiting without sending it (the run was stopped).</summary>
    public void Clear()
    {
        bool had;
        lock (_lock)
        {
            had = _waiting.Count > 0;
            _waiting.Clear();
        }
        if (had) Changed?.Invoke();
    }

    // MARK: How it reads to the model

    /// <summary>The first line of a steering message as the model reads it; <see cref="Unwrap"/> takes it off for display.</summary>
    public const string Header = "[The user sent this while you were working. It arrived after your last step.]";

    /// <summary>What follows the user's words: how to take a message that lands mid-task. Short, so a small model keeps it.</summary>
    public const string Guidance =
        "[Read it now and adjust before your next action. If it changes what they want, change course and say so in one sentence. " +
        "If it adds something, fold it into your plan (update the todo list if you keep one). If it is a question, answer it briefly " +
        "and carry on. Do not start over or redo finished work unless it asks you to.]";

    /// <summary>The user message the model gets for one or more steering messages sent together.</summary>
    public static string Wrap(IEnumerable<string> texts) =>
        Header + "\n\n" + string.Join("\n\n", texts.Where(t => t.Length > 0)) + "\n\n" + Guidance;

    /// <summary>The user's own words from a message <see cref="Wrap"/> made, or null for any other message.</summary>
    public static string? Unwrap(string? content)
    {
        if (content is null || !content.StartsWith(Header, StringComparison.Ordinal)) return null;
        var body = content[Header.Length..];
        var end = body.LastIndexOf(Guidance, StringComparison.Ordinal);
        if (end >= 0) body = body[..end];
        return body.Trim();
    }
}
