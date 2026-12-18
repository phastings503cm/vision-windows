using System.Runtime;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - The app's health: memory pressure
//
// Windows says memory is low (AppHealth, through Vision.Windows.MemoryPressure): every idle chat other than the one on screen
// lets go of what it holds for the model — its rebuilt transcript, its engine, its cached system prompt — which a chat that
// sends again rebuilds from its timeline, as after a relaunch. Nothing is re-encoded or rewritten on disk (the chat files are
// left exactly as they are), and chats that are working or waiting for the user are untouched. Then the decoded picture
// previews go, and the large-object heap is compacted once, so the memory goes back to Windows. The same as Vision for macOS's
// relieveMemoryPressure.

public sealed partial class AgentHost
{
    /// <summary>Memory is low: let idle chats other than the one on screen go, and empty the caches. Returns how many chats let
    /// go. UI thread.</summary>
    public int RelieveMemoryPressure()
    {
        var released = 0;
        foreach (var vm in Sessions.ToList())
        {
            if (vm.Id == SelectedId || !IsIdleForMemory(vm)) continue;
            if (LetGoOfIdleChat(vm)) released++;
        }
        var previews = ImageThumbnails.Clear();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: true);
        DiagnosticLog.Notice(DiagnosticCategory.Lifecycle,
            $"memory pressure: let go of {released} idle chat(s) and the caches ({previews} picture preview(s))");
        return released;
    }

    /// <summary>Nothing in the chat is working or waiting: no turn, no task, no background agent, no question for the user, no
    /// reply streaming.</summary>
    private bool IsIdleForMemory(SessionVM vm) =>
        !vm.Running && !_runs.ContainsKey(vm.Id) && !_queueSessions.ContainsKey(vm.Id) && !IsQueueRunning(vm.Id)
        && vm.PendingGates.Count == 0 && vm.RunningBackgroundJobs.Count == 0 && vm.StreamingId is null;

    /// <summary>Let an idle chat's model-side memory go (its transcript is rebuilt from its timeline when it next sends). True
    /// when it held any.</summary>
    private bool LetGoOfIdleChat(SessionVM vm)
    {
        var held = _transcripts.Remove(vm.Id);
        held |= _engines.Remove(vm.Id);
        _engineKeys.Remove(vm.Id);
        held |= _systemPrompts.Remove(vm.Id);
        if (held) DiagnosticLog.Info(DiagnosticCategory.Session, $"chat {vm.Id}: idle, transcript and engine let go");
        return held;
    }
}
