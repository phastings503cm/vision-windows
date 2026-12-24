using System.Globalization;
using System.Text;

namespace Vision.Core;

// MARK: - A worktree for every new code chat
//
// With "Use worktree" on for a repository, each new code chat works in its own worktree and branch: nothing is asked up
// front. The worktree is made when the chat's first message is sent, and its branch is named after that message
// (`vision/fix-login-bug`), so parallel chats never share a checkout. The rules for when that happens, and the names, are
// here, apart from git and the UI, so they can be tested on their own. The same rules and names as Vision for macOS
// (AutoWorktree.swift).

public static class AutoWorktree
{
    /// <summary>The prefix of branches made this way. The manual "New Chat in a Worktree…" keeps its own (<c>dsh/</c>), so the
    /// two are easy to tell apart in <c>git branch</c>.</summary>
    public const string BranchPrefix = "vision";

    /// <summary>Words that open a prompt without saying what it's about.</summary>
    internal static readonly IReadOnlySet<string> FillerWords = new HashSet<string>(StringComparer.Ordinal)
    {
        "please", "pls", "can", "could", "would", "will", "you", "hey", "hi", "hello", "ok", "okay",
        "so", "i", "we", "id", "need", "want", "wanna", "like", "to", "lets", "let", "us", "go", "ahead",
        "and", "the", "a", "an",
    };

    internal static readonly IReadOnlySet<string> Articles = new HashSet<string>(StringComparer.Ordinal) { "the", "a", "an" };

    /// <summary>The most words, and characters, a branch name takes from the prompt.</summary>
    internal const int MaxWords = 5;
    internal const int MaxLength = 32;

    private static readonly char[] LineBreaks = ['\r', '\n', '\u0085', '\u2028', '\u2029', '\v', '\f'];

    /// <summary>The branch-name part of a prompt: its first line, without the filler it opens with, as a few lowercase ASCII
    /// words joined by dashes. "Please fix the login bug on Safari" → <c>fix-login-bug-on-safari</c>; nothing usable → <c>chat</c>.</summary>
    public static string Slug(string prompt)
    {
        var firstLine = prompt.Split(LineBreaks).FirstOrDefault(line => line.Trim().Length > 0) ?? "";
        // Accents fold first, so "Réparer le menu" names `reparer-le-menu` rather than `r-parer-le-menu`; the compatibility
        // decomposition also folds full-width letters to plain ones.
        var folded = Fold(firstLine).ToLowerInvariant();
        // Words of ASCII letters and digits. An apostrophe joins its word ("let's" → "lets").
        var words = new List<string>();
        var current = new StringBuilder();
        foreach (var character in folded)
        {
            if (character is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                current.Append(character);
            }
            else if (character is '\'' or '’')
            {
                continue;
            }
            else if (current.Length > 0)
            {
                words.Add(current.ToString());
                current.Clear();
            }
        }
        if (current.Length > 0) words.Add(current.ToString());

        // Filler goes from the front only ("fix what you broke" keeps its "you"); articles go everywhere.
        var meaningful = words.SkipWhile(FillerWords.Contains).Where(word => !Articles.Contains(word));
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

    private static string Fold(string text)
    {
        var decomposed = text.Normalize(NormalizationForm.FormKD);
        var output = new StringBuilder(decomposed.Length);
        foreach (var character in decomposed)
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark) output.Append(character);
        return output.ToString();
    }

    /// <summary>A name Windows keeps for a device (con, prn, aux, nul, com0–com9, lpt0–lpt9, any case): no folder can be called
    /// that, so worktree names treat it as taken and "aux" becomes "aux-2".</summary>
    public static bool IsReservedName(string name)
    {
        var n = name.ToLowerInvariant();
        return n is "con" or "prn" or "aux" or "nul"
               || (n.Length == 4 && (n.StartsWith("com", StringComparison.Ordinal) || n.StartsWith("lpt", StringComparison.Ordinal)) && char.IsAsciiDigit(n[3]));
    }

    /// <summary><paramref name="name"/>, or <c>name-2</c>, <c>name-3</c>… — the first that <paramref name="isTaken"/> doesn't claim.</summary>
    public static string UniqueName(string name, Func<string, bool> isTaken)
    {
        if (!isTaken(name)) return name;
        var attempt = 2;
        while (isTaken($"{name}-{attempt}")) attempt++;
        return $"{name}-{attempt}";
    }

    /// <summary>What a chat is like when a message is about to be sent, as far as making it a worktree goes.</summary>
    /// <param name="IsCodeChat">A code chat (one started in Code mode), not a conversation in Chat mode.</param>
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

    // MARK: Files and terminals left where they are

    /// <summary>The button that moves the file tree, editor and terminal to the folder the chat on screen works in.</summary>
    public const string ShowFilesButton = "Show This Chat's Files";

    /// <summary>What the chat says when it moved into its worktree but the file tree, editor and terminal stayed at
    /// <paramref name="shown"/>, because following it would have ended a terminal or dropped unsaved changes.</summary>
    public static string FilesStayedNotice(string shown, bool terminals, bool unsaved)
    {
        var why = terminals && unsaved ? "a terminal is open there and a file has unsaved changes"
            : terminals ? "a terminal is open there"
            : "a file there has unsaved changes";
        return $"📂 The file tree, editor and terminal still show “{shown}”: {why}. {ShowFilesButton}, above the box in Code mode, " +
               "moves them to this chat's worktree.";
    }
}
