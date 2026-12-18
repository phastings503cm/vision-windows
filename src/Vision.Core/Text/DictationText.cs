using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Vision.Core;

// MARK: - Voice input and read-aloud: the parts that are only text
//
// Voice input (Ctrl+Shift+Space) hears speech through Windows' dictation and writes it into the prompt as it firms up;
// read-aloud speaks replies. What happens to the words on the way is plain string work, kept here so it can be tested
// without a microphone. The rules are Vision for macOS's (DictationText.swift):
//
// - `DictationTranscript` merges the recognizer's results. Windows reports each phrase as guesses ("hypotheses") that are
//   replaced as it hears more, then once as a final result; the next phrase starts afresh, and a recognition session that
//   ends by itself is followed by a fresh one. Each phrase's text is kept under its number (the Mac's "generation") and the
//   pieces are joined in order, so a revised guess replaces itself instead of being added twice, and a late final lands in
//   its place. A phrase whose new text starts again rather than revising (much shorter, few words in common) keeps what it
//   had.
// - `DictationInsertion` decides the space between what was already typed and what is dictated, and, after an edit
//   underneath, which of the words heard are already in the box.
// - `DictationTyping` writes the transcript into a text box at the caret, replacing its own words as they're revised.
// - `VoiceCommand` notices a spoken "send it" at the end of a dictation.
// - `SpeechText` turns a markdown reply into something worth hearing: no code blocks, no link addresses, no asterisks.
// - `DictationTiming`, `DictationMeter` and `DictationClock` hold the numbers: when a pause sends, when listening gives up,
//   how the level meter moves and how the elapsed time reads.

/// <summary>The words heard so far in one dictation, across every phrase (and recognition session) it took.</summary>
public sealed class DictationTranscript
{
    /// <summary>One phrase's text: <paramref name="Frozen"/> is text the phrase reported and then started over from.</summary>
    public sealed record Segment(int Generation, IReadOnlyList<string> Frozen, string Current, bool IsFinal);

    private readonly List<Segment> _segments = [];

    /// <summary>Every phrase heard, in order of its number.</summary>
    public IReadOnlyList<Segment> Segments => _segments;

    /// <summary>A result for the phrase numbered <paramref name="generation"/>: the whole of its text so far.</summary>
    public void Apply(string text, int generation, bool isFinal)
    {
        text = (text ?? "").Trim();
        var index = _segments.FindIndex(s => s.Generation == generation);
        if (index >= 0)
        {
            var segment = _segments[index];
            // A finished phrase's text is settled; a stray late result doesn't undo it.
            if (segment.IsFinal) return;
            var frozen = segment.Frozen;
            if (StartsOver(segment.Current, text)) frozen = [.. frozen, segment.Current];
            _segments[index] = segment with { Frozen = frozen, Current = text, IsFinal = isFinal };
            return;
        }
        var at = _segments.FindIndex(s => s.Generation > generation);
        var added = new Segment(generation, [], text, isFinal);
        if (at < 0) _segments.Add(added);
        else _segments.Insert(at, added);
    }

    /// <summary>Everything heard, in order, one space between the pieces.</summary>
    public string Text => string.Join(" ", _segments
        .SelectMany(s => s.Frozen.Append(s.Current))
        .Select(s => s.Trim())
        .Where(s => s.Length > 0));

    public bool IsEmpty => Text.Length == 0;

    private static readonly Regex WordBreaks = new(@"[\s\p{P}]+", RegexOptions.CultureInvariant);

    /// <summary>Whether a phrase's new text starts again rather than revising what it had: much shorter, and sharing few of
    /// the old text's leading words. A revision ("I want to" → "I wanted") keeps most of its length, or rewrites only the tail
    /// and so keeps most of the words in front; a fresh start after a pause ("I want to build an app that…" → "I also") may
    /// happen to share a first word like "I" or "The", but not half the sentence.</summary>
    public static bool StartsOver(string previous, string next)
    {
        previous = (previous ?? "").Trim();
        next = (next ?? "").Trim();
        if (previous.Length == 0 || next.Length == 0) return false;
        // Characters as a reader counts them (Swift's count), not UTF-16 units.
        if (new StringInfo(next).LengthInTextElements * 2 >= new StringInfo(previous).LengthInTextElements) return false;
        var old = Words(previous);
        var fresh = Words(next);
        var shared = 0;
        while (shared < old.Count && shared < fresh.Count && old[shared] == fresh[shared]) shared++;
        return shared < Math.Max(1, old.Count / 2);
    }

    private static List<string> Words(string text) =>
        WordBreaks.Split(text).Where(w => w.Length > 0).Select(w => w.ToLowerInvariant()).ToList();
}

/// <summary>Where dictated words meet what was typed.</summary>
public static class DictationInsertion
{
    private const string NoSpaceBefore = ".,;:!?)]}’'\"";
    private const string Openers = "([{\"‘“/";

    /// <summary><paramref name="text"/> as it goes in after <paramref name="preceding"/> (the character before the caret, null
    /// at the start): a space first unless the caret already follows a space or a line break, or the words begin with
    /// punctuation.</summary>
    public static string Spaced(string text, char? preceding)
    {
        if (string.IsNullOrEmpty(text) || preceding is not { } before || char.IsWhiteSpace(before)) return text ?? "";
        if (NoSpaceBefore.Contains(text[0])) return text;
        if (Openers.Contains(before)) return text;
        return " " + text;
    }

    /// <summary>Whether a space goes after <paramref name="text"/> when it goes in right before a word
    /// (<paramref name="following"/> is the character after the caret), so dictating in front of "and report" doesn't give
    /// "quicklyand report".</summary>
    public static bool NeedsSpaceAfter(string text, char? following) =>
        text.Length > 0 && following is { } after && char.IsLetterOrDigit(after)
        && !char.IsWhiteSpace(text[^1]) && !Openers.Contains(text[^1]);

    /// <summary>How much of <paramref name="transcript"/> is new after <paramref name="consumed"/> was already written in.
    /// When the transcript carries on from what was written, the rest. Otherwise the two are compared word by word, ignoring
    /// case and punctuation, because Windows' guesses are lowercase and bare ("fix the parser") while the phrase's final
    /// result is capitalised and punctuated ("Fix the parser."): what follows the last word they share is new, starting with
    /// that word's own punctuation when it changed ("one two." → "one two, three" gives ", three"). Where the recognizer
    /// revised a word already written, the rest starts with that word, whole ("two" → "too" gives "too three", not
    /// "oo three").</summary>
    public static string Remainder(string transcript, string consumed)
    {
        transcript ??= "";
        if (string.IsNullOrEmpty(consumed)) return transcript;
        if (transcript.StartsWith(consumed, StringComparison.Ordinal)) return TrimSpaces(transcript[consumed.Length..]);
        var heard = Words(transcript);
        var written = Words(consumed);
        var shared = 0;
        while (shared < heard.Count && shared < written.Count && heard[shared].Key == written[shared].Key) shared++;
        int from;
        if (shared < written.Count)
        {
            from = shared < heard.Count ? heard[shared].Start : transcript.Length;
        }
        else if (shared == 0)
        {
            from = 0;
        }
        else
        {
            var last = heard[shared - 1];
            var wrote = written[shared - 1];
            // The last shared word's punctuation was revised: it goes in too, from the end of the word's letters.
            from = transcript[last.LettersEnd..last.End] == consumed[wrote.LettersEnd..wrote.End] ? last.End : last.LettersEnd;
        }
        return TrimSpaces(transcript[from..]);
    }

    /// <summary>The words of <paramref name="text"/> (runs between spaces): where each is, where its letters end, and what it
    /// says with case and punctuation left out. A run that is only punctuation ("—") isn't a word.</summary>
    private static List<(int Start, int End, int LettersEnd, string Key)> Words(string text)
    {
        var words = new List<(int, int, int, string)>();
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
            var key = new StringBuilder();
            var lettersEnd = start;
            for (var j = start; j < i; j++)
            {
                if (!InWord(text[j])) continue;
                if (char.IsLetterOrDigit(text[j])) key.Append(char.ToLowerInvariant(text[j]));
                lettersEnd = j + 1;
            }
            if (key.Length > 0) words.Add((start, i, lettersEnd, key.ToString()));
        }
        return words;
    }

    private static bool InWord(char c) => char.IsLetter(c) || char.IsNumber(c) || c is '\'' or '’';

    /// <summary>Spaces and tabs off both ends (Swift's <c>.whitespaces</c>: not line breaks).</summary>
    internal static string TrimSpaces(string text)
    {
        var start = 0;
        var end = text.Length;
        while (start < end && IsSpace(text[start])) start++;
        while (end > start && IsSpace(text[end - 1])) end--;
        return text[start..end];

        static bool IsSpace(char c) => c == '\t' || char.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator;
    }
}

/// <summary>One change to a text box: replace <see cref="Length"/> characters at <see cref="Start"/> with
/// <see cref="Replacement"/>, then put the caret at <see cref="Caret"/>.</summary>
public sealed record DictationEdit(int Start, int Length, string Replacement, int Caret);

/// <summary>Types a dictation into a text box at the caret, replacing its own words as they are revised. If the person edits
/// the box meanwhile (anywhere, even before the first words came), what was typed stays and the rest goes in at the new
/// caret. The box's text is passed in each time; this works out the edit and remembers what it put where.</summary>
public sealed class DictationTyping
{
    /// <summary>Where the dictated words start.</summary>
    private int _anchor;
    /// <summary>The text this last put at the anchor (at first: the selection it replaces).</summary>
    private string _placed;
    /// <summary>Transcript text already written in at an earlier anchor.</summary>
    private string _consumed = "";
    private string _lastTranscript = "";
    /// <summary>The box's text as this last left it (or found it). Any other text means it was edited underneath.</summary>
    private string _expected;
    /// <summary>Where the selection the dictation replaces started, and how long it was.</summary>
    private readonly int _start, _selected;
    /// <summary>Where the caret goes after the words (before a space added to keep them off the next word).</summary>
    private int _wordsEnd;
    private bool _moved;

    /// <param name="text">The box's text when listening starts.</param>
    /// <param name="selectionStart">The caret, or the start of the selection the words replace.</param>
    /// <param name="selectionLength">The selection's length (it is replaced by the words).</param>
    public DictationTyping(string text, int selectionStart, int selectionLength = 0)
    {
        text ??= "";
        Original = text;
        _anchor = _start = _wordsEnd = Math.Clamp(selectionStart, 0, text.Length);
        _selected = Math.Clamp(selectionLength, 0, text.Length - _anchor);
        _placed = text.Substring(_anchor, _selected);
        _expected = text;
    }

    /// <summary>The box's text when listening started.</summary>
    public string Original { get; }

    /// <summary>Whether the words went in at more than one place (the box was edited underneath).</summary>
    public bool Moved => _moved;

    /// <summary>The edit that makes the box show <paramref name="transcript"/> (everything heard so far), given the box's text
    /// and caret now; null when the box already shows it.</summary>
    public DictationEdit? Show(string text, int caret, string transcript)
    {
        text ??= "";
        transcript ??= "";
        if (!string.Equals(text, _expected, StringComparison.Ordinal))
        {
            // Edited underneath (or the chat switched): keep what's there, carry on at the caret.
            _consumed = _lastTranscript;
            _anchor = _wordsEnd = Math.Clamp(caret, 0, text.Length);
            _placed = "";
            _moved = true;
            _expected = text;
        }
        _lastTranscript = transcript;
        var words = DictationInsertion.Remainder(transcript, _consumed);
        var insert = DictationInsertion.Spaced(words, Preceding(text, _anchor));
        var wordsEnd = _anchor + insert.Length;
        var after = _anchor + _placed.Length;
        if (DictationInsertion.NeedsSpaceAfter(insert, after < text.Length ? text[after] : null)) insert += " ";
        if (insert == _placed) return null;
        _expected = string.Concat(text.AsSpan(0, _anchor), insert, text.AsSpan(after));
        _placed = insert;
        _wordsEnd = wordsEnd;
        return new DictationEdit(_anchor, after - _anchor, insert, wordsEnd);
    }

    /// <summary>The character before <paramref name="index"/>; for a surrogate pair, its first half (neither half is a space
    /// or one of the punctuation marks that decide the spacing, so the pair spaces as the character it is).</summary>
    private static char? Preceding(string text, int index)
    {
        if (index <= 0) return null;
        var at = index - 1;
        if (char.IsLowSurrogate(text[at]) && at > 0 && char.IsHighSurrogate(text[at - 1])) at--;
        return text[at];
    }

    /// <summary>Whether the box holds just what this last left in it (nothing typed or replaced since).</summary>
    public bool IsCurrent(string text) => string.Equals(text, _expected, StringComparison.Ordinal);

    /// <summary>The whole dictation as one edit of <see cref="Original"/> — the selection it started on replaced with the
    /// words there now — so it can be undone in one step. Null once the box was edited underneath (the words then went in at
    /// more than one place).</summary>
    public DictationEdit? Whole => _moved ? null : new DictationEdit(_start, _selected, _placed, _wordsEnd);
}

/// <summary>A spoken instruction at the end of a dictation.</summary>
public static class VoiceCommand
{
    /// <summary>Endings that send whatever comes before them. Bare "send" counts only after a sentence ends (or alone), so a
    /// prompt that merely ends with the word ("an email to send") isn't mistaken for one.</summary>
    internal static readonly string[] SendPhrases =
    [
        "send it now", "send it", "send that", "send the message", "send message", "send now",
        "please send", "okay send", "ok send", "and send",
    ];

    /// <summary>Words that, just before "send it", make it part of the sentence rather than a command to Vision: "but don't
    /// send it", "then I will send it", "remember to send it". (Windows' own: Vision for macOS sends on these too.)</summary>
    private static readonly HashSet<string> InASentence = new(StringComparer.Ordinal)
    {
        "don't", "dont", "not", "never", "won't", "wont", "can't", "cant", "cannot", "shouldn't", "shouldnt", "didn't",
        "didnt", "doesn't", "doesnt", "wouldn't", "wouldnt", "will", "would", "should", "could", "can", "might", "must",
        "may", "shall", "to", "i", "we", "you", "they", "he", "she", "i'll", "we'll", "you'll", "they'll", "he'll",
        "she'll", "who",
    };

    private const string TrailingMarks = ".,!?;:…";

    /// <summary>When <paramref name="text"/> ends with a send command: the text before it, trimmed (possibly empty). Null
    /// otherwise.</summary>
    public static string? StrippingSend(string text)
    {
        var body = Trim(text ?? "", c => char.IsWhiteSpace(c) || TrailingMarks.Contains(c));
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
        var earlier = DictationInsertion.TrimSpaces(lower[..at]);
        if (earlier.Length == 0 || !".!?,;:".Contains(earlier[^1])) return null;
        return Before(body, at);
    }

    /// <summary>What comes before <paramref name="index"/>, without the spaces, line breaks and ,;: around it. (The body and its
    /// lowercase copy line up character for character for the phrases matched here.)</summary>
    private static string Before(string body, int index) => Trim(body[..index], c => char.IsWhiteSpace(c) || c is ',' or ';' or ':');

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

    private static string Trim(string text, Func<char, bool> drop)
    {
        var start = 0;
        var end = text.Length;
        while (start < end && drop(text[start])) start++;
        while (end > start && drop(text[end - 1])) end--;
        return text[start..end];
    }
}

/// <summary>A markdown reply turned into text worth reading aloud.</summary>
public static class SpeechText
{
    /// <summary>What a code block becomes when spoken.</summary>
    public const string CodeBlockNote = "(code block)";

    public static string Plain(string markdown)
    {
        var lines = new List<string>();
        var inFence = false;
        foreach (var raw in (markdown ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = DictationInsertion.TrimSpaces(raw);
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

    private static readonly Regex ListMarker = Pattern(@"^([-*+]|\d{1,3}[.)])\s+");
    private static readonly Regex TaskBox = Pattern(@"^\[[ xX]\]\s+");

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
            line = DictationInsertion.TrimSpaces(line.TrimStart('#'));
            endsSentence = true;
        }
        // Quotes, then list markers and task boxes.
        while (line.StartsWith('>')) line = DictationInsertion.TrimSpaces(line[1..]);
        line = ListMarker.Replace(line, "");
        line = TaskBox.Replace(line, "");
        // Table rows: the cells, read as a list.
        if (line.StartsWith('|'))
        {
            line = string.Join(", ", line.Split('|').Select(DictationInsertion.TrimSpaces).Where(c => c.Length > 0));
            endsSentence = true;
        }
        line = Inline(line);
        if (endsSentence && line.Length > 0 && !".!?:;".Contains(line[^1])) line += ".";
        return line;
    }

    private static readonly (Regex Pattern, string Template)[] InlineRules =
    [
        (Pattern(@"!\[([^\]]*)\]\([^)]*\)"), "$1"),
        (Pattern(@"\[([^\]]+)\]\([^)]*\)"), "$1"),
        (Pattern(@"<(https?://[^>]+)>"), "link"),
        (Pattern(@"https?://[^\s)]*[^\s).,;:!?]"), "link"),
        (Pattern(@"`([^`]*)`"), "$1"),
        (Pattern(@"</?[A-Za-z][^>]*>"), ""),
        (Pattern(@"(\*\*|__)(.+?)\1"), "$2"),
        (Pattern(@"~~(.+?)~~"), "$1"),
        (Pattern(@"(?<![\w*])\*(?!\s)(.+?)(?<!\s)\*(?![\w*])"), "$1"),
        (Pattern(@"(?<![\w_])_(?!\s)(.+?)(?<!\s)_(?![\w_])"), "$1"),
        (Pattern(@"[ \t]{2,}"), " "),
    ];

    /// <summary>Inline markdown: images and links by their words, code by its text, emphasis and HTML tags dropped, bare
    /// addresses as "link".</summary>
    internal static string Inline(string text)
    {
        var s = text;
        foreach (var (pattern, template) in InlineRules) s = pattern.Replace(s, template);
        return DictationInsertion.TrimSpaces(s);
    }

    private static Regex Pattern(string pattern) => new(pattern, RegexOptions.CultureInvariant);
}

/// <summary>What the controller does at a tick of the listening clock.</summary>
public enum DictationStep { None, Send, Stop }

/// <summary>Voice input's numbers (Vision for macOS's): the listening clock's tick, how long a pause after "send it" waits,
/// when listening gives up on its own, how long the last words may take to arrive, and the failure cap.</summary>
public static class DictationTiming
{
    /// <summary>How often the controller looks at the pauses while listening.</summary>
    public const double TickSeconds = 0.25;
    /// <summary>The pause after a spoken "send it" before it sends.</summary>
    public const double VoiceSendQuietSeconds = 0.9;
    /// <summary>Nothing heard for this long: listening stops, so the microphone doesn't stay open by accident.</summary>
    public const double IdleStopSeconds = 120;
    /// <summary>How long a stop waits for the last words.</summary>
    public const double FinishWaitSeconds = 1.2;
    /// <summary>Failures counted within this window...</summary>
    public const double FailureWindowSeconds = 10;
    /// <summary>...stop listening when there are this many.</summary>
    public const int FailureLimit = 4;
    /// <summary>A microphone change this soon after starting (or after the last restart) is part of that start.</summary>
    public const double RestartDebounceSeconds = 1;
    /// <summary>A turn stopped this recently isn't read aloud when it ends.</summary>
    public const double HushSeconds = 30;
    /// <summary>The default pause for "Send when I stop talking".</summary>
    public const double DefaultSilenceSeconds = 2;

    /// <summary>The "Send when I stop talking" pause as used: a set value within 0.8–6 seconds, otherwise two.</summary>
    public static double Silence(double raw) => raw > 0 ? Math.Clamp(raw, 0.8, 6) : DefaultSilenceSeconds;

    /// <summary>What a tick does after <paramref name="quietSeconds"/> without new words. "Send it" at the end followed by a
    /// short pause sends; so does a pause with "Send when I stop talking" on; two minutes of nothing stops. Only a target that
    /// can send (the prompt) sends.</summary>
    public static DictationStep Next(double quietSeconds, bool canSubmit, bool voiceSend, bool sendOnSilence, double silenceSeconds,
                                     string transcript)
    {
        if (canSubmit && voiceSend && quietSeconds > VoiceSendQuietSeconds && VoiceCommand.StrippingSend(transcript) is not null)
            return DictationStep.Send;
        if (canSubmit && sendOnSilence && !string.IsNullOrEmpty(transcript) && quietSeconds > Silence(silenceSeconds))
            return DictationStep.Send;
        if (quietSeconds > IdleStopSeconds) return DictationStep.Stop;
        return DictationStep.None;
    }
}

/// <summary>Failures of the recognizer close together: <see cref="DictationTiming.FailureLimit"/> within
/// <see cref="DictationTiming.FailureWindowSeconds"/> stop listening with the reason instead of starting again for ever.</summary>
public sealed class DictationFailures(int limit = DictationTiming.FailureLimit, double windowSeconds = DictationTiming.FailureWindowSeconds)
{
    private readonly List<DateTimeOffset> _recent = [];

    /// <summary>One more failure at <paramref name="now"/>; true when that makes too many.</summary>
    public bool Add(DateTimeOffset now)
    {
        _recent.RemoveAll(at => (now - at).TotalSeconds >= windowSeconds);
        _recent.Add(now);
        return _recent.Count >= limit;
    }

    public void Reset() => _recent.Clear();
}

/// <summary>The listening bar's level meter.</summary>
public static class DictationMeter
{
    /// <summary>The five bars' shape: the middle ones reach highest, so a voice looks like a voice.</summary>
    public static readonly IReadOnlyList<double> Shape = [0.55, 0.8, 1.0, 0.8, 0.55];

    /// <summary>A microphone's amplitude (0–1) as the meter's level (0–1): decibels from −50 to −5 across the scale.</summary>
    public static double Level(double linear) => Math.Clamp((20 * Math.Log10(Math.Max(linear, 0.00001)) + 50) / 45, 0, 1);

    /// <summary>Rise at once, fall gently, so the meter reads as a voice rather than flicker.</summary>
    public static double Smooth(double previous, double target) => target > previous ? target : previous * 0.75 + target * 0.25;

    /// <summary>The height of bar <paramref name="index"/> (0–4) at <paramref name="level"/>: 3 to 14.</summary>
    public static double BarHeight(double level, int index) => 3 + 11 * Math.Min(1, level * Shape[Math.Clamp(index, 0, Shape.Count - 1)] * 1.25);
}

/// <summary>The listening bar's clock.</summary>
public static class DictationClock
{
    /// <summary>"0:00", "1:05".</summary>
    public static string Elapsed(double seconds)
    {
        var total = Math.Max(0, (int)seconds);
        return $"{total / 60}:{total % 60:00}";
    }
}
