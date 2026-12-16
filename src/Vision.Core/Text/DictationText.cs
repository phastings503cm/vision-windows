using System.Text.RegularExpressions;

namespace Vision.Core;

// MARK: - Voice input and read-aloud: the parts that are only text
//
// The app's voice input (Ctrl+Shift+Space) hears speech through Windows' speech recognition and writes it into the prompt
// as it firms up; read-aloud speaks replies. What happens to the words on the way is plain string work, kept here so it
// can be tested without a microphone (Vision for macOS keeps the same pieces in DictationText.swift):
//
// - `DictationTranscript` merges the recognizer's results. Windows reports each phrase as guesses ("hypotheses") that
//   are replaced as it hears more, then once as a final result; the next phrase starts afresh. Each phrase's text is kept
//   under its number and the pieces are joined in order, so a revised guess replaces itself instead of being added twice.
// - `DictationInsertion` decides the spaces between what was already typed and what is dictated, and, after an edit
//   underneath, which of the words heard are already in the box (by word, not letter: the guesses are lowercase and bare,
//   the final result capitalised and punctuated).
// - `DictationTyping` writes the transcript into a text box at the caret, replacing its own words as they're revised.
// - `VoiceCommand` notices a spoken "send it" at the end of a dictation.
// - `SpeechText` turns a markdown reply into something worth hearing: no code blocks, no link addresses, no asterisks.

/// <summary>The words heard so far in one dictation, across every phrase (or recognition task) it took.</summary>
public sealed class DictationTranscript
{
    /// <summary>One phrase's text.</summary>
    public sealed class Segment(int generation, string current, bool isFinal)
    {
        public int Generation { get; } = generation;
        /// <summary>Text the recognizer reported and then started over from (Apple's on-device recognition after a pause).</summary>
        public List<string> Frozen { get; } = [];
        /// <summary>The phrase's latest text.</summary>
        public string Current { get; set; } = current;
        public bool IsFinal { get; set; } = isFinal;
    }

    private readonly List<Segment> _segments = [];

    public IReadOnlyList<Segment> Segments => _segments;

    /// <summary>Whether a much shorter, different result within one phrase means the recognizer started over (keep the
    /// earlier text) rather than revised it. Off for Windows, where each phrase has its own number already and a final
    /// result can legitimately differ a lot from the last guess.</summary>
    public bool DetectsRestarts { get; init; } = true;

    /// <summary>A result for the phrase numbered <paramref name="generation"/>: the whole of its text so far.</summary>
    public void Apply(string text, int generation, bool isFinal)
    {
        text = text.Trim();
        if (_segments.Find(s => s.Generation == generation) is { } segment)
        {
            // A finished phrase is settled; a stray late result doesn't undo it.
            if (segment.IsFinal) return;
            if (DetectsRestarts && StartsOver(segment.Current, text)) segment.Frozen.Add(segment.Current);
            segment.Current = text;
            segment.IsFinal = isFinal;
            return;
        }
        var at = _segments.FindIndex(s => s.Generation > generation);
        _segments.Insert(at < 0 ? _segments.Count : at, new Segment(generation, text, isFinal));
    }

    /// <summary>Everything heard, in order, one space between the pieces.</summary>
    public string Text => string.Join(" ", _segments
        .SelectMany(s => s.Frozen.Append(s.Current))
        .Select(s => s.Trim())
        .Where(s => s.Length > 0));

    public bool IsEmpty => Text.Length == 0;

    /// <summary>Whether a phrase's new text starts again rather than revising what it had: much shorter, and sharing few of
    /// the old text's leading words. A revision ("I want to" → "I wanted") keeps most of its length, or rewrites only the
    /// tail and so keeps most of the words in front; a fresh start after a pause ("I want to build an app that…" → "I also")
    /// may happen to share a first word like "I" or "The", but not half the sentence.</summary>
    public static bool StartsOver(string previous, string next)
    {
        previous = previous.Trim();
        next = next.Trim();
        if (previous.Length == 0 || next.Length == 0) return false;
        if (next.Length * 2 >= previous.Length) return false;
        var old = Words(previous);
        var fresh = Words(next);
        var shared = old.Zip(fresh).TakeWhile(pair => pair.First == pair.Second).Count();
        return shared < Math.Max(1, old.Count / 2);
    }

    private static List<string> Words(string text)
    {
        var words = new List<string>();
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var separator = i == text.Length || char.IsWhiteSpace(text[i]) || char.IsPunctuation(text[i]);
            if (!separator && start < 0) start = i;
            else if (separator && start >= 0)
            {
                words.Add(text[start..i].ToLowerInvariant());
                start = -1;
            }
        }
        return words;
    }
}

/// <summary>Where dictated words meet what was typed.</summary>
public static class DictationInsertion
{
    /// <summary><paramref name="text"/> as it goes in after <paramref name="preceding"/> (the character before the caret, null
    /// at the start): a space first unless the caret already follows a space or a line break, or the words begin with
    /// punctuation.</summary>
    public static string Spaced(string text, char? preceding)
    {
        if (text.Length == 0 || preceding is not { } before || char.IsWhiteSpace(before)) return text;
        if (".,;:!?)]}’'\"".Contains(text[0])) return text;
        if ("([{\"‘“/".Contains(before)) return text;
        return " " + text;
    }

    /// <summary>A space to put after <paramref name="text"/> when it goes in right before a word (<paramref name="following"/>
    /// is the character after the caret), so dictating in front of "and report" doesn't give "quicklyand report".</summary>
    public static bool NeedsSpaceAfter(string text, char? following) =>
        text.Length > 0 && following is { } after && char.IsLetterOrDigit(after)
        && !char.IsWhiteSpace(text[^1]) && !"([{\"‘“/".Contains(text[^1]);

    /// <summary>How much of <paramref name="transcript"/> is new after <paramref name="consumed"/> was already written in. The
    /// two are compared word by word, ignoring case and punctuation, because Windows' guesses are lowercase and bare
    /// ("fix the parser") while the phrase's final result is capitalised and punctuated ("Fix the parser."): what follows
    /// the last word they share is new. Where the recognizer revised a word already written, the rest starts with that
    /// word, whole ("two" → "too" gives "too", not "oo").</summary>
    public static string Remainder(string transcript, string consumed)
    {
        if (consumed.Length == 0) return transcript;
        var heard = Words(transcript);
        var written = Words(consumed);
        var shared = 0;
        while (shared < heard.Count && shared < written.Count && heard[shared].Key == written[shared].Key) shared++;
        int from;
        if (shared < written.Count) from = shared < heard.Count ? heard[shared].Start : transcript.Length;
        else from = shared == 0 ? 0 : heard[shared - 1].End;
        return transcript[from..].Trim(' ', '\t');
    }

    /// <summary>The words of <paramref name="text"/> (runs between spaces), each with where it is and what it says with case
    /// and punctuation left out; a run that is only punctuation ("—") isn't a word.</summary>
    private static List<(int Start, int End, string Key)> Words(string text)
    {
        var words = new List<(int, int, string)>();
        var i = 0;
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                i++;
                continue;
            }
            var start = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i])) i++;
            var key = new string(text[start..i].Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
            if (key.Length > 0) words.Add((start, i, key));
        }
        return words;
    }
}

/// <summary>One change to a text box: replace <see cref="Length"/> characters at <see cref="Start"/> with
/// <see cref="Replacement"/>, then put the caret at <see cref="Caret"/>.</summary>
public readonly record struct DictationEdit(int Start, int Length, string Replacement, int Caret);

/// <summary>
/// Types a dictation into a text box at the caret, replacing its own words as they're revised: a guess that becomes
/// "fix the bug" and then "Fix the bug in the parser" changes the same stretch of the box, never adds a second copy. If the
/// person edits the box meanwhile (or it is replaced under it), what was typed stays and the rest goes in at the new caret.
/// </summary>
public sealed class DictationTyping
{
    /// <summary>Where the dictated words start.</summary>
    private int _anchor;
    /// <summary>The text this last put at the anchor (at first: the selection it replaces).</summary>
    private string _placed;
    /// <summary>Transcript text already written in at an earlier anchor.</summary>
    private string _consumed = "";
    private string _lastTranscript = "";
    /// <summary>The box's text as this last left it (or found it). Any other text means it was edited underneath — anywhere,
    /// even before the first words came, when there is nothing at the anchor yet to compare.</summary>
    private string _expected;
    /// <summary>Where the selection the dictation replaces started, and how long it was.</summary>
    private readonly int _start, _selected;
    /// <summary>Where the caret goes after the words (before a space added to keep them off the next word).</summary>
    private int _wordsEnd;
    private bool _moved;

    /// <param name="text">The box's text when listening starts.</param>
    /// <param name="selectionStart">The caret, or the start of the selection the words replace.</param>
    public DictationTyping(string text, int selectionStart, int selectionLength = 0)
    {
        Original = text;
        _anchor = _start = _wordsEnd = Math.Clamp(selectionStart, 0, text.Length);
        _selected = Math.Clamp(selectionLength, 0, text.Length - _anchor);
        _placed = text.Substring(_anchor, _selected);
        _expected = text;
    }

    /// <summary>The box's text when listening started.</summary>
    public string Original { get; }

    /// <summary>The edit that makes the box show <paramref name="transcript"/> (everything heard so far), given the box's
    /// text and caret now; null when the box already shows it.</summary>
    public DictationEdit? Show(string text, int caret, string transcript)
    {
        if (text != _expected)
        {
            // Edited underneath: keep what's there, carry on at the caret.
            _consumed = _lastTranscript;
            _anchor = _wordsEnd = Math.Clamp(caret, 0, text.Length);
            _placed = "";
            _moved = true;
        }
        _lastTranscript = transcript;
        var words = DictationInsertion.Remainder(transcript, _consumed);
        var insert = DictationInsertion.Spaced(words, _anchor > 0 ? text[_anchor - 1] : null);
        var wordsEnd = _anchor + insert.Length;
        var after = _anchor + _placed.Length;
        if (DictationInsertion.NeedsSpaceAfter(insert, after < text.Length ? text[after] : null)) insert += " ";
        if (insert == _placed)
        {
            _expected = text;
            return null;
        }
        _expected = string.Concat(text.AsSpan(0, _anchor), insert, text.AsSpan(after));
        _placed = insert;
        _wordsEnd = wordsEnd;
        return new DictationEdit(_anchor, after - _anchor, insert, wordsEnd);
    }

    /// <summary>Whether the box holds just what this last left in it (nothing typed or replaced since).</summary>
    public bool IsCurrent(string text) => text == _expected;

    /// <summary>The whole dictation as one edit of <see cref="Original"/> — the selection it started on replaced with the
    /// words there now — so it can be undone in one step. Null once the box was edited underneath (the words then went in
    /// at more than one place).</summary>
    public DictationEdit? Whole => _moved ? null : new DictationEdit(_start, _selected, _placed, _wordsEnd);
}

/// <summary>A spoken instruction at the end of a dictation.</summary>
public static class VoiceCommand
{
    /// <summary>Endings that send whatever comes before them. Bare "send" counts only after a sentence ends (or alone), so a
    /// prompt that merely ends with the word ("an email to send") isn't mistaken for one.</summary>
    private static readonly string[] SendPhrases =
    [
        "send it now", "send it", "send that", "send the message", "send message", "send now",
        "please send", "okay send", "ok send", "and send",
    ];

    /// <summary>Words that, just before "send it", make it part of the sentence rather than a command to Vision: "but don't
    /// send it", "then I will send it", "remember to send it", "before we send it".</summary>
    private static readonly HashSet<string> InASentence = new(StringComparer.Ordinal)
    {
        "don't", "dont", "not", "never", "won't", "wont", "can't", "cant", "cannot", "shouldn't", "shouldnt", "didn't",
        "didnt", "doesn't", "doesnt", "wouldn't", "wouldnt", "will", "would", "should", "could", "can", "might", "must",
        "may", "shall", "to", "i", "we", "you", "they", "he", "she", "i'll", "we'll", "you'll", "they'll", "he'll",
        "she'll", "who",
    };

    private static readonly char[] Trailing = [.. " \t\r\n.,!?;:…"];

    /// <summary>When <paramref name="text"/> ends with a send command: the text before it, trimmed (possibly empty). Null
    /// otherwise.</summary>
    public static string? StrippingSend(string text)
    {
        var body = text.Trim(Trailing);
        var lower = body.ToLowerInvariant();
        foreach (var phrase in SendPhrases)
        {
            if (!lower.EndsWith(phrase, StringComparison.Ordinal)) continue;
            var start = lower.Length - phrase.Length;
            if (start > 0 && char.IsLetter(lower[start - 1])) continue;
            // "Draft the reply but don't send it" is a prompt, not a command.
            if (phrase.StartsWith("send", StringComparison.Ordinal) && InASentence.Contains(WordBefore(lower, start))) return null;
            return Before(body, start);
        }
        if (!lower.EndsWith("send", StringComparison.Ordinal)) return null;
        var at = lower.Length - 4;
        if (at == 0) return "";
        var earlier = lower[..at].TrimEnd(' ', '\t');
        if (earlier.Length == 0 || !".!?,;:".Contains(earlier[^1])) return null;
        return Before(body, at);
    }

    private static string Before(string body, int index) => body[..index].Trim(' ', '\t', '\r', '\n', ',', ';', ':');

    /// <summary>The word just before <paramref name="index"/> in lowercase <paramref name="text"/> (curly apostrophes made
    /// straight); empty at the start, or after punctuation, where a new sentence or clause starts.</summary>
    private static string WordBefore(string text, int index)
    {
        var end = index;
        while (end > 0 && char.IsWhiteSpace(text[end - 1])) end--;
        var start = end;
        while (start > 0 && (char.IsLetter(text[start - 1]) || text[start - 1] is '\'' or '’')) start--;
        return text[start..end].Replace('’', '\'');
    }
}

/// <summary>A markdown reply turned into text worth reading aloud.</summary>
public static partial class SpeechText
{
    /// <summary>What a code block becomes when spoken.</summary>
    public const string CodeBlockNote = "(code block)";

    public static string Plain(string markdown)
    {
        var lines = new List<string>();
        var inFence = false;
        foreach (var raw in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = raw.Trim(' ', '\t');
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                if (!inFence) lines.Add(CodeBlockNote);
                inFence = !inFence;
                continue;
            }
            if (inFence) continue;
            if (Speakable(trimmed) is { } line) lines.Add(line);
        }
        // Blank runs fold to one; a heading or list item already ends its sentence.
        var output = new List<string>();
        foreach (var line in lines)
        {
            if (line.Length == 0 && (output.Count == 0 || output[^1].Length == 0)) continue;
            output.Add(line);
        }
        return string.Join("\n", output).Trim();
    }

    /// <summary>One line, or null to leave it out (rules, table separators).</summary>
    internal static string? Speakable(string line)
    {
        if (line.Length == 0) return "";
        // Horizontal rules and table separator rows.
        if (line.All(c => "-*_ ".Contains(c)) && line.Count(c => c != ' ') >= 3) return null;
        if (line.StartsWith('|') && line.All(c => "|-: ".Contains(c))) return null;
        var endsSentence = false;
        // Headings.
        if (line.StartsWith('#'))
        {
            line = line.TrimStart('#').Trim(' ', '\t');
            endsSentence = true;
        }
        // Quotes, then list markers and task boxes.
        while (line.StartsWith('>')) line = line[1..].Trim(' ', '\t');
        line = ListMarker().Replace(line, "");
        line = TaskBox().Replace(line, "");
        // Table rows: the cells, read as a list.
        if (line.StartsWith('|'))
        {
            line = string.Join(", ", line.Split('|').Select(c => c.Trim()).Where(c => c.Length > 0));
            endsSentence = true;
        }
        line = Inline(line);
        if (endsSentence && line.Length > 0 && !".!?:;".Contains(line[^1])) line += ".";
        return line;
    }

    /// <summary>Inline markdown: images and links by their words, code by its text, emphasis and HTML tags dropped, bare
    /// addresses as "link".</summary>
    internal static string Inline(string text)
    {
        var s = text;
        s = Image().Replace(s, "$1");
        s = Link().Replace(s, "$1");
        s = AngleUrl().Replace(s, "link");
        s = BareUrl().Replace(s, "link");
        s = Code().Replace(s, "$1");
        s = Tag().Replace(s, "");
        s = Strong().Replace(s, "$2");
        s = Strike().Replace(s, "$1");
        s = StarEmphasis().Replace(s, "$1");
        s = UnderscoreEmphasis().Replace(s, "$1");
        s = Spaces().Replace(s, " ");
        return s.Trim(' ', '\t');
    }

    [GeneratedRegex(@"^([-*+]|\d{1,3}[.)])\s+")] private static partial Regex ListMarker();
    [GeneratedRegex(@"^\[[ xX]\]\s+")] private static partial Regex TaskBox();
    [GeneratedRegex(@"!\[([^\]]*)\]\([^)]*\)")] private static partial Regex Image();
    [GeneratedRegex(@"\[([^\]]+)\]\([^)]*\)")] private static partial Regex Link();
    [GeneratedRegex(@"<(https?://[^>]+)>")] private static partial Regex AngleUrl();
    [GeneratedRegex(@"https?://[^\s)]*[^\s).,;:!?]")] private static partial Regex BareUrl();
    [GeneratedRegex(@"`([^`]*)`")] private static partial Regex Code();
    [GeneratedRegex(@"</?[A-Za-z][^>]*>")] private static partial Regex Tag();
    [GeneratedRegex(@"(\*\*|__)(.+?)\1")] private static partial Regex Strong();
    [GeneratedRegex(@"~~(.+?)~~")] private static partial Regex Strike();
    [GeneratedRegex(@"(?<![\w*])\*(?!\s)(.+?)(?<!\s)\*(?![\w*])")] private static partial Regex StarEmphasis();
    [GeneratedRegex(@"(?<![\w_])_(?!\s)(.+?)(?<!\s)_(?![\w_])")] private static partial Regex UnderscoreEmphasis();
    [GeneratedRegex(@"[ \t]{2,}")] private static partial Regex Spaces();
}
