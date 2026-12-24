using System.Globalization;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using Vision.App.Infrastructure;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - A chat's metadata: times, reply footers, the files its tool calls changed, and mid-turn messages

public abstract partial class ChatEntryVM
{
    /// <summary>False for a row stored without a time (an older log): it shows none rather than a made-up one.</summary>
    public bool HasTime => TranscriptStamp.Known(At) is not null;
}

public sealed partial class MessageEntryVM
{
    /// <summary>On a turn's last answer: what the turn took — output tokens, decode speed, time to the first token, and the
    /// whole turn's duration. Null on every other message.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStats), nameof(StatsSummary), nameof(StatsExplanation))]
    private GenerationStats? _stats;

    public bool HasStats => Stats is not null;

    /// <summary>"412 tokens · 38.2 tok/s · first token 0.8s · 12.4s".</summary>
    public string StatsSummary => Stats?.Summary ?? "";

    /// <summary>What each figure means (the footer's tooltip).</summary>
    public string? StatsExplanation => Stats?.Explanation;
}

public sealed partial class ToolEntryVM
{
    /// <summary>The files this call created, edited or deleted (empty for one that touched none, or failed).</summary>
    public IReadOnlyList<FileEdit> Edits { get; set; } = [];
}

public sealed partial class SessionVM
{
    /// <summary>When the chat began, in the user's time zone; null for a chat stored before it was kept whose first row has no
    /// time either.</summary>
    [ObservableProperty] private DateTimeOffset? _startedAt = DateTimeOffset.Now;

    /// <summary>The sidebar row's tooltip (<see cref="ChatRowTooltipConverter"/>): the title (it may be cut off in the row) and
    /// when the chat started.</summary>
    public static string RowTooltipFor(string title, DateTimeOffset? startedAt) =>
        title + (TranscriptStamp.Known(startedAt) is { } started ? "\nStarted " + Formatting.FullStamp(started) : "");

    // MARK: Reply footers

    /// <summary>The answer of the turn now ending: the newest reply after the newest prompt (a message sent into the running
    /// turn is part of it — the answer must come after one the agent read); null when the turn has written none.</summary>
    public string? CurrentAnswerId
    {
        get
        {
            for (var i = Entries.Count - 1; i >= 0; i--)
            {
                if (Entries[i] is not MessageEntryVM message || message.Steering is "sent" or "returned") continue;
                if (message.Role == MessageRole.User) return null;
                if (message.Role == MessageRole.Assistant) return message.Id;
            }
            return null;
        }
    }

    /// <summary>Put a turn's footer on its answer.</summary>
    public void SetStats(GenerationStats stats, string entryId)
    {
        if (Entries.LastOrDefault(e => e.Id == entryId) is MessageEntryVM message) message.Stats = stats;
    }

    // MARK: Messages sent into a running turn

    /// <summary>A message the agent read mid-turn, replayed from the log: it stays part of that turn (not a prompt of its own)
    /// and says the agent read it.</summary>
    public string AppendReadSteering(string text, DateTimeOffset at, IReadOnlyList<AttachmentBadge>? attachments = null)
    {
        var entry = new MessageEntryVM(MessageRole.User, text, at: at) { Steering = "read", Attachments = attachments ?? [] };
        Entries.Add(entry);
        ContentChanged?.Invoke();
        return entry.Id;
    }

    // MARK: The files the chat's tool calls changed (the Changed Files panel)

    /// <summary>Every file edit the chat's own tool calls made, in order, with the prompt whose turn made it.</summary>
    public List<FileEditRecord> EditRecords { get; } = [];

    /// <summary>Raised when <see cref="EditRecords"/> changes (a tool call finished, the timeline was replayed) — never per
    /// streamed token.</summary>
    public event Action? FileEditsChanged;

    /// <summary>The newest prompt's entry: the newest user message that wasn't sent into a running turn.</summary>
    public string? LatestPromptId
    {
        get
        {
            for (var i = Entries.Count - 1; i >= 0; i--)
            {
                if (Entries[i] is MessageEntryVM { Role: MessageRole.User, Steering: null } prompt) return prompt.Id;
            }
            return null;
        }
    }

    /// <summary>The file edits since the prompt sent at <paramref name="sentAt"/>: its own turn's, and those of what the chat did by
    /// itself after it (a goal's next round, carrying on once its background agents finished). Without a time, the newest prompt's.</summary>
    public IReadOnlyList<FileEditRecord> EditsSince(DateTimeOffset? sentAt)
    {
        var prompts = new HashSet<string>(StringComparer.Ordinal);
        if (TranscriptStamp.Known(sentAt) is { } since)
        {
            for (var i = Entries.Count - 1; i >= 0; i--)
            {
                if (Entries[i] is not MessageEntryVM { Role: MessageRole.User, Steering: null } prompt) continue;
                // (Saved times are whole seconds. One that isn't tells two prompts sent in the same second apart.)
                var isWhole = prompt.At.Ticks % TimeSpan.TicksPerSecond == 0;
                if (isWhole ? prompt.At.ToUnixTimeSeconds() < since.ToUnixTimeSeconds() : prompt.At < since) break;
                prompts.Add(prompt.Id);
            }
        }
        else if (LatestPromptId is { } latest) prompts.Add(latest);
        return EditRecords.Where(r => r.PromptId is { } id && prompts.Contains(id)).ToList();
    }

    /// <summary>A tool call finished having changed these files: keep them on its card and in <see cref="EditRecords"/>,
    /// under the prompt whose turn this is.</summary>
    public void RecordToolEdits(string toolId, IReadOnlyList<FileEdit> edits)
    {
        if (edits.Count == 0) return;
        if (Entries.LastOrDefault(e => e.Id == toolId) is ToolEntryVM tool) tool.Edits = edits;
        var prompt = LatestPromptId;
        var at = DateTimeOffset.Now;
        EditRecords.AddRange(edits.Select(e => new FileEditRecord(e, prompt, at)));
        FileEditsChanged?.Invoke();
    }

    /// <summary>Rebuild <see cref="EditRecords"/> from the timeline (after it was replayed from disk). A tool row stored before
    /// edits were kept falls back to what its name and preview tell; a failed one changed nothing, unless it kept what it changed
    /// before it stopped (a subagent).</summary>
    public void RebuildFileEdits(string? baseFolder, ShellKind shell)
    {
        EditRecords.Clear();
        string? prompt = null;
        foreach (var entry in Entries)
        {
            switch (entry)
            {
                case MessageEntryVM { Role: MessageRole.User, Steering: null } message:
                    prompt = message.Id;
                    break;
                case ToolEntryVM tool when tool.IsOk == true || tool.Edits.Count > 0:
                    var edits = tool.Edits.Count > 0 ? tool.Edits : FileEdits.Fallback(tool.Name, tool.Preview, baseFolder, shell);
                    EditRecords.AddRange(edits.Select(e => new FileEditRecord(e, prompt, entry.At)));
                    break;
            }
        }
        FileEditsChanged?.Invoke();
    }
}

/// <summary>The sidebar row's tooltip from the chat's title and start time (both change while the row is shown).</summary>
public sealed class ChatRowTooltipConverter : IMultiValueConverter
{
    public static ChatRowTooltipConverter Instance { get; } = new();

    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture) =>
        SessionVM.RowTooltipFor(values.ElementAtOrDefault(0) as string ?? "", values.ElementAtOrDefault(1) as DateTimeOffset?);

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
