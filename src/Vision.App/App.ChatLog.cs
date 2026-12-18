using System.Diagnostics;

namespace Vision.App;

// MARK: - Chats reach the disk before the process ends
//
// The conversation log gathers a chat's changes for a moment before writing them (Vision.Core ConversationLog.Writer.cs).
// Quitting writes them (AgentHost.Shutdown), but signing out or shutting Windows down can end the process without OnExit:
// SessionEnding writes them first. A crash that takes the process down writes them too (for a few seconds at most): before
// chats were gathered, every change was already on disk when it happened, and a crash mustn't cost the last answer.

public partial class App
{
    /// <summary>How long a crash waits for the chats' last changes to reach the disk.</summary>
    private static readonly TimeSpan CrashFlushLimit = TimeSpan.FromSeconds(5);

    private void WriteChatsBeforeTheProcessEnds()
    {
        SessionEnding += (_, _) => FlushChatLog();
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (!args.IsTerminating) return;
            try
            {
                // Not on the crashing thread's terms: a writer stuck on a dead disk mustn't keep a crashed app alive.
                Task.Run(FlushChatLog).Wait(CrashFlushLimit);
            }
            catch (Exception)
            {
                // Going down anyway.
            }
        };
    }

    private void FlushChatLog()
    {
        try
        {
            Model?.Host.Log.Flush(wait: true);
        }
        catch (Exception error)
        {
            Trace.TraceError($"chats couldn't be written as the session ended: {error.Message}");
        }
        try
        {
            // The task list's and the Prompts timelines' changes are gathered for a moment too (AgentHost.SaveFailures.cs).
            Model?.Host.FlushGatheredWrites();
        }
        catch (Exception error)
        {
            Trace.TraceError($"the task list and Prompts timelines couldn't be written as the session ended: {error.Message}");
        }
    }
}
