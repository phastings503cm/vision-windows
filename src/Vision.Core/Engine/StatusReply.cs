using System.Globalization;

namespace Vision.Core;

// MARK: - Status replies: answering a message sent while the agent is busy
//
// A message sent into a run that is busy — a long build, a test suite, a subagent — waits for the agent's next step before
// the model reads it, and that can be minutes away. A status reply answers it now: a quick, tool-less call to the chat's own
// model that sees what the run has done so far and answers the question ("how's it going?", "what are you running?", "did the
// tests pass?").
//
// The answer says what to do with the message too: a question about the work is answered and goes no further (Relay false, so
// the agent isn't interrupted to answer it again); anything that asks the agent to change or add something is acknowledged and
// still goes to the agent at its next step. The same request, the same words and the same reading as Vision for macOS
// (StatusReply.swift), except where a change sent into a run that takes no messages goes: on Windows, the chat's task list.

public static class StatusReply
{
    /// <summary>What the run has done, as the status reply sees it.</summary>
    /// <param name="Task">What the user asked for this turn (the prompt the run is working on).</param>
    /// <param name="Elapsed">How long the run has been going.</param>
    /// <param name="Todos">The agent's to-do list, if it keeps one: each item with its status mark ("[done] Read report.py").</param>
    /// <param name="Steps">The run's recent steps, oldest first: "Run pytest — 3 failed", "Said: …".</param>
    /// <param name="Running">The call running now, and for how many seconds.</param>
    /// <param name="Message">The user's message.</param>
    /// <param name="CanRelay">Whether the message can still reach the agent (false: a task-list run or a compaction, which take
    /// no messages).</param>
    public sealed record Context(string Task, TimeSpan Elapsed, IReadOnlyList<string> Todos, IReadOnlyList<string> Steps,
                                 (string Line, int Seconds)? Running, string Message, bool CanRelay = true);

    /// <summary>The answer, read.</summary>
    /// <param name="Relay">The message still needs the agent (it asks for a change); false: answered here, done.</param>
    /// <param name="Text">What to show the user.</param>
    public sealed record Answer(bool Relay, string Text);

    /// <summary>The most recent steps the model sees.</summary>
    internal const int MaxSteps = 24;

    /// <summary>The longest answer asked for: two or three sentences.</summary>
    public const int MaxTokens = 320;

    /// <summary>How the status reply's system prompt begins (tests tell its requests apart by it).</summary>
    public const string PromptStart = "You give status updates on a coding agent that is busy working for the user.";

    private const string RelayRule =
        "Then decide what happens to the message. If it only asks about the work (progress, what is running, " +
        "what was found, how long, whether something passed), your answer is enough: start your reply with " +
        "ANSWERED on a line of its own. If it asks the agent to change, add, stop or redo anything, it must " +
        "still go to the agent: start with RELAY on a line of its own, then say in one short sentence that the " +
        "agent will pick it up at its next step, answering any question in it first.";

    // Vision for macOS hands a change back to the box ("their message goes back in their box"); Windows puts what is typed during
    // a run that takes no messages on the chat's task list, so the model is told that instead.
    private const string NoRelayRule =
        "The agent can't take messages during this run. If the message only asks about the work, start your " +
        "reply with ANSWERED on a line of its own. If it asks for a change, start with RELAY on a line of its " +
        "own and say in one sentence that it will have to wait until this run finishes (their message goes " +
        "on this chat's task list and runs when this one is done).";

    /// <summary>The request: the chat's own model, no tools, no thinking, a short answer.</summary>
    public static LlmRequest Request(Context context, string model)
    {
        var system = PromptStart + " The user sent a message " +
                     "while it works. Answer from the activity below only: be specific (files, commands, results, what is " +
                     "running now and for how long), plain and brief — two or three sentences, no headings, no lists unless " +
                     "asked. Speak of the agent in the first person (\"I'm running the tests\"). Never claim something passed " +
                     "or finished unless the activity shows it. " + (context.CanRelay ? RelayRule : NoRelayRule);
        var parts = new List<string>
        {
            $"The task:\n{Clip(context.Task, 1_200)}",
            $"Working for {Duration(context.Elapsed)}.",
        };
        if (context.Todos.Count > 0)
            parts.Add("To-do list:\n" + string.Join("\n", context.Todos.Select(t => $"- {Clip(t, 200)}")));
        var steps = context.Steps.Skip(Math.Max(0, context.Steps.Count - MaxSteps)).ToList();
        if (steps.Count > 0)
        {
            var skipped = context.Steps.Count - steps.Count;
            parts.Add($"Recent activity (oldest first{(skipped > 0 ? $", {skipped} earlier steps left out" : "")}):\n"
                      + string.Join("\n", steps.Select(s => $"- {Clip(s, 300)}")));
        }
        if (context.Running is { } running)
            parts.Add($"Running now: {Clip(running.Line, 300)} (for {Duration(TimeSpan.FromSeconds(running.Seconds))}).");
        parts.Add($"The user's message:\n{Clip(context.Message, 1_500)}");
        return new LlmRequest(system, [LlmMessage.User(string.Join("\n\n", parts))], [], model, MaxTokens: MaxTokens,
            Thinking: ThinkingLevel.Off);
    }

    /// <summary>Read the model's answer. A reply with no verdict line relays (the safe way: the agent still gets the message).
    /// Null when there is nothing to show.</summary>
    public static Answer? Read(string raw)
    {
        var text = StripThinking(raw).Trim();
        var relay = true;
        // The verdict: the first word, alone on its line or followed by the answer ("ANSWERED: I'm …").
        var head = text[..Math.Min(16, text.Length)].ToUpperInvariant();
        foreach (var (word, relays) in new[] { ("ANSWERED", false), ("RELAY", true) })
        {
            if (!head.StartsWith(word, StringComparison.Ordinal)) continue;
            relay = relays;
            var rest = text[word.Length..];
            var skip = 0;
            while (skip < rest.Length && (rest[skip] is ':' or '-' or '—' || char.IsWhiteSpace(rest[skip]))) skip++;
            text = rest[skip..];
            break;
        }
        text = text.Trim();
        return text.Length == 0 ? null : new Answer(relay, text);
    }

    /// <summary>A model that thinks out loud in <c>&lt;think&gt;</c> tags: only what follows them.</summary>
    internal static string StripThinking(string text)
    {
        var end = text.LastIndexOf("</think>", StringComparison.Ordinal);
        return end < 0 ? text : text[(end + "</think>".Length)..];
    }

    /// <summary>"40s", "3 min", "1 h 05 min".</summary>
    internal static string Duration(TimeSpan elapsed)
    {
        var s = Math.Max(0, (int)Math.Round(elapsed.TotalSeconds, MidpointRounding.AwayFromZero));
        if (s < 60) return string.Create(CultureInfo.InvariantCulture, $"{s}s");
        if (s < 3_600) return string.Create(CultureInfo.InvariantCulture, $"{s / 60} min");
        return string.Create(CultureInfo.InvariantCulture, $"{s / 3_600} h {(s % 3_600) / 60:00} min");
    }

    /// <summary>The start of <paramref name="text"/>, trimmed, marked when cut.</summary>
    internal static string Clip(string text, int limit)
    {
        var flat = text.Trim();
        return flat.Length <= limit ? flat : TextUtil.Prefix(flat, limit) + "…";
    }

    private const string RelayNoteStart = "(While you were busy, the user was told: \"";

    /// <summary>The note the agent gets with a message the user already had an answer to, so it doesn't answer again.</summary>
    public static string RelayNote(string answer) =>
        $"{RelayNoteStart}{Clip(answer, 400)}\" — act on the message; don't repeat that.)";

    /// <summary>A message's text without the note <see cref="SteeringInbox.Annotate"/> added for the agent: the user's own words,
    /// for everything that shows or keeps them (the chat's log, the copy kept on disk, what goes back to the box).</summary>
    public static string WithoutRelayNote(string text)
    {
        var at = text.LastIndexOf("\n\n" + RelayNoteStart, StringComparison.Ordinal);
        return at < 0 ? text : text[..at];
    }
}

/// <summary>What a status reply does to a message waiting in the inbox: looks whether it still waits, takes it back once it is
/// answered, or adds what the user was told to it.</summary>
public sealed partial class SteeringInbox
{
    /// <summary>Whether this message is still waiting for the agent's next step.</summary>
    public bool IsWaiting(string id)
    {
        lock (_lock) return _waiting.Exists(m => m.Id == id);
    }

    /// <summary>Take a message back before the agent reads it (a status reply answered it). False when the agent already has.</summary>
    public bool Withdraw(string id)
    {
        lock (_lock)
        {
            var index = _waiting.FindIndex(m => m.Id == id);
            if (index < 0) return false;
            _waiting.RemoveAt(index);
        }
        Changed?.Invoke();
        return true;
    }

    /// <summary>Add a note to a waiting message (what the user was already told). False when the agent already has it.</summary>
    public bool Annotate(string id, string note)
    {
        lock (_lock)
        {
            var index = _waiting.FindIndex(m => m.Id == id);
            if (index < 0) return false;
            var old = _waiting[index];
            _waiting[index] = old with { Text = old.Text + "\n\n" + note };
            return true;
        }
    }
}
