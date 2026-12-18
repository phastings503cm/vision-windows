using System.Runtime;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - The app's health: memory pressure
//
// Windows says memory is low (AppHealth, through Vision.Windows.MemoryPressure): every idle chat other than the one on screen
// lets go of its displayed timeline (read back from disk when it is opened) and of what it holds for the model — its rebuilt
// transcript, its engine, its cached system prompt — which a chat that sends again rebuilds from its timeline, as after a
// relaunch (ReleaseIdleTimelines, AgentHost.ChatLog.cs). Nothing is re-encoded or rewritten on disk (the chat files are left
// exactly as they are), and chats that are working or waiting for the user are untouched. Then the decoded picture previews go,
// and the large-object heap is compacted once, so the memory goes back to Windows. The same as Vision for macOS's
// relieveMemoryPressure.

public sealed partial class AgentHost
{
    /// <summary>Memory is low: let idle chats other than the one on screen go, and empty the caches. Returns how many chats let
    /// go. UI thread.</summary>
    public int RelieveMemoryPressure()
    {
        var released = ReleaseIdleTimelines(SelectedId);
        var previews = ImageThumbnails.Clear();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: true);
        DiagnosticLog.Notice(DiagnosticCategory.Lifecycle,
            $"memory pressure: let go of {released} idle chat(s) and the caches ({previews} picture preview(s))");
        return released;
    }
}
