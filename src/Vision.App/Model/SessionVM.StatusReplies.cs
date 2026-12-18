namespace Vision.App.Model;

// MARK: - Status replies in the transcript
//
// A message sent while the agent works can be answered at once by a status reply (AgentHost.StatusReply.cs): the reply goes
// right under the message, and the work carries on below. A message the reply answered in full is done ("answered": no "Sent
// while working" label, and it no longer waits for the agent); one it only acknowledged still waits for the agent's next step.

public sealed partial class SessionVM
{
    /// <summary>A status reply came back for a message sent while the agent worked: it goes right under the message. When it
    /// answered the message in full (<paramref name="relay"/> false) the message is done — it no longer waits for the agent.
    /// Returns the reply's id, or null when the message is gone.</summary>
    public string? AnswerSteering(string id, string reply, bool relay, DateTimeOffset? at = null)
    {
        var index = -1;
        for (var i = Entries.Count - 1; i >= 0; i--)
        {
            if (Entries[i].Id != id) continue;
            index = i;
            break;
        }
        if (index < 0 || Entries[index] is not MessageEntryVM question) return null;
        if (!relay && question.Steering == "sent") question.Steering = "answered";
        var answer = new MessageEntryVM(MessageRole.Assistant, reply, at: at);
        Entries.Insert(index + 1, answer);
        UpdatedAt = DateTimeOffset.Now;
        ContentChanged?.Invoke();
        return answer.Id;
    }

    /// <summary>A message sent into a run that takes no messages (a task-list run, a compaction): only a status reply answers it,
    /// so it is "answered" from the start — no "Sent while working" label.</summary>
    public string AppendStatusQuestion(string id, string text, DateTimeOffset at)
    {
        var entry = new MessageEntryVM(MessageRole.User, text, id, at) { Steering = "answered" };
        Entries.Add(entry);
        UpdatedAt = DateTimeOffset.Now;
        ContentChanged?.Invoke();
        return entry.Id;
    }

    /// <summary>A question a status reply answered, replayed from the log: part of the turn it was asked in, with no label.</summary>
    public string AppendAnsweredSteering(string text, DateTimeOffset at)
    {
        var entry = new MessageEntryVM(MessageRole.User, text, at: at) { Steering = "answered" };
        Entries.Add(entry);
        ContentChanged?.Invoke();
        return entry.Id;
    }

    /// <summary>Take away the bubble of a message that never got its status reply (it goes on the task list instead).</summary>
    public void RemoveStatusQuestion(string id)
    {
        if (Entries.FirstOrDefault(e => e.Id == id) is MessageEntryVM { Steering: "answered" } bubble)
        {
            Entries.Remove(bubble);
            ContentChanged?.Invoke();
        }
    }
}
