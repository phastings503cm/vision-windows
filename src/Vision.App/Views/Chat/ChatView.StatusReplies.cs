using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Chat;

// MARK: - Sending while the agent works
//
// The composer stays open while the agent works (Vision for macOS 0.23). What it says in the empty box follows the run: a run
// that takes messages asks how it's going or takes something to add; a task-list run or a compaction only answers how it's
// going; a run that is stopping takes nothing. Enter then:
//  * while stopping — keeps the words in the box
//  * a command — waits for the agent to be done, in the box
//  * into a run that takes no messages — gets a status reply (AgentHost.AskStatus), or, with files or folders attached, pictures
//    or documents named by its lines, or no model to ask, goes on this chat's task list as before
//  * otherwise — goes into the running turn (AgentHost.Steer), where a status reply answers it if the agent doesn't read it soon

public partial class ChatView
{
    private const string IdlePlaceholder = "Ask the agent to do something — / for commands";

    /// <summary>What the empty box says, by what the open chat is doing.</summary>
    internal static string ComposerPlaceholder(bool running, bool stopping, bool acceptsMessages) =>
        !running ? IdlePlaceholder
        : stopping ? "The agent is stopping…"
        : acceptsMessages ? "Ask how it's going, or add to what the agent is doing"
        : "Ask how it's going — this run takes no other messages";

    private void UpdateComposerPlaceholder()
    {
        var session = _session;
        var text = ComposerPlaceholder(session?.Running == true, session?.Stopping == true,
            session is not null && _model.Host.AcceptsSteering(session.Id));
        if (Placeholder.GetText(Composer) != text) Placeholder.SetText(Composer, text);
    }

    /// <summary>Whether a prompt with nothing attached may only be asking how it's going: not one whose lines name pictures or
    /// documents to go with it, which a status reply would drop.</summary>
    internal static bool CanBeStatusQuestion(string text) => text.Length > 0 && NamedAttachments.In(text).Count == 0;

    /// <summary>Enter while the open chat works, for what doesn't go into the running turn. True when it was handled here (the
    /// words were sent somewhere, or a line says why they stay in the box); false: it goes into the turn.</summary>
    private bool SendWhileWorking(SessionVM session, string text)
    {
        if (session.Stopping)
        {
            session.Note("The agent is stopping; your message is still in the box — send it once it has.");
            ScrollIfPinned();
            return true;
        }
        // A command is for the harness, not the model reading mid-task.
        if (_attachments.Count == 0 && SlashCommand.Parse(text) is not null)
        {
            session.Note("Commands wait until the agent is done; your message is still in the box.");
            ScrollIfPinned();
            return true;
        }
        if (_model.Host.AcceptsSteering(session.Id)) return false;
        // Work that takes no messages (a task-list run, a compaction) can still be asked how it is going.
        if (_attachments.Count == 0 && _links.Count == 0 && CanBeStatusQuestion(text) && _model.Host.AskStatus(session.Id, text) is not null)
        {
            Composer.Clear();
            SlashPopup.IsOpen = false;
            EndRecall();
            // The question is the reader's own message: the newest page, its end in view, following (ChatView.Follow.cs).
            JumpToLatest(sent: true);
            return true;
        }
        session.Note(session.Activity == "Compacting conversation…"
            ? "The conversation is being compacted, which doesn't take messages — this goes on the task list."
            : "The agent is working on a task from its list, which doesn't take messages — this goes on the task list after it.");
        AddToTasks();
        return true;
    }
}
