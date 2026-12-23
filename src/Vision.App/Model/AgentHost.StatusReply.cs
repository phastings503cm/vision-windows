using System.Text;
using Vision.App.Infrastructure;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - Status replies: "how's it going?" while the agent works
//
// A message sent into a running turn waits for the agent's next step, which can be minutes away in the middle of a long build
// or test run. If the agent hasn't read it within a few seconds (StatusReplyGrace — and isn't just finishing an answer), the
// chat's own model gets a quick, tool-less request built from the run so far (StatusReply: the prompt, the to-do list, the
// steps since, the call running now) and answers at once, right under the message:
//  * a question about the work is answered and goes no further — taken back from the inbox, so the agent isn't interrupted to
//    answer it again; the question and the answer are in the chat's log from then on
//  * a change is acknowledged and still reaches the agent at its next step, with a note of what the user was told
// Runs that take no messages (a task-list run, a compaction) answer status questions the same way; a change typed there goes
// on the chat's task list (Windows already put what was typed during such a run there). The same behaviour and words as
// Vision for macOS 0.23 (AppTransport.statusReply).

public sealed partial class AgentHost
{
    /// <summary>How long a message sent into a run waits for the agent's own next step before a status reply answers it. Between
    /// steps the agent reads it at once and answers itself; in the middle of a long tool call it can't. (Tests shorten it.)</summary>
    public TimeSpan StatusReplyGrace { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>The longest it waits for the agent to finish streaming an answer before the status reply goes anyway.</summary>
    public TimeSpan StatusReplyMaxWait { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>How often the wait looks at the message again.</summary>
    public TimeSpan StatusReplyPoll { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>How long a status reply may take before it counts as failed (a model that never answers mustn't leave a task-list
    /// run's question hanging).</summary>
    public TimeSpan StatusReplyTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>On a logged user row: the question was answered by a status reply (it rides in ArgSummary — a user row has no
    /// arguments), so it comes back as one rather than as a message the agent read. The row is also marked steered: part of the
    /// turn it was asked in, not a prompt, as Vision for macOS writes it.</summary>
    public const string StatusQuestionMark = "status-reply";

    public const string StatusReplyFailedNotice =
        "Couldn't get a status update just now, and this run takes no messages — your message goes on this chat's task list.";

    /// <summary>The route a status reply goes to: the chat's own, as it is set up now (its key, its privacy and so the shield),
    /// with the model it serves — none while its server is switching models, or for a Sensitive chat whose conversation may not
    /// go there.</summary>
    private ProviderProfile? StatusRoute(SessionVM vm)
    {
        if (ChatServerSwitching(vm) || ChatRoute(vm) is not { } route) return null;
        var profile = Effective(route);
        return ConversationRefusal(vm, profile) is null ? profile : null;
    }

    /// <summary>Whether a message typed into this chat's running work can get a status reply now (it is working, not stopping,
    /// and its model can be asked).</summary>
    public bool CanAnswerStatus(SessionVM vm) => vm is { Running: true, Stopping: false } && Sessions.Contains(vm) && StatusRoute(vm) is not null;

    /// <summary>A message typed into a run that takes no messages (a task-list run, a compaction): it shows as the user's bubble
    /// and gets a status reply, and goes no further. Returns the bubble's id, or null when it can't be answered now.</summary>
    public string? AskStatus(string sessionId, string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0 || Session(sessionId) is not { } vm || !CanAnswerStatus(vm)) return null;
        var id = SteerMessage.NewId();
        vm.AppendStatusQuestion(id, trimmed, DateTimeOffset.Now);
        _ = StatusReplyAsync(vm, id, trimmed, canRelay: false);
        return id;
    }

    /// <summary>Answer a message sent while the agent works, now, from what the run has done so far. <paramref name="canRelay"/>
    /// false: the run takes no messages, so a change goes on the chat's task list instead. Best effort: a reply that fails leaves
    /// a message the agent will read as it is.</summary>
    private async Task StatusReplyAsync(SessionVM vm, string messageId, string text, bool canRelay)
    {
        try
        {
            await AnswerStatusAsync(vm, messageId, text, canRelay);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Best effort: the message still reaches the agent (or the task list) the way it would have without a reply.
        }
    }

    private async Task AnswerStatusAsync(SessionVM vm, string messageId, string text, bool canRelay)
    {
        var inbox = SteeringFor(vm.Id);
        if (canRelay)
        {
            var started = DateTimeOffset.Now;
            while (true)
            {
                await Task.Delay(StatusReplyPoll);
                // Read by the agent (it answers itself), the turn over, or the chat gone: nothing to do.
                if (!vm.Running || !inbox.IsWaiting(messageId) || !Sessions.Contains(vm)) return;
                var waited = DateTimeOffset.Now - started;
                // A model in the middle of an answer is about to read it; one running a tool isn't.
                if (waited >= StatusReplyGrace && (vm.StreamingId is null || waited >= StatusReplyMaxWait)) break;
            }
        }
        var raw = new StringBuilder();
        var failed = true;
        if (StatusRoute(vm) is { } profile)
        {
            var request = StatusReply.Request(StatusContext(vm, text, canRelay), profile.Model);
            using var timeout = new CancellationTokenSource(StatusReplyTimeout);
            try
            {
                // The same client a turn gets for this route (and so the same shield), without the chat's backups. No session id:
                // nothing about the request itself shows in the chat.
                await foreach (var streamed in MakeClient(profile).StreamAsync(request, timeout.Token))
                {
                    if (streamed is LlmStreamEvent.Text delta) raw.Append(delta.Delta);
                }
                failed = false;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                failed = true;
            }
        }
        if (!Sessions.Contains(vm)) return;
        if (failed || StatusReply.Read(raw.ToString()) is not { } answer)
        {
            // Nothing came back. A message the agent will read is fine as it is; one it never will goes on the task list.
            if (!canRelay)
            {
                vm.RemoveStatusQuestion(messageId);
                vm.Note(StatusReplyFailedNotice);
                AddToTasks(vm.Id, text);
            }
            return;
        }
        if (canRelay)
        {
            // The agent may have read it while the reply was coming: then the agent answers, not this.
            var stillWaiting = answer.Relay
                ? inbox.Annotate(messageId, StatusReply.RelayNote(answer.Text))
                : inbox.Withdraw(messageId);
            if (!stillWaiting) return;
        }
        // (Its bubble gone meanwhile — the chat was cleared or rewound — the answer has nowhere to go.)
        if (vm.AnswerSteering(messageId, answer.Text, answer.Relay) is null) return;
        if (!answer.Relay)
        {
            // Answered here, so it reaches the chat's log now (a relayed one does when the agent reads it). Not as a message the
            // agent read: the question is marked as one a status reply answered.
            Log.RecordItem(vm.Id, "user", text, argSummary: StatusQuestionMark, steered: true);
            Log.RecordItem(vm.Id, "assistant", answer.Text);
        }
        else if (!canRelay)
        {
            // A change typed during a run that takes no messages: it runs once this run is done.
            AddToTasks(vm.Id, text);
        }
    }

    /// <summary>What the status reply sees: the prompt the run is on, how long it has gone, the to-do list, the steps since the
    /// prompt (tool calls with their results, what the agent said, messages it read, errors), and the call running now.</summary>
    internal static StatusReply.Context StatusContext(SessionVM vm, string message, bool canRelay, DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.Now;
        var entries = vm.Entries;
        var promptIndex = -1;
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            if (entries[i] is not MessageEntryVM { Role: MessageRole.User, Steering: null }) continue;
            promptIndex = i;
            break;
        }
        var steps = new List<string>();
        for (var i = promptIndex + 1; i < entries.Count; i++)
        {
            switch (entries[i])
            {
                case ToolEntryVM { IsFinished: true } tool:
                    var result = string.IsNullOrEmpty(tool.Summary) ? tool.IsOk == true ? "done" : "failed" : tool.Summary;
                    steps.Add($"{Icons.ToolLabel(tool.Name)} {tool.Preview} — {(tool.IsOk == false ? "FAILED: " : "")}{result}");
                    break;
                case MessageEntryVM { Role: MessageRole.Assistant } said when said.Text.Length > 0:
                    steps.Add($"Said: {said.Text}");
                    break;
                case MessageEntryVM { Role: MessageRole.User, Steering: "read" } read:
                    steps.Add($"The user said: {StatusReply.WithoutRelayNote(read.Text)}");
                    break;
                case MessageEntryVM { Role: MessageRole.Error } error:
                    steps.Add($"Error: {error.Text}");
                    break;
            }
        }
        (string Line, int Seconds)? running = vm.RunningTool is { } call
            ? ($"{Icons.ToolLabel(call.Name)} {call.Preview}", Math.Max(0, (int)(at - call.At).TotalSeconds))
            : null;
        // (The turn's own plan, not a list left over from an earlier request: AgentHost.Plan.cs.)
        var todos = CurrentPlan(vm).Select(item => item.Status switch
        {
            TodoStatus.Completed => "[done] ",
            TodoStatus.InProgress => "[doing] ",
            _ => "[todo] ",
        } + item.Content).ToList();
        var prompt = promptIndex >= 0 ? (MessageEntryVM)entries[promptIndex] : null;
        return new StatusReply.Context(prompt?.Text ?? "", prompt is null ? TimeSpan.Zero : at - prompt.At, todos, steps, running,
            message, canRelay);
    }
}
