using System.Text;

namespace Vision.Core;

/// <summary>One word of a command line: its text with quotes and escapes taken off, or an operator (a redirection such as
/// "&gt;", "2&gt;", "&gt;&gt;", "&amp;&gt;", "&lt;&lt;"; in PowerShell also "," between the items of a list and "&amp;", the
/// call operator).</summary>
internal readonly record struct ShellWord(string Text, bool IsOperator);

/// <summary>
/// Just enough shell parsing to read a command line's words, the way its own shell would: quotes and escapes, the operators
/// that separate commands (&amp;&amp;, ||, ;, |, line breaks) or redirect them (&gt;, &gt;&gt;, 2&gt;, &lt;), comments, and
/// here-document / here-string bodies, which are data, not commands.
///
/// Bash is a port of Vision for macOS's ShellWords (a backslash escapes, '#' at the start of a word comments, heredoc
/// bodies are skipped). PowerShell and cmd are this app's own: Windows paths are full of backslashes, which those shells
/// never treat as escapes — PowerShell escapes with a backtick, doubles a quote inside a string, keeps @'…'@ here-strings
/// and &lt;# … #&gt; comments, and runs blocks in { } and ( ); cmd escapes with a caret, quotes only with ", and comments
/// with rem and ::.
/// </summary>
internal static class ShellWords
{
    /// <summary>The command line split into simple commands, each a list of words (redirections kept as operator words).</summary>
    public static List<List<ShellWord>> Segments(string line, ShellKind kind) => new Lexer(line, kind).Run();

    private sealed class Lexer(string line, ShellKind kind)
    {
        private readonly List<List<ShellWord>> _segments = [];
        private List<ShellWord> _words = [];
        private readonly StringBuilder _current = new();
        private bool _inWord;
        private int _i;
        private readonly List<(string Delimiter, bool StripTabs)> _heredocs = [];

        private char? Peek(int ahead = 0) => _i + ahead < line.Length ? line[_i + ahead] : null;

        private char? Pop() => _i < line.Length ? line[_i++] : null;

        private void EndWord()
        {
            if (_inWord) _words.Add(new ShellWord(_current.ToString(), false));
            _current.Clear();
            _inWord = false;
        }

        private void EndSegment()
        {
            EndWord();
            if (_words.Count > 0) _segments.Add(_words);
            _words = [];
        }

        private void Operator(string text)
        {
            EndWord();
            _words.Add(new ShellWord(text, true));
        }

        private void SkipToEndOfLine()
        {
            while (Peek() is { } next && next != '\n') _i++;
        }

        public List<List<ShellWord>> Run()
        {
            while (Pop() is { } c)
            {
                switch (kind)
                {
                    case ShellKind.PowerShell: PowerShell(c); break;
                    case ShellKind.Cmd: Cmd(c); break;
                    default: Bash(c); break;
                }
            }
            EndSegment();
            return _segments;
        }

        // MARK: bash (Vision for macOS's reading)

        private void Bash(char c)
        {
            switch (c)
            {
                case '#' when !_inWord:
                    // A comment runs to the end of the line.
                    SkipToEndOfLine();
                    break;
                case '<' when Peek() == '<':
                    _i++;
                    EndWord();
                    if (Peek() == '<')
                    {
                        // `<<< word`: a here-string, read like an input redirection.
                        _i++;
                        _words.Add(new ShellWord("<", true));
                        break;
                    }
                    var stripTabs = Peek() == '-';
                    if (stripTabs) _i++;
                    while (Peek() is ' ' or '\t') _i++;
                    // The delimiter word, quotes removed (quoting it only turns off expansion in the body).
                    var delimiter = new StringBuilder();
                    while (Peek() is { } next && !" \t\r\n;&|<>".Contains(next))
                    {
                        _i++;
                        if (next is '\'' or '"')
                        {
                            while (Pop() is { } quoted && quoted != next) delimiter.Append(quoted);
                        }
                        else if (next == '\\' && Pop() is { } escaped) delimiter.Append(escaped);
                        else delimiter.Append(next);
                    }
                    if (delimiter.Length > 0) _heredocs.Add((delimiter.ToString(), stripTabs));
                    _words.Add(new ShellWord("<<", true));
                    break;
                case '\n' when _heredocs.Count > 0:
                    EndSegment();
                    SkipHeredocBodies();
                    break;
                case '\'':
                    _inWord = true;
                    while (Pop() is { } next && next != '\'') _current.Append(next);
                    break;
                case '"':
                    _inWord = true;
                    while (Pop() is { } next && next != '"')
                    {
                        if (next == '\\' && Pop() is { } escaped) _current.Append(escaped);
                        else _current.Append(next);
                    }
                    break;
                case '\\':
                    _inWord = true;
                    if (Pop() is { } escapedChar)
                    {
                        // Before a line break (LF, or CR LF) it joins the two lines.
                        if (escapedChar == '\r' && Peek() == '\n') _i++;
                        else if (escapedChar is not ('\n' or '\r')) _current.Append(escapedChar);
                    }
                    break;
                case ' ' or '\t' or '\r':
                    EndWord();
                    break;
                case '\n' or ';':
                    EndSegment();
                    break;
                case '&':
                    if (Peek() == '&')
                    {
                        _i++;
                        EndSegment();
                    }
                    else if (Peek() == '>')
                    {
                        _i++;
                        Operator("&>");
                    }
                    else EndSegment(); // a background job
                    break;
                case '|':
                    if (Peek() == '|') _i++;
                    EndSegment();
                    break;
                case '>' or '<':
                    Redirect(c, digitsOnly: true);
                    break;
                default:
                    _inWord = true;
                    _current.Append(c);
                    break;
            }
        }

        /// <summary>Here-documents opened on the line just ended (`cat > f &lt;&lt;'EOF'`): their bodies start here and are
        /// data, not commands — a body line reading "rm old notes" or "cd there" must not count.</summary>
        private void SkipHeredocBodies()
        {
            foreach (var (delimiter, stripTabs) in _heredocs)
            {
                while (_i < line.Length)
                {
                    var text = new StringBuilder();
                    while (Pop() is { } next && next != '\n') text.Append(next);
                    var read = text.ToString().TrimEnd('\r');
                    if ((stripTabs ? read.TrimStart('\t') : read) == delimiter) break;
                }
            }
            _heredocs.Clear();
        }

        /// <summary>A redirection: a descriptor right before it belongs to the operator ("2&gt;"; in PowerShell also "*&gt;"),
        /// "&gt;&gt;" appends, and "&gt;&amp;2" goes into a descriptor, not a file.</summary>
        private void Redirect(char c, bool digitsOnly)
        {
            var op = c.ToString();
            var text = _current.ToString();
            if (c == '>' && _inWord && text.Length > 0 && (text.All(char.IsAsciiDigit) || (!digitsOnly && text == "*")))
            {
                op = text + op;
                _current.Clear();
                _inWord = false;
            }
            else EndWord();
            if (Peek() == '>')
            {
                _i++;
                op += ">";
            }
            if (Peek() == '&')
            {
                _i++;
                op += "&";
                while (Peek() is { } d && (char.IsAsciiDigit(d) || d == '-'))
                {
                    _i++;
                    op += d;
                }
            }
            _words.Add(new ShellWord(op, true));
        }

        // MARK: PowerShell

        private void PowerShell(char c)
        {
            switch (c)
            {
                case '#' when !_inWord:
                    SkipToEndOfLine();
                    break;
                case '<' when Peek() == '#':
                    // <# a block comment #>
                    var close = line.IndexOf("#>", _i + 1, StringComparison.Ordinal);
                    _i = close < 0 ? line.Length : close + 2;
                    break;
                case '@' when !_inWord && Peek() is '\'' or '"' && HereStringBody() is { } end:
                    // @' … '@ and @" … "@: the body is a value, never commands.
                    EndWord();
                    _words.Add(new ShellWord("@here-string", false));
                    _i = end;
                    break;
                case '\'':
                    _inWord = true;
                    while (Pop() is { } next)
                    {
                        if (next == '\'')
                        {
                            if (Peek() != '\'') break;
                            _i++; // '' is one quote
                        }
                        _current.Append(next);
                    }
                    break;
                case '"':
                    _inWord = true;
                    while (Pop() is { } next)
                    {
                        if (next == '"')
                        {
                            if (Peek() != '"') break;
                            _i++;
                        }
                        else if (next == '`' && Pop() is { } escaped)
                        {
                            _current.Append(escaped);
                            continue;
                        }
                        _current.Append(next);
                    }
                    break;
                case '`':
                    // The escape; before a line break it joins the two lines.
                    if (Peek() == '\r' && Peek(1) == '\n') _i += 2;
                    else if (Peek() == '\n') _i++;
                    else if (Pop() is { } escapedChar)
                    {
                        _inWord = true;
                        _current.Append(escapedChar);
                    }
                    break;
                case '$' or '@' when Peek() is '(' or '{':
                    // $(…), ${…}, @(…), @{…}: part of the word, brackets and all.
                    _inWord = true;
                    _current.Append(c);
                    var depth = 0;
                    while (Pop() is { } next)
                    {
                        _current.Append(next);
                        if (next is '(' or '{') depth++;
                        else if (next is ')' or '}' && --depth == 0) break;
                    }
                    break;
                case ' ' or '\t' or '\r':
                    EndWord();
                    break;
                case '\n' or ';' or '{' or '}' or '(' or ')':
                    // A script block or a parenthesised pipeline holds commands of its own.
                    EndSegment();
                    break;
                case '&':
                    if (Peek() == '&')
                    {
                        _i++;
                        EndSegment();
                    }
                    else if (RestOfLineIsBlank()) EndSegment(); // a background job
                    else Operator("&"); // the call operator
                    break;
                case '|':
                    if (Peek() == '|') _i++;
                    EndSegment();
                    break;
                case ',':
                    Operator(",");
                    break;
                case '>' or '<':
                    Redirect(c, digitsOnly: false);
                    break;
                default:
                    _inWord = true;
                    _current.Append(c);
                    break;
            }
        }

        /// <summary>Where a here-string opening at the current '@' ends (just past its closing quote and '@'), or null when the
        /// quote isn't followed by a line break (then it is no here-string).</summary>
        private int? HereStringBody()
        {
            var quote = line[_i];
            var j = _i + 1;
            while (j < line.Length && line[j] is ' ' or '\t' or '\r') j++;
            if (j >= line.Length || line[j] != '\n') return null;
            var end = line.IndexOf("\n" + quote + "@", j, StringComparison.Ordinal);
            return end < 0 ? line.Length : end + 3;
        }

        private bool RestOfLineIsBlank()
        {
            for (var j = _i; j < line.Length && line[j] != '\n'; j++)
            {
                if (line[j] is not (' ' or '\t' or '\r')) return false;
            }
            return true;
        }

        // MARK: cmd

        private void Cmd(char c)
        {
            if (!_inWord && _words.Count == 0 && c is not (' ' or '\t' or '\r' or '\n') && StartsComment(c))
            {
                SkipToEndOfLine();
                return;
            }
            switch (c)
            {
                case '^':
                    // The escape; before a line break it joins the two lines.
                    if (Peek() == '\r' && Peek(1) == '\n') _i += 2;
                    else if (Peek() == '\n') _i++;
                    else if (Pop() is { } escaped)
                    {
                        _inWord = true;
                        _current.Append(escaped);
                    }
                    break;
                case '"':
                    _inWord = true;
                    while (Pop() is { } next && next != '"') _current.Append(next);
                    break;
                case ' ' or '\t' or '\r' or ',' or ';':
                    EndWord();
                    break;
                case '\n' or '(' or ')':
                    EndSegment();
                    break;
                case '&':
                    if (Peek() == '&') _i++;
                    EndSegment();
                    break;
                case '|':
                    if (Peek() == '|') _i++;
                    EndSegment();
                    break;
                case '>' or '<':
                    Redirect(c, digitsOnly: true);
                    break;
                default:
                    _inWord = true;
                    _current.Append(c);
                    break;
            }
        }

        /// <summary>`rem …` and `:: …` (also after an @) comment out the rest of the line.</summary>
        private bool StartsComment(char c)
        {
            var at = _i - 1;
            if (c == '@') at++;
            if (at + 1 < line.Length && line[at] == ':' && line[at + 1] == ':') return true;
            if (at + 3 > line.Length || !line.AsSpan(at, 3).Equals("rem", StringComparison.OrdinalIgnoreCase)) return false;
            return at + 3 == line.Length || line[at + 3] is ' ' or '\t' or '\r' or '\n' or '.' or ':';
        }
    }
}
