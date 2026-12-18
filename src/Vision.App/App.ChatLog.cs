using System.Diagnostics;

namespace Vision.App;

// MARK: - Chats reach the disk before Windows ends the session
//
// The conversation log gathers a chat's changes for a moment before writing them (Vision.Core ConversationLog.Writer.cs).
// Quitting writes them (AgentHost.Shutdown), but signing out or shutting Windows down can end the process without OnExit:
// SessionEnding writes them first.

public partial class App
{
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
    }
}
