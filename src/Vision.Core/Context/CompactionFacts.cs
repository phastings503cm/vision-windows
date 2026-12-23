using System.Text.RegularExpressions;

namespace Vision.Core;

// MARK: - What a compaction learned, kept as notes
//
// A compaction summary ends with a "Key facts" section (Compaction.KeyFactsInstruction): durable facts about the user, the
// people they work with, project conventions, accounts and tools in play, preferences the user stated. The harness keeps each
// as a note in long-term memory, attributed to the chat it came from — so what one long conversation learned outlives it, and
// the memory timeline says where it was learned. (Vision for macOS: Compaction.keyFacts and HarnessMemory.recordKeyFacts.)

public static partial class CompactionFacts
{
    /// <summary>The source a compaction's notes carry (<see cref="MemoryItem.Source"/>).</summary>
    public const string Source = "compaction";
    /// <summary>At most this many facts are taken from one summary.</summary>
    public const int MaxFacts = 8;
    /// <summary>A note's title: the fact's start.</summary>
    public const int TitleChars = 80;

    /// <summary>The bullet that asks the summarizer for the section (the Mac's words, after the summary's State line).</summary>
    public const string Instruction =
        "- Key facts: 0-6 bullets of anything worth remembering across chats — durable facts about the user, people they work with, " +
        "project conventions, accounts/tools in play, or preferences the user stated. Write each as one standalone sentence. " +
        "Write \"None\" if there are none.";

    /// <summary>The other sections a summary has: one of them starting ends the facts.</summary>
    private static readonly string[] OtherSections = ["task:", "decisions:", "work done:", "open items:", "state:"];

    /// <summary>The "Key facts" section of a compaction summary, as standalone lines: the heading in any markdown form ("Key facts:",
    /// "**Key facts:**", "## Key facts", "- Key facts:"), then its bullets up to a blank line or the next heading. "None" is no fact;
    /// at most <see cref="MaxFacts"/>.</summary>
    public static IReadOnlyList<string> KeyFacts(string summary)
    {
        // (In the model's note only: the user's request carried under it is no summary.)
        var lines = TextUtil.NormalizeNewlines(Compaction.Parts(summary).Note).Split('\n');
        var facts = new List<string>();
        var start = -1;
        var inline = false;
        for (var i = 0; i < lines.Length; i++)
        {
            if (HeadingRest(lines[i]) is not { } rest) continue;
            start = i;
            // "Key facts: None" or "Key facts: the one fact": the section is on its line; only bullets may follow it.
            inline = rest.Length > 0;
            Add(rest);
            break;
        }
        if (start < 0) return [];
        for (var i = start + 1; i < lines.Length && facts.Count < MaxFacts; i++)
        {
            var bare = lines[i].Trim();
            if (bare.Length == 0)
            {
                // A blank line between the heading and its first bullet is layout; one after them ends the section.
                if (facts.Count == 0 && !inline) continue;
                break;
            }
            var bullet = IsBullet(bare);
            if (IsHeading(bare, bullet) || (inline && !bullet)) break;
            Add(bare);
        }
        return facts;

        void Add(string line)
        {
            var fact = Unbulleted(line).Trim();
            if (fact.Length == 0 || IsNone(fact) || facts.Count >= MaxFacts) return;
            facts.Add(fact);
        }
    }

    /// <summary>The notes a summary's key facts become, for the chat it compacted. A fact that looks like a key or password is
    /// left out (memory is plain text); the rest are facts of <paramref name="project"/> (null: everywhere).</summary>
    public static IReadOnlyList<MemoryDraft> Drafts(string summary, string chatId, string? chatTitle, string? project) =>
        KeyFacts(summary)
            .Where(fact => !SecretGuard.LooksLikeSecret(fact))
            .Select(fact => new MemoryDraft
            {
                Title = MemoryText.Clip(fact, TitleChars),
                Body = fact,
                Kind = MemoryKinds.Fact,
                Project = project,
                Source = Source,
                ChatId = chatId,
                ChatTitle = chatTitle,
            })
            .ToList();

    /// <summary>What follows "Key facts" on a heading line ("" for a bare heading), or null when the line isn't that heading.</summary>
    private static string? HeadingRest(string line)
    {
        var text = Unbulleted(line.Trim()).Replace("*", "", StringComparison.Ordinal).Replace("#", "", StringComparison.Ordinal).Trim();
        if (!text.StartsWith("key facts", StringComparison.OrdinalIgnoreCase)) return null;
        var rest = text["key facts".Length..].Trim();
        if (rest.Length == 0) return "";
        if (!rest.StartsWith(':')) return null;
        return rest[1..].Trim();
    }

    private static bool IsBullet(string bare) =>
        bare.StartsWith("- ", StringComparison.Ordinal) || bare.StartsWith("• ", StringComparison.Ordinal)
        || bare.StartsWith("* ", StringComparison.Ordinal) || bare == "-" || NumberedItem().IsMatch(bare);

    /// <summary>The next section: a markdown heading, a bold label, a short "Word:" line, or one of the summary's other sections.</summary>
    private static bool IsHeading(string bare, bool bullet)
    {
        var stripped = bare.Replace("*", "", StringComparison.Ordinal).Replace("#", "", StringComparison.Ordinal)
            .Replace(":", "", StringComparison.Ordinal).Trim();
        if (bare.StartsWith('#')) return true;
        if (bare.StartsWith("**", StringComparison.Ordinal) && (stripped.Length < 30 || bare.TrimEnd('*').EndsWith(':'))) return true;
        if (!bullet && stripped.Length < 30 && !stripped.Contains(' ')) return true;
        var label = Unbulleted(bare).Replace("*", "", StringComparison.Ordinal).TrimStart();
        return OtherSections.Any(section => label.StartsWith(section, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A line without its list marker ("- ", "• ", "* ", "1. ").</summary>
    private static string Unbulleted(string line)
    {
        foreach (var prefix in new[] { "- ", "• ", "* " })
        {
            if (line.StartsWith(prefix, StringComparison.Ordinal)) return line[prefix.Length..];
        }
        return NumberedItem().Match(line) is { Success: true } numbered ? line[numbered.Length..] : line;
    }

    private static bool IsNone(string fact) =>
        fact.TrimEnd('.').Trim() is var word
        && (word.Equals("none", StringComparison.OrdinalIgnoreCase) || word.Equals("n/a", StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex(@"^\d{1,2}[.)]\s+")]
    private static partial Regex NumberedItem();
}
