using Vision.Core;

namespace Vision.App.Model;

// MARK: - The background processes a chat started
//
// process_start's processes (a dev server, a watcher, a game) belong to the chat that started them: its tools see and stop
// only its own, and they keep running when the chat's own Stop is pressed — a server the user asked for keeps serving. They
// end when the chat is deleted, when a task-list task's or an automation's run in it ends (nothing unattended work started
// in the background keeps going; a task runs in the user's own chat, so its end takes only what the task started), with Stop all ("Stop all" means everything), and when the app quits. The same rules as
// Vision for macOS (AppTransport's forgetSessionState, finishTaskSession and stopAll).

public sealed partial class AgentHost
{
    /// <summary>The registry the chats' process tools share.</summary>
    internal static ProcessManager ChatProcessManager => ProcessManager.Shared;

    /// <summary>End every background process <paramref name="sessionId"/> started (Ctrl+C, then the whole tree a moment
    /// later) and drop them from its list. Returns how many were still running. Never call it for a chat's own Stop.</summary>
    public int StopChatProcesses(string sessionId) => ChatProcessManager.StopAll(sessionId);
}
