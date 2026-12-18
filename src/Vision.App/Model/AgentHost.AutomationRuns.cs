using Vision.Core;

namespace Vision.App.Model;

// MARK: - Only the newest runs of each automation stay in the sidebar
//
// Every automation run is a chat of its own; one every 15 minutes made about a hundred chats a day. After each run, the runs of
// that automation beyond the newest 20 go to the Chat Archive (where they can be searched, read and restored), oldest first
// and at most 5 per run, so a long backlog drains gradually instead of being archived all at once. A run is a chat the
// automation named (its fixed title — one the user renamed is theirs); one that is working, waiting on the user, or open on
// screen stays. Archiving goes through the background chat writer, as archiving from the sidebar does. (Vision for macOS
// 0.23: archiveOldAutomationRuns, 330f64a.)

public sealed partial class AgentHost
{
    /// <summary>How many of one automation's run chats stay in the sidebar.</summary>
    public const int AutomationRunsKept = 20;

    /// <summary>At most this many go to the archive per run, oldest first.</summary>
    public const int AutomationRunsArchivedPerRun = 5;

    /// <summary>Why an older run went to the archive.</summary>
    public static string OlderAutomationRunReason(string name) =>
        $"An older run of the automation “{name}” (the newest {AutomationRunsKept} stay in the sidebar).";

    /// <summary>The chats that are runs of the automation called <paramref name="name"/>, newest first.</summary>
    internal IReadOnlyList<SessionVM> AutomationRunChats(string name) =>
        Sessions.Where(s => s.TitleSource == TitleSource.Fixed && s.Title == name)
            .OrderByDescending(s => s.UpdatedAt)
            .ToList();

    /// <summary>Archive the runs of the automation called <paramref name="name"/> beyond the newest <see cref="AutomationRunsKept"/>,
    /// at most <see cref="AutomationRunsArchivedPerRun"/> of them, oldest first. Returns how many went.</summary>
    public int ArchiveOldAutomationRuns(string name)
    {
        var runs = AutomationRunChats(name);
        if (runs.Count <= AutomationRunsKept) return 0;
        var oldestFirst = runs.Skip(AutomationRunsKept).Reverse()
            .Where(vm => vm.Id != SelectedId && IsIdleForEviction(vm))
            .Take(AutomationRunsArchivedPerRun)
            .ToList();
        var archived = 0;
        foreach (var vm in oldestFirst)
            if (ArchiveSession(vm.Id, OlderAutomationRunReason(name))) archived++;
        return archived;
    }
}
