using System.IO;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - A compaction's key facts go to memory
//
// After /compact or an automatic compaction, the summary's "Key facts" (CompactionFacts) are saved as notes, attributed to the
// chat: what a long conversation learned about the user or the project outlives it, and the Memories timeline shows it as
// learned there. Not while memory is off, in Plan only mode (which changes nothing, memory included), or in a Sensitive chat
// (its content stays in the chat). The notes are written off the UI thread; a note that says the same as one already kept
// updates it instead of piling up beside it (MemoryStore.Save).

public sealed partial class AgentHost
{
    /// <summary>Keep <paramref name="summary"/>'s key facts as notes of <paramref name="vm"/>'s project (everywhere for a chat
    /// without one).</summary>
    private void RememberKeyFacts(SessionVM vm, string summary)
    {
        if (!Config.MemoryEnabled || vm.Preset == PermissionPreset.Plan || IsSensitive(vm)) return;
        var drafts = CompactionFacts.Drafts(summary, vm.Id, vm.Title, KeyFactsProject(vm));
        if (drafts.Count == 0) return;
        var memory = Memory;
        _ = Task.Run(() =>
        {
            foreach (var draft in drafts)
            {
                try
                {
                    memory.Save(draft);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    // Memory is a help, never a reason for a compaction to fail: the summary already carries the fact.
                }
            }
        });
    }

    /// <summary>The project a chat's facts belong to, as memory_save files a fact: its folder, or everywhere for a chat without a
    /// real project (a regular chat, Agent mode's own folder, the user's home folder).</summary>
    private static string? KeyFactsProject(SessionVM vm)
    {
        if (vm.WorkspacePath is not { } path || IsAgentWorkspace(path)) return null;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return home.Length > 0 && string.Equals(MemoryStore.NormalizeProject(path), MemoryStore.NormalizeProject(home), StringComparison.OrdinalIgnoreCase)
            ? null
            : path;
    }
}
