using System.Windows.Threading;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - Chat metadata: the footer under a turn's last answer, the files a chat's tool calls changed, mid-turn messages
//
// The host's side of Vision for macOS's chat metadata (ChatMeta.swift, AppTransport): what a finished run and a finished
// tool call leave on the timeline and in the chat's log, and what a replayed log brings back.

public sealed partial class AgentHost
{
    /// <summary>The footer under the turn's last answer — tokens, speed, timing — kept with it in the log. A turn that wrote
    /// no answer of its own gets none (an earlier turn's reply is never given it).</summary>
    private void ApplyGenerationStats(SessionVM vm, string sessionId, RunResult result)
    {
        if (result.Generation is not { } stats) return;
        // On the UI thread, after the run's own events (they were queued there first), so the answer is in the timeline.
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Normal, () => ApplyGenerationStats(vm, sessionId, result));
            return;
        }
        if (vm.CurrentAnswerId is not { } answer) return;
        vm.SetStats(stats, answer);
        Log.UpdateLast(sessionId, "assistant", row => row with { Stats = stats });
    }

    /// <summary>A finished tool call's edits: on its card, in the chat's Changed Files, and (by the caller) in its log row.</summary>
    private static void ApplyToolEdits(SessionVM vm, EngineEvent.ToolFinished finished)
    {
        if (finished.Edits is { Count: > 0 } edits) vm.RecordToolEdits(finished.Id, edits);
    }

    /// <summary>After a stored timeline is replayed: the chat's file edits, per prompt, for the Changed Files panel.</summary>
    private void RebuildFileEdits(SessionVM vm) => vm.RebuildFileEdits(vm.WorkingFolder, Config.ResolvedAgentShell.Kind);

    /// <summary>The agent read a message sent into its running turn: the message reaches the timeline on disk now, at the
    /// point it was read, marked as part of the turn — so after a relaunch it is still there, still reads "Read by the
    /// agent", and the turn's files stay under the prompt that started it. (One still waiting is not logged: a run that ends
    /// first hands it back to the composer.)</summary>
    private void LogReadSteering(string sessionId, SteerMessage message)
    {
        if (Session(sessionId) is null) return;
        Log.RecordItem(sessionId, "user", message.Text, steered: true, attachments: SteeringBadges(sessionId, message.Id));
    }
}
