using Vision.Core;

namespace Vision.App.Model;

// MARK: - "Syncing with origin…" while a turn waits on git
//
// Before a turn's git sync really runs (past its switches and its few-minutes throttle), a chat with no activity line says
// "Syncing with origin…"; when git is done the line goes, if it still says that. A slow fetch no longer looks like a stuck
// "Working…". (Vision for macOS 0.22, AppTransport.)

public sealed partial class AgentHost
{
    /// <summary>The working line while a turn waits on git.</summary>
    public const string SyncingStatus = "Syncing with origin…";

    /// <summary>Stands in for git's check (tests hold it to see the line).</summary>
    internal Func<string, CancellationToken, Task<GitSyncReport>>? GitCheckForTesting { get; set; }

    private void ShowSyncing(string chatId)
    {
        void Show()
        {
            if (Session(chatId) is { Activity: null } live) live.Activity = SyncingStatus;
        }
        if (_dispatcher.CheckAccess()) Show();
        else _dispatcher.BeginInvoke(Show);
    }

    private void ClearSyncing(string chatId) => _dispatcher.BeginInvoke(() =>
    {
        if (Session(chatId) is { } live && live.Activity == SyncingStatus) live.Activity = null;
    });
}
