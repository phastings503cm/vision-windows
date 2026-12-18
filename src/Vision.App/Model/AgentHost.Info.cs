using System.IO;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - What the harness tells the model about itself
//
// `harness_info` answers "what do you have?" from the same stores the UI drives, and `chat_search` reads the same
// conversation files the sidebar does. These are the app-side pieces those tools need (Vision for macOS's
// SelfTools.swift gets them from AppPaths and its own stores).

public sealed partial class AgentHost
{
    /// <summary>The two markdown memory layers (MEMORY.md and the daily logs) under the data folder.</summary>
    public HarnessMemory HarnessMemory { get; private set; } = null!;

    /// <summary>How many prompts the Prompts timeline holds, across every chat (cheap: file sizes, not records).</summary>
    public int PromptCount()
    {
        try
        {
            var folder = PromptStore.Folder;
            if (!Directory.Exists(folder)) return 0;
            var total = 0;
            foreach (var file in Directory.GetFiles(folder, "*.json"))
            {
                var records = PromptStore.Load(Path.GetFileNameWithoutExtension(file));
                total += records?.Count ?? 0;
            }
            return total;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>
    /// The prompts sent before, newest first: this chat's first (oldest to newest), then every other chat's, each text
    /// once — what the composer's Ctrl+Up / Ctrl+Down walks (Vision for macOS 0.21).
    /// </summary>
    public IReadOnlyList<string> EarlierPrompts(string sessionId)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var output = new List<string>();
        var open = Session(sessionId);
        void Take(IEnumerable<PromptRecord> records)
        {
            foreach (var record in records)
            {
                if (record.Text.Trim().Length == 0) continue;
                // With the pictures and files it carried, as lines with their kept paths (AgentHost.Composer.cs).
                var text = RecallTextOf(record, record.ChatId == sessionId || record.ChatId.Length == 0 ? open : null).Trim();
                if (text.Length > 0 && seen.Add(text)) output.Add(text);
            }
        }
        if (open is { } vm)
        {
            if (!vm.PromptHistoryLoaded) LoadPromptHistory(vm);
            Take(vm.PromptHistory.AsEnumerable().Reverse());
        }
        try
        {
            var folder = PromptStore.Folder;
            if (Directory.Exists(folder))
            {
                foreach (var file in Directory.GetFiles(folder, "*.json").OrderByDescending(f => File.GetLastWriteTimeUtc(f)))
                {
                    var id = Path.GetFileNameWithoutExtension(file);
                    if (id == PromptTimelineStore.SafeName(sessionId)) continue;
                    if (PromptStore.Load(id) is not { } records) continue;
                    Take(records.AsEnumerable().Reverse());
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // What this chat has is still worth walking.
        }
        return output;
    }

    /// <summary>The lines `harness_info` adds that only the app knows (automations, when this build has them).</summary>
    public Func<string, string?>? HarnessExtrasHook { get; set; }

    private string? HarnessExtras(string key) => HarnessExtrasHook?.Invoke(key);
}
