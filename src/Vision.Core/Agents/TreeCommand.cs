namespace Vision.Core;

/// <summary>A git command that changes the working tree (or the index) as a whole: a branch switch, a stash,
/// <c>reset --hard</c>, <c>add -A</c>. Harmless when one agent works in a folder; with several, it changes the files under the
/// others, or sweeps their half-done work into a commit. Read from the text of a shell command, with just enough parsing for
/// what agents write (<c>cd x; git …</c>, <c>git -C dir …</c>, <c>$env:FOO=1; git …</c>, <c>FOO=1 git …</c>, several commands in
/// a row) in PowerShell, cmd or bash. What can't be told is let through. The same reading as Vision for macOS (TreeCommand.swift).</summary>
public sealed record TreeCommand(string Name, string Folder, bool IsDestructive)
{
    /// <summary>The files and folders it changes, when it names them (absolute). Empty: the whole tree.</summary>
    public IReadOnlyList<string> Paths { get; init; } = [];

    /// <summary>What <paramref name="command"/>, run in <paramref name="baseFolder"/> by <paramref name="shell"/>, does to a
    /// tree, in order.</summary>
    public static IReadOnlyList<TreeCommand> Read(string command, string baseFolder, ShellKind shell = ShellKind.PowerShell) =>
        Read(command, baseFolder, shell, nested: false);

    private static List<TreeCommand> Read(string command, string baseFolder, ShellKind shell, bool nested)
    {
        var found = new List<TreeCommand>();
        // Null once it can't be told (`cd $dir`).
        string? folder = baseFolder;
        // The folders to go back to after "( … )".
        var outer = new Stack<string?>();
        foreach (var segment in ShellWords.Segments(command, shell))
        {
            var words = WithoutRedirections(segment);
            while (words.Count > 0 && words[0].StartsWith('('))
            {
                outer.Push(folder);
                words[0] = words[0][1..];
                if (words[0].Length == 0) words.RemoveAt(0);
            }
            var closed = 0;
            while (closed < outer.Count && words.Count > 0 && words[^1].EndsWith(')'))
            {
                closed++;
                words[^1] = words[^1][..^1];
                if (words[^1].Length == 0) words.RemoveAt(words.Count - 1);
            }
            words = WithoutPrefixes(words);
            if (words.Count > 0)
            {
                var program = Program(words[0]);
                var arguments = words.Skip(1).ToList();
                switch (program)
                {
                    case "cd" or "pushd" or "chdir" or "sl" or "set-location" or "push-location":
                        folder = Changed(folder, arguments.FirstOrDefault(a => !a.StartsWith('-') || a == "-"));
                        break;
                    case "bash" or "sh" or "zsh" or "dash":
                        // `bash -c "…"`, `bash -lc "…"`: the text is a command line of its own.
                        if (!nested && folder is not null
                            && arguments.FindIndex(a => a.StartsWith('-') && !a.StartsWith("--", StringComparison.Ordinal) && a.EndsWith('c')) is var flag and >= 0
                            && flag + 1 < arguments.Count)
                            found.AddRange(Read(arguments[flag + 1], folder, ShellKind.Bash, nested: true));
                        break;
                    case "pwsh" or "powershell":
                        if (!nested && folder is not null
                            && arguments.FindIndex(a => a.Equals("-c", StringComparison.OrdinalIgnoreCase) || a.Equals("-command", StringComparison.OrdinalIgnoreCase)) is var ps and >= 0
                            && ps + 1 < arguments.Count)
                            found.AddRange(Read(string.Join(' ', arguments.Skip(ps + 1)), folder, ShellKind.PowerShell, nested: true));
                        break;
                    case "cmd":
                        if (!nested && folder is not null
                            && arguments.FindIndex(a => a.Equals("/c", StringComparison.OrdinalIgnoreCase) || a.Equals("/k", StringComparison.OrdinalIgnoreCase)) is var c and >= 0
                            && c + 1 < arguments.Count)
                            found.AddRange(Read(string.Join(' ', arguments.Skip(c + 1)), folder, ShellKind.Cmd, nested: true));
                        break;
                    case "git":
                        if (folder is not null && Git(arguments, folder) is { } tree) found.Add(tree);
                        break;
                    case "gh":
                        if (folder is not null && arguments.Count >= 2 && arguments[0] == "pr" && arguments[1] == "checkout")
                        {
                            var force = arguments.Contains("--force") || arguments.Contains("-f");
                            found.Add(new TreeCommand("gh pr checkout", folder, force));
                        }
                        break;
                }
            }
            for (var i = 0; i < closed; i++) folder = outer.Pop();
        }
        return found;
    }

    /// <summary>A command's name without its folder and ".exe", in lower case ("git", "set-location").</summary>
    private static string Program(string word)
    {
        var name = word.Trim();
        var cut = name.LastIndexOfAny(['\\', '/']);
        if (cut >= 0) name = name[(cut + 1)..];
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return name.ToLowerInvariant();
    }

    // MARK: Around the command

    /// <summary>The words of a simple command, without its redirections and the files those name.</summary>
    private static List<string> WithoutRedirections(List<ShellWord> segment)
    {
        var output = new List<string>();
        var skipsNext = false;
        foreach (var word in segment)
        {
            if (word.IsOperator) skipsNext = word.Text.EndsWith('>') || word.Text == "<";
            else if (skipsNext) skipsNext = false;
            else output.Add(word.Text);
        }
        return output;
    }

    /// <summary>Words that come before a command without changing what it does to the tree.</summary>
    private static readonly HashSet<string> Prefixes = new(StringComparer.Ordinal)
    {
        "sudo", "command", "env", "nohup", "time", "exec", "builtin", "then", "do", "else", "if", "while", "until", "!", "{", "call",
    };

    private static List<string> WithoutPrefixes(List<string> words)
    {
        var rest = new List<string>(words);
        while (rest.Count > 0)
        {
            if (Prefixes.Contains(rest[0]))
            {
                rest.RemoveAt(0);
                while (rest.Count > 0 && rest[0].StartsWith('-')) rest.RemoveAt(0);
            }
            else if (IsAssignment(rest[0])) rest.RemoveAt(0);
            else break;
        }
        return rest;
    }

    /// <summary><c>NAME=value</c></summary>
    private static bool IsAssignment(string word)
    {
        var equals = word.IndexOf('=');
        return equals > 0 && word[..equals].All(c => c == '_' || char.IsLetterOrDigit(c));
    }

    /// <summary>Whether the shell passes <paramref name="text"/> on as it is: no variables, no command output.</summary>
    private static bool IsPlain(string text) => !text.Contains('$') && !text.Contains('`') && !text.Contains('%');

    private static string? Changed(string? folder, string? target)
    {
        if (target is null || target == "~") return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (target == "-" || !IsPlain(target)) return null;
        var path = FileEdits.Resolve(target, folder);
        return FileEdits.IsWindowsRooted(path) || path.StartsWith('/') ? path : null;
    }

    // MARK: git

    /// <summary>A git command's words after its name: its options, and what they are about.</summary>
    private sealed class Arguments
    {
        public List<string> Flags { get; } = [];
        /// <summary>The words that aren't options, before any <c>--</c>.</summary>
        public List<string> Operands { get; } = [];
        /// <summary>The words after <c>--</c> (null without one).</summary>
        public List<string>? Paths { get; private set; }

        /// <param name="letters">The one-letter options that take a value.</param>
        /// <param name="long">The long ones that take it as the next word.</param>
        public Arguments(IReadOnlyList<string> words, string letters = "", IReadOnlySet<string>? @long = null)
        {
            var index = 0;
            while (index < words.Count)
            {
                var word = words[index++];
                if (word == "--")
                {
                    Paths = words.Skip(index).ToList();
                    return;
                }
                if (!word.StartsWith('-') || word == "-")
                {
                    Operands.Add(word);
                    continue;
                }
                if (word.StartsWith("--", StringComparison.Ordinal))
                {
                    Flags.Add(word);
                    if (@long?.Contains(word) == true) index++;
                    continue;
                }
                // `-am message` is `-a -m message`; what follows a letter that takes a value, in the same word, is it.
                for (var i = 1; i < word.Length; i++)
                {
                    var letter = word[i];
                    Flags.Add("-" + letter);
                    if (letters.Contains(letter))
                    {
                        if (i == word.Length - 1) index++;
                        break;
                    }
                }
            }
        }

        public bool Has(params string[] options) => Flags.Any(options.Contains);

        /// <summary>Everything that isn't an option.</summary>
        public List<string> All => [.. Operands, .. Paths ?? []];
    }

    private static TreeCommand? Git(List<string> line, string baseFolder)
    {
        var folder = baseFolder;
        var rest = new Queue<string>(line);
        while (rest.TryPeek(out var option) && option.StartsWith('-'))
        {
            rest.Dequeue();
            switch (option)
            {
                case "-C":
                    if (!rest.TryDequeue(out var target) || !IsPlain(target)) return null;
                    folder = FileEdits.Resolve(target, folder);
                    break;
                case "-c" or "--namespace":
                    rest.TryDequeue(out _);
                    break;
                default:
                    // Another tree than the folder's: which one isn't worked out here.
                    if (option.StartsWith("--git-dir", StringComparison.Ordinal) || option.StartsWith("--work-tree", StringComparison.Ordinal)) return null;
                    break;
            }
        }
        if (!rest.TryDequeue(out var verb)) return null;
        var words = rest.ToList();
        if (words.Contains("--help") || words.Contains("-h")) return null;

        TreeCommand Whole(string detail = "", bool destructive = false) =>
            new("git " + verb + (detail.Length == 0 ? "" : " " + detail), folder, destructive);
        var tree = ClaimPath.TreeKey(folder);
        // Whether a path given to git means the whole tree: its top folder, or everything in it.
        bool IsEverything(string path)
        {
            if (path is ":/" or "*" or ":/*") return true;
            if (!IsPlain(path)) return false;
            var key = ClaimPath.KeyOf(FileEdits.Resolve(path, folder));
            return key == tree || ClaimPath.IsInside(tree, key);
        }
        // A command that throws away the changes in the paths it names.
        TreeCommand? Discarding(List<string> paths)
        {
            if (paths.Count == 0) return null;
            if (paths.FirstOrDefault(IsEverything) is { } every) return Whole(every, destructive: true);
            // (What a glob names isn't known without running git.)
            var named = paths.Where(p => IsPlain(p) && !p.StartsWith(':') && !p.Any(ch => "*?[]{}".Contains(ch))).ToList();
            if (named.Count == 0) return null;
            return new TreeCommand("git " + verb, folder, true) { Paths = named.Select(p => FileEdits.Resolve(p, folder)).ToList() };
        }
        bool Exists(string path)
        {
            if (!IsPlain(path)) return false;
            var full = FileEdits.Resolve(path, folder);
            return File.Exists(full) || Directory.Exists(full);
        }

        switch (verb)
        {
            case "checkout":
            {
                var given = new Arguments(words, "bB", new HashSet<string> { "--orphan", "--conflict", "--pathspec-from-file" });
                var force = given.Has("-f", "--force");
                var creates = given.Has("-b", "-B", "--orphan", "-d", "--detach", "-t", "--track");
                if (given.Paths is { Count: > 0 } paths) return Discarding(paths);
                if (creates) return Whole(destructive: force);
                if (given.Operands.Count == 0) return force ? Whole("--force", destructive: true) : null;
                var first = given.Operands[0];
                // `git checkout <commit> <files>`, `git checkout <file>`; else a branch.
                if (given.Operands.Count > 1) return Discarding(given.Operands.Skip(1).ToList());
                if (first != "-" && given.Paths is null && (IsEverything(first) || Exists(first))) return Discarding([first]);
                return Whole(force ? "--force" : first, destructive: force);
            }
            case "switch":
            {
                var given = new Arguments(words, "cC", new HashSet<string> { "--orphan", "--conflict" });
                if (words.Count == 0) return null;
                return Whole(destructive: given.Has("-f", "--force", "--discard-changes"));
            }
            case "restore":
            {
                var given = new Arguments(words, "s", new HashSet<string> { "--source", "--conflict", "--pathspec-from-file" });
                if (given.Has("-S", "--staged") && !given.Has("-W", "--worktree"))
                    // Only the index: what others have staged counts, the files stay.
                    return given.All.Any(IsEverything) ? Whole("--staged") : null;
                return Discarding(given.All);
            }
            case "reset":
            {
                var given = new Arguments(words, "", new HashSet<string> { "--pathspec-from-file" });
                if (given.Has("--hard")) return Whole("--hard", destructive: true);
                if (given.Has("--merge")) return Whole("--merge", destructive: true);
                if (given.Has("--keep", "--soft", "--mixed")) return Whole();
                // Naming files only takes them out of the index.
                if (given.All.Count > 0 && given.All.Any(IsEverything)) return Whole();
                if (given.Paths is { Count: > 0 } || given.Operands.Count > 1 || given.Has("-p", "--patch")) return null;
                if (given.Operands.Count == 1 && Exists(given.Operands[0])) return null;
                return Whole();
            }
            case "stash":
            {
                var action = words.Count > 0 && !words[0].StartsWith('-') ? words[0] : "push";
                switch (action)
                {
                    case "push":
                        var given = new Arguments(words.Count > 0 && words[0] == "push" ? words.Skip(1).ToList() : words, "m",
                            new HashSet<string> { "--message", "--pathspec-from-file" });
                        return given.All.Count == 0 ? Whole(destructive: true) : Discarding(given.All);
                    case "save":
                        return Whole(destructive: true);
                    case "pop" or "apply" or "branch" or "drop" or "clear":
                        return Whole(action);
                    default:
                        return null;
                }
            }
            case "clean":
            {
                var given = new Arguments(words, "e", new HashSet<string> { "--exclude" });
                // Without -f git refuses to do anything.
                if (!given.Has("-f", "--force") || given.Has("-n", "--dry-run")) return null;
                return given.All.Count == 0 ? Whole(destructive: true) : Discarding(given.All);
            }
            case "rebase" or "merge" or "pull" or "cherry-pick" or "revert" or "am":
                return Whole();
            case "commit":
            {
                var given = new Arguments(words, "mFCct", new HashSet<string>
                {
                    "--message", "--file", "--author", "--date", "--template", "--reuse-message", "--reedit-message", "--fixup", "--squash",
                    "--cleanup", "--trailer", "--pathspec-from-file",
                });
                if (given.Has("--dry-run")) return null;
                if (given.Has("-a", "--all")) return Whole("-a");
                return given.All.Any(IsEverything) ? Whole(".") : null;
            }
            case "add" or "stage":
            {
                var given = new Arguments(words, "", new HashSet<string> { "--chmod", "--pathspec-from-file" });
                if (given.Has("-n", "--dry-run")) return null;
                if (given.All.FirstOrDefault(IsEverything) is { } every) return Whole(every);
                if (given.All.Count > 0) return null;
                if (given.Has("-A", "--all")) return Whole("-A");
                return given.Has("-u", "--update") ? Whole("-u") : null;
            }
            default:
                return null;
        }
    }
}
