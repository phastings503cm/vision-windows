using System.Globalization;
using System.Text;

namespace Vision.Core;

// MARK: - A worktree for every new code chat
//
// With "Use worktree" on for a repository, each new code chat works in its own worktree and branch, the way Claude Code does
// it: nothing is asked up front. The worktree is made when the chat's first message is sent, and its branch is named after that
// message (`vision/fix-login-bug`), so parallel chats never share a checkout. The rules for when that happens, and the names,
// are here, apart from git and the UI, so they can be tested on their own. The same rules and names as Vision for macOS
// (AutoWorktree.swift).

public static class AutoWorktree
{
    /// <summary>The prefix of branches made this way. The manual "New Chat in a Worktree…" keeps its own (<c>dsh/</c>), so
    /// the two are easy to tell apart in <c>git branch</c>.</summary>
    public const string BranchPrefix = "vision/";

    /// <summary>Words that open a prompt without saying what it's about.</summary>
    private static readonly HashSet<string> FillerWords = new(StringComparer.Ordinal)
    {
        "please", "pls", "can", "could", "would", "will", "you", "hey", "hi", "hello", "ok", "okay",
        "so", "i", "we", "id", "need", "want", "wanna", "like", "to", "lets", "let", "us", "go", "ahead",
        "and", "the", "a", "an",
    };

    private static readonly HashSet<string> Articles = new(StringComparer.Ordinal) { "the", "a", "an" };

    /// <summary>The most words, and characters, a branch name takes from the prompt.</summary>
    public const int MaxWords = 5;
    public const int MaxLength = 32;

    /// <summary>Letters that don't come apart into a base letter and an accent, spelled the way a name would be.</summary>
    private static readonly Dictionary<char, string> Spelled = new()
    {
        ['ß'] = "ss", ['æ'] = "ae", ['œ'] = "oe", ['ø'] = "o", ['ł'] = "l", ['đ'] = "d", ['ð'] = "d", ['þ'] = "th", ['ı'] = "i",
    };

    /// <summary>The branch-name part of a prompt: its first line, without the filler it opens with, as a few lowercase ASCII
    /// words joined by dashes. "Please fix the login bug on Safari" → <c>fix-login-bug-on-safari</c>.</summary>
    public static string Slug(string prompt)
    {
        var firstLine = prompt.Replace("\r\n", "\n").Split('\n').FirstOrDefault(line => line.Trim().Length > 0) ?? "";
        // Accents fold first, so "Réparer le menu" names `reparer-le-menu` rather than `r-parer-le-menu`.
        var folded = Fold(firstLine.ToLowerInvariant());
        // Words of ASCII letters and digits. An apostrophe joins its word ("let's" → "lets").
        var words = new List<string>();
        var current = new StringBuilder();
        foreach (var c in folded)
        {
            if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9')) current.Append(c);
            else if (c is '\'' or '’') continue;
            else if (current.Length > 0)
            {
                words.Add(current.ToString());
                current.Clear();
            }
        }
        if (current.Length > 0) words.Add(current.ToString());

        // Filler goes from the front only ("fix what you broke" keeps its "you"); articles go everywhere.
        var meaningful = words.SkipWhile(FillerWords.Contains).Where(w => !Articles.Contains(w));
        var name = "";
        foreach (var word in meaningful.Take(MaxWords))
        {
            var candidate = name.Length == 0 ? word : name + "-" + word;
            if (candidate.Length > MaxLength)
            {
                // One very long first word still names the branch, cut short.
                if (name.Length == 0) name = word[..MaxLength];
                break;
            }
            name = candidate;
        }
        return name.Length == 0 ? "chat" : name;
    }

    /// <summary>"Café" → "cafe", "ｆｉｘ" → "fix": accents dropped, full-width letters made ordinary.</summary>
    private static string Fold(string text)
    {
        var output = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormKD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if (Spelled.TryGetValue(c, out var spelled)) output.Append(spelled);
            else output.Append(c);
        }
        return output.ToString();
    }

    /// <summary>The words of a sent message that name its branch: what was typed, without the full paths of linked files and
    /// folders (a file-only message must not put a local path — and the username in it — into the branch name), and without
    /// the <c>/goal</c> that starts a goal.</summary>
    public static string NamingText(string sent)
    {
        var typed = PromptPaths.Split(sent).Typed.TrimStart();
        if (SlashCommand.Parse(typed) is SlashCommand.Goal goal) return goal.Text;
        return typed;
    }

    /// <summary><paramref name="name"/>, or <c>name-2</c>, <c>name-3</c>… — the first that <paramref name="isTaken"/> doesn't
    /// claim.</summary>
    public static string UniqueName(string name, Func<string, bool> isTaken)
    {
        if (!isTaken(name)) return name;
        var attempt = 2;
        while (isTaken($"{name}-{attempt}")) attempt++;
        return $"{name}-{attempt}";
    }

    /// <summary>What a chat is like when a message is about to be sent, as far as making it a worktree goes.</summary>
    /// <param name="IsCodeChat">Sent from Code mode (not a conversation in Chat mode).</param>
    /// <param name="HasProject">The chat has a project folder.</param>
    /// <param name="IsAgent">An Agent mode thread.</param>
    /// <param name="InWorktree">The chat already works in a worktree.</param>
    /// <param name="HasMessages">The chat already has messages: it began in the checkout it is in.</param>
    /// <param name="OptedOut">The user said to send this chat's messages in the main checkout after all.</param>
    public sealed record ChatFacts(bool IsCodeChat, bool HasProject, bool IsAgent = false, bool InWorktree = false,
                                   bool HasMessages = false, bool OptedOut = false);

    /// <summary>True when this message should first move the chat into a fresh worktree: the repository uses worktrees, and
    /// this is the first message of a code chat that isn't in one yet. A chat that already began in the main checkout stays
    /// there; moving it mid-conversation would leave its work behind.</summary>
    public static bool ShouldCreate(bool projectUsesWorktrees, ChatFacts chat) =>
        projectUsesWorktrees
        && chat.IsCodeChat
        && !chat.IsAgent
        && chat.HasProject
        && !chat.InWorktree
        && !chat.HasMessages
        && !chat.OptedOut;

    /// <summary>Whether a sent message is one that makes the worktree (a prompt, a skill by name, a <c>/goal</c>) rather than
    /// a command that changes nothing in the project (<c>/think</c>, <c>/help</c>…), which runs where the chat is.</summary>
    public static bool MessageMakesWorktree(string text, bool hasAttachments) =>
        hasAttachments || SlashCommand.Parse(text) switch
        {
            null => true,
            SlashCommand.Goal goal => goal.Text.Trim().Length > 0,
            _ => false,
        };
}
