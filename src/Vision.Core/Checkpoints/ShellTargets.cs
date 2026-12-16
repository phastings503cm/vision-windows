using System.Text;

namespace Vision.Core;

// MARK: - The files a shell command names
//
// Vision for macOS reads a shell command for the common ways it changes files (FileEdits.swift: rm, git rm, mv, cp, touch,
// tee, sed -i, perl -pi and > / >> redirections). Windows finds a command's changes to tracked files through git (see
// TurnRecorder.BeforeShell), which sees nothing in a folder that isn't a repository. So the files a command evidently names are
// kept too, just before it runs — exactly, since it hasn't touched them yet — in any folder: the Mac's words, plus PowerShell's
// and cmd's for the same things (Remove-Item, del, Move-Item, move, ren, Copy-Item, copy, New-Item, Set-Content, Add-Content,
// Out-File, Tee-Object). A path with a wildcard or a variable is skipped (what it names isn't known without running the shell),
// and so are nul, $null and /dev/null. What a script the command runs does isn't seen.

public static class ShellTargets
{
    /// <summary>The full paths of the files <paramref name="command"/> evidently writes, moves or deletes, read the way
    /// <paramref name="kind"/> reads it; relative paths are resolved against <paramref name="folder"/> (and any cd in the line).</summary>
    public static IReadOnlyList<string> Of(string command, ShellKind kind, string? folder)
    {
        var found = new List<string>();
        if (string.IsNullOrWhiteSpace(command) || command.Length > 20_000) return found;
        var here = folder;
        void Add(string raw)
        {
            if (Plain(raw) && Resolve(raw, here, kind) is { } path && !found.Contains(path, TurnRecorder.PathComparer)) found.Add(path);
        }
        // A copy or move into an existing folder writes the file of the same name in it.
        void AddInto(string source, string destination)
        {
            if (Plain(destination) && Resolve(destination, here, kind) is { } dir && Directory.Exists(dir))
            {
                var name = Path.GetFileName(source.TrimEnd('/', '\\'));
                if (name.Length > 0) Add(Path.Combine(dir, name));
            }
            else Add(destination);
        }
        foreach (var segment in Segments(command, kind))
        {
            var words = new List<Word>(segment);
            // Redirections first: `cmd > file`, `cmd >> file`, `&> file`, `*> file` (not `2> log`, not into a descriptor).
            for (var i = 0; i < words.Count;)
            {
                var word = words[i];
                if (word.IsOperator && word.Text is ">" or ">>" or "1>" or "1>>" or "&>" or "&>>" or "*>" or "*>>" && i + 1 < words.Count && !words[i + 1].IsOperator)
                {
                    Add(words[i + 1].Text);
                    words.RemoveRange(i, 2);
                    continue;
                }
                if (word.IsOperator && (word.Text.EndsWith('>') || word.Text == "<"))
                {
                    // `2> log` writes a log, not the command's output file; `< in` only reads.
                    words.RemoveRange(i, Math.Min(2, words.Count - i));
                    continue;
                }
                i++;
            }
            var args = words.Where(w => !w.IsOperator).Select(w => w.Text).ToList();
            // `sudo`, `env X=1`, `command` in front don't change what runs.
            while (args.Count > 0 && (Prefixes.Contains(args[0]) || (args[0].Contains('=') && !args[0].StartsWith('-'))))
                args.RemoveAt(0);
            if (args.Count == 0) continue;
            var program = Program(args[0]);
            var rest = args.Skip(1).ToList();
            var flags = rest.Where(a => IsFlag(a, kind)).ToList();
            var operands = Operands(rest, kind);
            switch (program)
            {
                case "cd" or "chdir" or "pushd" or "set-location" or "sl":
                    if (operands.FirstOrDefault() is { } target && Plain(target) && Resolve(target, here, kind) is { } moved) here = moved;
                    break;
                case "rm" or "unlink" or "del" or "erase" or "remove-item" or "ri":
                    operands.ForEach(Add);
                    break;
                case "git":
                {
                    var paths = rest.Skip(1).Where(a => !a.StartsWith('-')).ToList();
                    if (rest.FirstOrDefault() == "rm") paths.ForEach(Add);
                    if (rest.FirstOrDefault() == "mv" && paths.Count == 2)
                    {
                        Add(paths[0]);
                        AddInto(paths[0], paths[1]);
                    }
                    break;
                }
                case "mv" or "move" or "move-item" or "mi":
                    if (operands.Count == 2)
                    {
                        Add(operands[0]);
                        AddInto(operands[0], operands[1]);
                    }
                    break;
                case "ren" or "rename" or "rename-item" or "rni":
                    // The new name is in the old one's folder.
                    if (operands.Count == 2 && Plain(operands[0]) && Plain(operands[1]))
                    {
                        Add(operands[0]);
                        var parent = Path.GetDirectoryName(operands[0].Replace('\\', '/').TrimEnd('/')) ?? "";
                        Add(parent.Length > 0 && !operands[1].Contains('/') && !operands[1].Contains('\\') ? parent + "/" + operands[1] : operands[1]);
                    }
                    break;
                case "cp" or "copy" or "copy-item" or "cpi":
                    // A folder copied whole (`-r`, `-R`, `-a`, `-Recurse`) names no single file.
                    if (operands.Count == 2 && !Recursive(flags, kind)) AddInto(operands[0], operands[1]);
                    break;
                case "touch" or "new-item" or "ni":
                    operands.ForEach(Add);
                    break;
                case "tee" or "tee-object":
                    operands.ForEach(Add);
                    break;
                case "set-content" or "sc" or "add-content" or "ac" or "out-file" or "clear-content" or "clc":
                    if (operands.FirstOrDefault() is { } written) Add(written);
                    break;
                case "sed":
                    // In place only: `sed -i 's/a/b/' file`, `sed -i.bak …`, `sed --in-place …`.
                    if (flags.Any(f => f.StartsWith("-i", StringComparison.Ordinal) || f.StartsWith("--in-place", StringComparison.Ordinal)) && operands.Count >= 2)
                        Add(operands[^1]);
                    break;
                case "perl":
                    // `perl -pi -e '…' file`: the script follows -e, the file comes last.
                    if (flags.Any(f => !f.StartsWith("--", StringComparison.Ordinal) && f.Contains('i')) && operands.Count >= 2) Add(operands[^1]);
                    break;
            }
        }
        return found;
    }

    /// <summary>Words in front of a command that don't change what runs.</summary>
    private static readonly HashSet<string> Prefixes = new(StringComparer.OrdinalIgnoreCase) { "sudo", "command", "env", "nohup", "time" };

    /// <summary>PowerShell parameters that take a value which isn't the file (their value is left out of the operands).</summary>
    private static readonly HashSet<string> ValueParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "-value", "-itemtype", "-type", "-encoding", "-filter", "-include", "-exclude", "-inputobject", "-width", "-delimiter", "-stream",
        "-credential", "-name",
    };

    /// <summary>PowerShell parameters whose value is the file (taken first, wherever they stand).</summary>
    private static readonly HashSet<string> PathParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "-path", "-literalpath", "-lp", "-filepath", "-destination", "-newname",
    };

    /// <summary>The program's name as matched: lower case, without a folder or ".exe".</summary>
    private static string Program(string word)
    {
        var name = word.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..].ToLowerInvariant();
        return name.EndsWith(".exe", StringComparison.Ordinal) ? name[..^4] : name;
    }

    private static bool IsFlag(string word, ShellKind kind) =>
        word.Length > 1 && (word[0] == '-' || (kind == ShellKind.Cmd && word[0] == '/'));

    /// <summary>The words that aren't flags. In PowerShell, a named path parameter's value comes first in its own place, and a
    /// value parameter's value is left out.</summary>
    private static List<string> Operands(List<string> rest, ShellKind kind)
    {
        if (kind != ShellKind.PowerShell) return rest.Where(a => !IsFlag(a, kind)).ToList();
        var named = new List<string>();
        var positional = new List<string>();
        for (var i = 0; i < rest.Count; i++)
        {
            var word = rest[i];
            if (!IsFlag(word, kind))
            {
                positional.Add(word);
                continue;
            }
            // `-Path:x` carries its value in the word.
            var colon = word.IndexOf(':');
            var name = colon > 0 ? word[..colon] : word;
            var inline = colon > 0 ? word[(colon + 1)..] : null;
            var takes = PathParameters.Contains(name) || ValueParameters.Contains(name);
            var value = inline ?? (takes && i + 1 < rest.Count && !IsFlag(rest[i + 1], kind) ? rest[++i] : null);
            if (value is not null && PathParameters.Contains(name)) named.Add(value);
        }
        return [.. named, .. positional];
    }

    private static bool Recursive(List<string> flags, ShellKind kind) => kind == ShellKind.Bash
        ? flags.Any(f => !f.StartsWith("--", StringComparison.Ordinal) && (f.Contains('r') || f.Contains('R') || f.Contains('a')) || f == "--recursive" || f == "--archive")
        : flags.Any(f => f.StartsWith("-r", StringComparison.OrdinalIgnoreCase) || f.Equals("/s", StringComparison.OrdinalIgnoreCase));

    /// <summary>A word that names one file: no wildcard, no variable, not a device.</summary>
    private static bool Plain(string text)
    {
        if (text.Length == 0 || text.StartsWith("/dev/", StringComparison.Ordinal)) return false;
        if (text.Equals("nul", StringComparison.OrdinalIgnoreCase) || text.Equals("con", StringComparison.OrdinalIgnoreCase)) return false;
        return text.IndexOfAny(['*', '?', '[', ']', '$', '`', '{', '}', '%', '(', ')', '@']) < 0;
    }

    /// <summary><paramref name="path"/> made full against <paramref name="folder"/>: a leading ~ is the home folder, and on Windows
    /// Git Bash's /c/… is C:\….</summary>
    private static string? Resolve(string path, string? folder, ShellKind kind)
    {
        try
        {
            if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
                path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + path[1..];
            if (OperatingSystem.IsWindows() && kind == ShellKind.Bash && path.Length >= 2 && path[0] == '/' && char.IsAsciiLetter(path[1])
                && (path.Length == 2 || path[2] == '/'))
                path = $"{char.ToUpperInvariant(path[1])}:\\{path[Math.Min(3, path.Length)..]}";
            if (Path.IsPathRooted(path)) return Path.GetFullPath(path);
            return string.IsNullOrEmpty(folder) ? null : Path.GetFullPath(Path.Combine(folder, path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    // MARK: Words

    /// <summary>One word of a command line, or an operator (a redirection kept as its own word).</summary>
    internal readonly record struct Word(string Text, bool IsOperator);

    /// <summary>Just enough shell parsing to read a command line's words (the Mac's ShellWords): quotes, the shell's escape character
    /// (\ in bash, ` in PowerShell, ^ in cmd), and the operators that separate commands (&amp;&amp;, ||, ;, |, &amp;, line breaks) or
    /// redirect them (&gt;, &gt;&gt;, 2&gt;, &amp;&gt;, *&gt;, &lt;).</summary>
    internal static List<List<Word>> Segments(string line, ShellKind kind)
    {
        var segments = new List<List<Word>>();
        var words = new List<Word>();
        var current = new StringBuilder();
        var inWord = false;
        var escape = kind switch { ShellKind.PowerShell => '`', ShellKind.Cmd => '^', _ => '\\' };
        void EndWord()
        {
            if (inWord) words.Add(new Word(current.ToString(), false));
            current.Clear();
            inWord = false;
        }
        void EndSegment()
        {
            EndWord();
            if (words.Count > 0) segments.Add(words);
            words = [];
        }
        var i = 0;
        char? Peek() => i < line.Length ? line[i] : null;
        while (i < line.Length)
        {
            var c = line[i++];
            if (c == escape)
            {
                inWord = true;
                if (i < line.Length && line[i] is not '\n' and not '\r') current.Append(line[i]);
                i++;
                continue;
            }
            switch (c)
            {
                case '\'' when kind != ShellKind.Cmd:
                    inWord = true;
                    while (i < line.Length)
                    {
                        var next = line[i++];
                        if (next != '\'') current.Append(next);
                        else if (kind == ShellKind.PowerShell && Peek() == '\'') current.Append(line[i++]); // '' is a quote
                        else break;
                    }
                    break;
                case '"':
                    inWord = true;
                    while (i < line.Length)
                    {
                        var next = line[i++];
                        if (next == '"') break;
                        if (next == escape && kind != ShellKind.Cmd && i < line.Length) current.Append(line[i++]);
                        else current.Append(next);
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
                        i++;
                        EndSegment();
                    }
                    else if (Peek() == '>')
                    {
                        i++;
                        EndWord();
                        var both = "&>";
                        if (Peek() == '>')
                        {
                            i++;
                            both = "&>>";
                        }
                        words.Add(new Word(both, true));
                    }
                    else EndSegment(); // a background job, cmd's "then", PowerShell's call operator
                    break;
                case '|':
                    if (Peek() == '|') i++;
                    EndSegment();
                    break;
                case '>' or '<':
                {
                    // A descriptor right before it belongs to the operator (`2>`, PowerShell's `*>`).
                    var op = c.ToString();
                    var held = current.ToString();
                    if (c == '>' && inWord && held.Length > 0 && (held.All(char.IsAsciiDigit) || held == "*"))
                    {
                        op = held + op;
                        current.Clear();
                        inWord = false;
                    }
                    else EndWord();
                    if (c == '>' && Peek() == '>')
                    {
                        i++;
                        op += ">";
                    }
                    if (c == '>' && Peek() == '&')
                    {
                        // `>&2`, `2>&1`: into a descriptor, no file.
                        i++;
                        op += "&";
                        while (Peek() is { } d && (char.IsAsciiDigit(d) || d == '-')) op += line[i++];
                    }
                    words.Add(new Word(op, true));
                    break;
                }
                default:
                    inWord = true;
                    current.Append(c);
                    break;
            }
        }
        EndSegment();
        return segments;
    }
}
