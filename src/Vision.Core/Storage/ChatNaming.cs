using System.Globalization;
using System.Text;

namespace Vision.Core;

// MARK: - Chat names that keep up with the chat
//
// A new chat gets a working title at once (its first line), then the model names it from its first reply. As the chat moves
// on, the model is asked now and then whether the name still fits — after a few turns and a while, or straight after a turn
// that changed files, finished a goal or finished its plan — and answers KEEP or a new name. Only a title the harness gave is
// ever changed: one the user typed, and the ones an automation, a task list or another app set for their chats, are left
// alone. Where the title came from is kept with the chat, so a restart doesn't forget that the user named it. The same rules
// as Vision for macOS (ChatNaming.swift); the host side is AgentHost.ChatNaming.cs.

/// <summary>Where a chat's title came from.</summary>
public enum TitleSource
{
    /// <summary>Typed by the user (Rename…, a worktree chat's name). The harness never changes it.</summary>
    User,
    /// <summary>The harness's own: "New chat", the first-line working title, or a name the model gave. The model may rename it.</summary>
    Auto,
    /// <summary>Set by what made the chat: an automation's, a task list's "Earlier tasks", another app's. Left alone.</summary>
    Fixed,
}

public static class TitleSources
{
    /// <summary>The stored value ("user", "auto", "fixed" — the same as Vision for macOS).</summary>
    public static string Raw(this TitleSource source) => source switch
    {
        TitleSource.User => "user",
        TitleSource.Auto => "auto",
        _ => "fixed",
    };

    /// <summary>The source a stored value names; null for none (a chat stored before it was kept) or one this build doesn't know.</summary>
    public static TitleSource? FromRaw(string? raw) => raw switch
    {
        "user" => TitleSource.User,
        "auto" => TitleSource.Auto,
        "fixed" => TitleSource.Fixed,
        _ => null,
    };
}

/// <summary>Settings › General › Chats › Name chats.</summary>
public enum ChatNamingMode
{
    /// <summary>The first line of the first message stays the title.</summary>
    Off,
    /// <summary>The model names the chat once, from its first reply.</summary>
    FirstReply,
    /// <summary>The model names the chat from its first reply, then renames it when the work has clearly moved on.</summary>
    KeepUp,
}

public static class ChatNamingModes
{
    /// <summary>The setting's default.</summary>
    public const ChatNamingMode Default = ChatNamingMode.KeepUp;

    public static IReadOnlyList<ChatNamingMode> All { get; } = [ChatNamingMode.Off, ChatNamingMode.FirstReply, ChatNamingMode.KeepUp];

    /// <summary>The stored value ("off", "firstReply", "keepUp" — the same as Vision for macOS).</summary>
    public static string Raw(this ChatNamingMode mode) => mode switch
    {
        ChatNamingMode.Off => "off",
        ChatNamingMode.FirstReply => "firstReply",
        _ => "keepUp",
    };

    /// <summary>The mode a stored value names; null for none or one this build doesn't know.</summary>
    public static ChatNamingMode? FromRaw(string? raw) => raw switch
    {
        "off" => ChatNamingMode.Off,
        "firstReply" => ChatNamingMode.FirstReply,
        "keepUp" => ChatNamingMode.KeepUp,
        _ => null,
    };

    public static string Label(this ChatNamingMode mode) => mode switch
    {
        ChatNamingMode.Off => "Off",
        ChatNamingMode.FirstReply => "From the first reply",
        _ => "Keep up with the chat",
    };

    public static string Detail(this ChatNamingMode mode) => mode switch
    {
        ChatNamingMode.Off => "A new chat keeps the first line of its first message as its title.",
        ChatNamingMode.FirstReply => "The chat's own model names it once, from its first reply.",
        _ => "The chat's own model names it from its first reply and renames it when the work moves on. Titles you type are never changed.",
    };
}

/// <summary>What a chat has done since the model last named it or looked at its name. Not kept across launches.</summary>
public sealed class ChatNamingActivity
{
    /// <summary>The most file names kept.</summary>
    public const int MaxFiles = 12;

    /// <summary>Turns that finished.</summary>
    public int Turns { get; set; }
    /// <summary>Names of the files those turns changed (newest last, a dozen at most).</summary>
    public List<string> Files { get; } = [];
    /// <summary>A <c>/goal</c> finished complete.</summary>
    public bool GoalCompleted { get; set; }
    /// <summary>The turn's step list went from unfinished to all done.</summary>
    public bool PlanCompleted { get; set; }
    /// <summary>The goal the chat worked on, if any.</summary>
    public string? Goal { get; set; }

    /// <summary>Note files a turn changed: an empty name is skipped, a name already there moves to the end, and only the last
    /// <see cref="MaxFiles"/> stay.</summary>
    public void AddFiles(IEnumerable<string?> names)
    {
        foreach (var name in names)
        {
            if (string.IsNullOrEmpty(name)) continue;
            Files.Remove(name);
            Files.Add(name);
        }
        if (Files.Count > MaxFiles) Files.RemoveRange(0, Files.Count - MaxFiles);
    }
}

/// <summary>How often a title that only drifts is looked at again: after <paramref name="TurnsBetween"/> turns, and no sooner
/// than <paramref name="MinimumInterval"/> since the last look.</summary>
public sealed record ChatNamingRule(int TurnsBetween, TimeSpan MinimumInterval)
{
    /// <summary>Every three turns, and at most every ten minutes.</summary>
    public static ChatNamingRule Standard { get; } = new(3, TimeSpan.FromMinutes(10));
}

public enum ChatNamingDecision
{
    /// <summary>Leave the title alone.</summary>
    None,
    /// <summary>Name the chat for the first time (the working title is still up).</summary>
    Name,
    /// <summary>Ask whether the name still fits.</summary>
    Rename,
}

/// <summary>What the model is told about the chat: its title, the last few things the user asked (oldest first), the latest
/// reply, the names of files the recent work changed, and its goal.</summary>
public sealed record ChatNamingContext(string CurrentTitle, IReadOnlyList<string> Prompts, string Reply, IReadOnlyList<string> Files,
                                       string? Goal);

/// <summary>What the model answered.</summary>
public abstract record ChatNamingAnswer
{
    /// <summary>The current title still fits.</summary>
    public sealed record Keep : ChatNamingAnswer;
    public sealed record Title(string Text) : ChatNamingAnswer;
    /// <summary>Nothing usable: several lines, too long, too short, an apology.</summary>
    public sealed record Unusable : ChatNamingAnswer;
}

public static class ChatNaming
{
    /// <summary>How the first-name request's system prompt starts (tests and the fake model server tell naming requests apart by it).</summary>
    public const string NamePromptStart = "You name chat sessions";
    /// <summary>How the keep-or-rename request's system prompt starts.</summary>
    public const string KeepPromptStart = "You keep chat session titles";
    /// <summary>The most a naming answer may be: a title is a few words.</summary>
    public const int MaxTokens = 24;

    /// <summary>Whether to ask the model about a chat's title after a turn: only a harness-made title, never with the setting
    /// off; the first name once there is a reply; after that (keeping up only) once the chat has done something that changes
    /// what it is about, or every few turns and no more often than the rule's interval.</summary>
    public static ChatNamingDecision Decide(ChatNamingMode mode, TitleSource source, DateTimeOffset? lastChecked,
                                            ChatNamingActivity activity, DateTimeOffset now, ChatNamingRule? rule = null)
    {
        rule ??= ChatNamingRule.Standard;
        if (mode == ChatNamingMode.Off || source != TitleSource.Auto) return ChatNamingDecision.None;
        if (lastChecked is not { } checkedAt) return activity.Turns > 0 ? ChatNamingDecision.Name : ChatNamingDecision.None;
        if (mode != ChatNamingMode.KeepUp || activity.Turns == 0) return ChatNamingDecision.None;
        if (activity.Files.Count > 0 || activity.GoalCompleted || activity.PlanCompleted) return ChatNamingDecision.Rename;
        if (activity.Turns >= rule.TurnsBetween && now - checkedAt >= rule.MinimumInterval) return ChatNamingDecision.Rename;
        return ChatNamingDecision.None;
    }

    /// <summary>Where the title of a chat stored before titles' sources were kept came from, guessed in the safe direction: the
    /// harness's placeholders and a title that is the start of the first message are the harness's; a task's ("🚀 …") and an
    /// automation's ("⏰ …") are theirs; anything else may have been typed, so it is the user's.</summary>
    public static TitleSource InferredSource(string title, string? firstPrompt, bool isAgent)
    {
        if (title.StartsWith("🚀", StringComparison.Ordinal) || title.StartsWith("⏰", StringComparison.Ordinal)) return TitleSource.Fixed;
        var trimmed = title.Trim();
        if (trimmed.Length == 0 || trimmed == "New chat" || (isAgent && trimmed == "Agent")) return TitleSource.Auto;
        if (firstPrompt is not null)
        {
            var firstLine = firstPrompt.Split('\n').FirstOrDefault(line => line.Length > 0) ?? firstPrompt;
            // The working title is the trimmed first line, cut to 48 characters.
            if (firstLine.TrimStart().StartsWith(trimmed, StringComparison.Ordinal) || TextUtil.Prefix(firstLine, 48) == title)
                return TitleSource.Auto;
        }
        return TitleSource.User;
    }

    private static readonly string[] Quotes = ["\"", "“", "”", "`", "**"];
    private static readonly string[] Leads = ["New title:", "Title:"];
    private static readonly char[] EndPunctuation = ['.', '…', '-', '—', '*', '#', ':', '\'', '‘', '’'];
    private static readonly string[] Refusals = ["sorry", "i can't", "i cannot", "as an ai", "here is", "here's"];

    /// <summary>Read the model's answer: quotes, a "Title:" lead-in and end punctuation go; KEEP (or the current title again)
    /// keeps it; several lines, too few or too many letters or words are ignored rather than cut into nonsense.</summary>
    public static ChatNamingAnswer Read(string raw, string current)
    {
        var text = raw;
        // A model that thinks out loud anyway: its closed reasoning goes.
        while (true)
        {
            var open = text.IndexOf("<think>", StringComparison.Ordinal);
            if (open < 0) break;
            var close = text.IndexOf("</think>", open + "<think>".Length, StringComparison.Ordinal);
            if (close < 0) break;
            text = text.Remove(open, close + "</think>".Length - open);
        }
        foreach (var quote in Quotes) text = text.Replace(quote, "", StringComparison.Ordinal);
        text = text.Trim();
        foreach (var lead in Leads)
        {
            if (text.StartsWith(lead, StringComparison.OrdinalIgnoreCase)) text = text[lead.Length..];
        }
        text = text.Trim().Trim(EndPunctuation).Trim();
        if (string.Equals(text, "KEEP", StringComparison.OrdinalIgnoreCase)) return new ChatNamingAnswer.Keep();
        var length = new StringInfo(text).LengthInTextElements;
        if (text.Contains('\n') || length < 3 || length > 60) return new ChatNamingAnswer.Unusable();
        if (text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length > 8) return new ChatNamingAnswer.Unusable();
        var lower = text.ToLowerInvariant();
        if (lower == "new chat" || Refusals.Any(r => lower.StartsWith(r, StringComparison.Ordinal))) return new ChatNamingAnswer.Unusable();
        if (string.Equals(text, current.Trim(), StringComparison.OrdinalIgnoreCase)) return new ChatNamingAnswer.Keep();
        return new ChatNamingAnswer.Title(text);
    }

    /// <summary>The naming request: the chat's own model, no tools, no thinking, a couple of dozen tokens. <paramref name="canKeep"/>
    /// is false for a first name and for Rename with AI, which always want a title back.</summary>
    public static LlmRequest Request(ChatNamingContext context, bool canKeep, string model)
    {
        const string rules = "Plain words, no quotes, no punctuation at the end, no \"Chat about\". Name the work, not the greeting.";
        var system = canKeep
            ? KeepPromptStart + " up to date. Given a chat's current title and what has happened in it recently, answer KEEP if the " +
              "title still describes the work, or a new 3-6 word title if the focus of the work has clearly changed. Prefer KEEP " +
              "unless the focus has clearly changed. " + rules + " Answer with KEEP or the new title alone."
            : NamePromptStart + ". Reply with a 3-6 word title for the conversation: " + rules;
        var parts = new List<string>();
        if (canKeep) parts.Add($"Current title: {Clip(context.CurrentTitle, 80)}");
        var prompts = context.Prompts.TakeLast(3).Select(p => Clip(p, 400)).Where(p => p.Length > 0).ToList();
        if (prompts.Count > 0)
        {
            var list = new StringBuilder(prompts.Count == 1 ? "User's message:\n" : "User's recent messages:\n");
            list.AppendJoin("\n", prompts.Select(p => $"- {p}"));
            parts.Add(list.ToString());
        }
        if (context.Reply.Length > 0) parts.Add($"Assistant's latest reply:\n{Clip(context.Reply, 1_000)}");
        if (context.Files.Count > 0) parts.Add($"Files changed: {string.Join(", ", context.Files.TakeLast(ChatNamingActivity.MaxFiles))}");
        if (context.Goal is { Length: > 0 } goal) parts.Add($"Goal: {Clip(goal, 300)}");
        parts.Add(canKeep ? "Answer:" : "Title:");
        return new LlmRequest(system, [LlmMessage.User(string.Join("\n\n", parts))], [], model, Temperature: null,
            MaxTokens: MaxTokens, Thinking: ThinkingLevel.Off);
    }

    /// <summary>The start of <paramref name="text"/>, trimmed, marked when cut.</summary>
    public static string Clip(string text, int limit)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= limit ? trimmed : TextUtil.Prefix(trimmed, limit) + "…";
    }
}
