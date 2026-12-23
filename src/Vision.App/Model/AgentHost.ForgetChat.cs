using Vision.Core;

namespace Vision.App.Model;

// MARK: - The app's health: a deleted chat leaves nothing behind
//
// Twenty chats made and deleted over a long day used to leave a little of each in memory: a steering inbox, a git-sync
// choice, Claude Code's "already told you" marks, a backup route… DeleteSession clears what each part of the host keeps per
// chat, and this clears the rest. A turn that ends after its chat went writes nothing back (its run token no longer matches,
// see AgentHost.RunControl.cs), and the chat log keeps nothing for a deleted chat (ConversationLog.Health.cs).
//
// Any new per-chat dictionary or set in AgentHost belongs here (or in its own part's Forget… method called from
// DeleteSession): SessionHealthTests.ADeletedChatLeavesNothingBehind looks through every one of them.

public sealed partial class AgentHost
{
    /// <summary>Clear what DeleteSession's other steps don't: the chat's remaining per-chat state. UI thread.</summary>
    private void ForgetLeftoverChatState(string id)
    {
        lock (_gitSyncOff) _gitSyncOff.Remove(id);
        _claudeChats.Remove(id);
        _claudeKeyNoted.Remove(id);
        _claudeTrustNoted.Remove(id);
        _claudeShieldNoted.Remove(id);
        _retryRoute.Remove(id);
        _failoverNoted.Remove(id);
        _refusedWhileSwitching.Remove(id);
        _dispatchingTask.Remove(id);
        // Its task list's run: told to stop (DeleteSession), and forgotten now, so the chat no longer shows as working its list.
        // The run's own ending no longer finds itself in charge, so the toolbar's count and the PC's keep-awake are settled here.
        if (_chatQueues.Remove(id)) QueueStateChanged();
        _runningSince.Remove(id);
        // A finished goal's offer and picture-taking run, and what its background agents last brought (AgentHost.GoalScreenshot.cs,
        // AgentHost.TurnCap.cs).
        ForgetGoalScreenshotState(id);
        ForgetLongRunState(id);
        // Work still to be merged stays on its branch (AgentHost.AutoMerge.cs).
        _mergesDue.Remove(id);
        _merging.Remove(id);
        _leftoverAfterMerge.Remove(id);
    }

    /// <summary>A chat that still exists (not deleted meanwhile).</summary>
    private bool IsLive(string id) => Session(id) is not null;

    /// <summary>For the diagnostic log: how many processes a deleted chat had running (when it had any, as the Mac logs it).</summary>
    private static void LogChatDeleted(string id, int stopped)
    {
        if (stopped > 0) DiagnosticLog.Info(DiagnosticCategory.Process, $"chat {id} went: stopped {stopped} of its background process(es)");
    }
}
