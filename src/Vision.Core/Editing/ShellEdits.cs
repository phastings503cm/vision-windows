using System.Text.RegularExpressions;

namespace Vision.Core;

/// <summary>
/// The files a shell command evidently changes, read from its command line in the dialect of the shell it runs in.
///
/// Bash (Git Bash, WSL) is Vision for macOS's reading: rm, unlink, git rm, git mv, mv, cp (not of a whole folder), touch,
/// tee, sed -i, perl -pi, and &gt; / &gt;&gt; / &amp;&gt; redirections. PowerShell (the default agent shell) and cmd are
/// this app's own: Remove-Item, Move-Item, Rename-Item, Copy-Item, New-Item, Set-Content, Add-Content, Clear-Content,
/// Out-File, Tee-Object, Export-Csv, Export-Clixml and their aliases; del, erase, rd, move, ren, copy; and redirections into
/// a file. Paths with wildcards or variables are skipped (what they name isn't known without running the shell), and so are
/// the null devices. A path named again later replaces the earlier entry.
/// </summary>
public static partial class ShellEdits
{
    public static IReadOnlyList<FileEdit> For(string command, string? baseFolder, ShellKind kind)
    {
        var output = new List<FileEdit>();
        var folder = baseFolder;

        void Add(string raw, FileEditOperation operation)
        {
            if (!IsPlainPath(raw, kind)) return;
            var path = ResolveIn(raw, folder, kind);
            output.RemoveAll(e => FileEdits.SamePath(e.Path, path));
            output.Add(new FileEdit(path, operation));
        }

        void MoveTo(string raw)
        {
            if (IsPlainPath(raw, kind)) folder = ResolveIn(raw, folder, kind);
        }

        foreach (var segment in ShellWords.Segments(command, kind))
        {
            var words = segment.ToList();
            // Redirections first: `cmd > file`, `cmd >> file` (not `2>&1`, not into a descriptor).
            var index = 0;
            while (index < words.Count)
            {
                var word = words[index];
                if (word.IsOperator && WritesOutput(word.Text, kind) && index + 1 < words.Count && !words[index + 1].IsOperator)
                {
                    Add(words[index + 1].Text, FileEditOperation.Modified);
                    words.RemoveRange(index, 2);
                    continue;
                }
                if (word.IsOperator && (word.Text.EndsWith('>') || word.Text == "<"))
                {
                    // `2> log` writes a log, not the command's output file; `< in` only reads.
                    words.RemoveRange(index, Math.Min(2, words.Count - index));
                    continue;
                }
                index++;
            }
            switch (kind)
            {
                case ShellKind.PowerShell:
                    PowerShellCommand(words, Add, MoveTo, () => folder);
                    break;
                case ShellKind.Cmd:
                    CmdCommand(words.Where(w => !w.IsOperator).Select(w => w.Text).ToList(), Add, MoveTo, () => folder);
                    break;
                default:
                    BashCommand(words.Where(w => !w.IsOperator).Select(w => w.Text).ToList(), Add, MoveTo);
                    break;
            }
        }
        return output;
    }

    /// <summary>A redirection of the command's own output into a file.</summary>
    private static bool WritesOutput(string op, ShellKind kind) => op switch
    {
        ">" or ">>" or "&>" => true,
        "1>" or "1>>" or "*>" or "*>>" => kind != ShellKind.Bash,
        _ => false,
    };

    // MARK: bash

    private static void BashCommand(List<string> args, Action<string, FileEditOperation> add, Action<string> moveTo)
    {
        // `sudo`, `env X=1`, `command` in front don't change what runs.
        while (args.Count > 0 && (args[0] is "sudo" or "command" or "env" or "nohup" or "time"
                                  || (args[0].Contains('=') && !args[0].StartsWith('-'))))
            args.RemoveAt(0);
        if (args.Count == 0) return;
        var program = args[0];
        var rest = args.Skip(1).ToList();
        var operands = rest.Where(a => !a.StartsWith('-')).ToList();
        var flags = rest.Where(a => a.StartsWith('-')).ToList();
        switch (program)
        {
            case "cd":
                if (operands.Count > 0) moveTo(operands[0]);
                break;
            case "rm" or "unlink":
                foreach (var operand in operands) add(operand, FileEditOperation.Deleted);
                break;
            case "git":
                Git(rest, add);
                break;
            case "mv":
                if (operands.Count == 2)
                {
                    add(operands[0], FileEditOperation.Deleted);
                    add(IntoFolder(operands[1], operands[0]), FileEditOperation.Created);
                }
                break;
            case "cp":
                // A folder copied whole (`-r`, `-R`, `-a`) names no single file.
                var recursive = flags.Any(flag => flag.StartsWith("--", StringComparison.Ordinal)
                    ? flag is "--recursive" or "--archive"
                    : flag.Contains('r') || flag.Contains('R') || flag.Contains('a'));
                if (operands.Count == 2 && !recursive) add(IntoFolder(operands[1], operands[0]), FileEditOperation.Created);
                break;
            case "touch":
                foreach (var operand in operands) add(operand, FileEditOperation.Created);
                break;
            case "tee":
                foreach (var operand in operands) add(operand, FileEditOperation.Modified);
                break;
            case "sed":
                // In place only: `sed -i '' 's/a/b/' file`, `sed -i.bak …`, `sed --in-place …`.
                if (flags.Any(f => f.StartsWith("-i", StringComparison.Ordinal) || f.StartsWith("--in-place", StringComparison.Ordinal))
                    && operands.Count >= 2)
                    add(operands[^1], FileEditOperation.Modified);
                break;
            case "perl":
                // `perl -pi -e '…' file`: the script follows -e, the file comes last.
                if (flags.Any(f => !f.StartsWith("--", StringComparison.Ordinal) && f.Contains('i')) && operands.Count >= 2)
                    add(operands[^1], FileEditOperation.Modified);
                break;
        }
    }

    /// <summary>`git rm a` deletes; `git mv a b` moves. The same in every shell.</summary>
    private static void Git(List<string> rest, Action<string, FileEditOperation> add)
    {
        var paths = rest.Skip(1).Where(a => !a.StartsWith('-')).ToList();
        var sub = rest.FirstOrDefault();
        if (sub == "rm") foreach (var path in paths) add(path, FileEditOperation.Deleted);
        if (sub == "mv" && paths.Count == 2)
        {
            add(paths[0], FileEditOperation.Deleted);
            add(IntoFolder(paths[1], paths[0]), FileEditOperation.Created);
        }
    }

    /// <summary>`mv a.txt dir/`: a destination written as a folder takes the source's name.</summary>
    private static string IntoFolder(string destination, string source) =>
        destination.Length > 1 && destination[^1] is '/' or '\\' ? destination + FileEdits.NameOf(source) : destination;

    // MARK: cmd

    private static void CmdCommand(List<string> args, Action<string, FileEditOperation> add, Action<string> moveTo, Func<string?> folder)
    {
        if (args.Count > 0 && args[0].StartsWith('@')) args[0] = args[0][1..];
        while (args.Count > 0 && args[0].Equals("call", StringComparison.OrdinalIgnoreCase)) args.RemoveAt(0);
        if (args.Count == 0) return;
        var program = ProgramName(args[0]);
        var rest = args.Skip(1).ToList();
        var operands = rest.Where(a => !a.StartsWith('/')).ToList();
        switch (program)
        {
            case "cd" or "chdir" or "pushd":
                if (operands.Count > 0) moveTo(string.Join(' ', operands)); // cmd takes the rest of the line as the folder
                break;
            case "del" or "erase" or "rd" or "rmdir":
                foreach (var operand in operands) add(operand, FileEditOperation.Deleted);
                break;
            case "move":
                if (operands.Count == 2)
                {
                    add(operands[0], FileEditOperation.Deleted);
                    add(IntoFolder(operands[1], operands[0]), FileEditOperation.Created);
                }
                break;
            case "ren" or "rename":
                if (operands.Count == 2) Rename(operands[0], operands[1], add, folder(), ShellKind.Cmd);
                break;
            case "copy":
                // `copy a+b c` joins files: the target is still the one file written.
                if (operands.Count == 2) add(IntoFolder(operands[1], operands[0]), FileEditOperation.Created);
                break;
            case "git":
                Git(rest, add);
                break;
        }
    }

    /// <summary>`ren old new` / `Rename-Item old new`: the new name is in the old one's folder.</summary>
    private static void Rename(string old, string newName, Action<string, FileEditOperation> add, string? folder, ShellKind kind)
    {
        if (!IsPlainPath(old, kind) || !IsPlainPath(newName, kind)) return;
        var from = ResolveIn(old, folder, kind);
        add(old, FileEditOperation.Deleted);
        var name = FileEdits.NameOf(newName);
        var parent = FileEdits.FolderOf(from);
        add(parent.Length == 0 ? name : FileEdits.Resolve(name, parent.EndsWith(':') ? parent + "\\" : parent), FileEditOperation.Created);
    }

    // MARK: PowerShell

    /// <summary>A cmdlet's parameters: the ones that take a value (the first ones positionally, in order) and the switches.</summary>
    private sealed record Cmdlet(string[] Positional, string[] Values, string[] Switches, Dictionary<string, string>? Aliases = null);

    private static readonly string[] CommonValues =
        ["ErrorAction", "WarningAction", "InformationAction", "ProgressAction", "ErrorVariable", "WarningVariable", "InformationVariable",
         "OutVariable", "OutBuffer", "PipelineVariable"];

    private static readonly string[] CommonSwitches = ["Verbose", "Debug", "WhatIf", "Confirm", "UseTransaction"];

    /// <summary>The common parameters' own aliases (`-ea SilentlyContinue`), which every cmdlet takes.</summary>
    private static readonly Dictionary<string, string> CommonAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ea"] = "ErrorAction", ["wa"] = "WarningAction", ["infa"] = "InformationAction", ["proga"] = "ProgressAction",
        ["ev"] = "ErrorVariable", ["wv"] = "WarningVariable", ["iv"] = "InformationVariable", ["ov"] = "OutVariable",
        ["ob"] = "OutBuffer", ["pv"] = "PipelineVariable", ["vb"] = "Verbose", ["db"] = "Debug", ["wi"] = "WhatIf",
        ["cf"] = "Confirm", ["usetx"] = "UseTransaction",
    };

    private static readonly Dictionary<string, string> PathAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PSPath"] = "LiteralPath", ["LP"] = "LiteralPath",
    };

    private static readonly Dictionary<string, Cmdlet> Cmdlets = new(StringComparer.OrdinalIgnoreCase)
    {
        ["set-location"] = new(["Path"], ["Path", "LiteralPath", "StackName"], ["PassThru"], PathAliases),
        ["push-location"] = new(["Path"], ["Path", "LiteralPath", "StackName"], ["PassThru"], PathAliases),
        ["remove-item"] = new(["Path"], ["Path", "LiteralPath", "Filter", "Include", "Exclude", "Credential", "Stream"], ["Recurse", "Force"], PathAliases),
        ["move-item"] = new(["Path", "Destination"], ["Path", "LiteralPath", "Destination", "Filter", "Include", "Exclude", "Credential"], ["Force", "PassThru"], PathAliases),
        ["copy-item"] = new(["Path", "Destination"], ["Path", "LiteralPath", "Destination", "Filter", "Include", "Exclude", "Credential", "ToSession", "FromSession"],
            ["Container", "Force", "PassThru", "Recurse"], PathAliases),
        ["rename-item"] = new(["Path", "NewName"], ["Path", "LiteralPath", "NewName", "Credential"], ["Force", "PassThru"], PathAliases),
        ["new-item"] = new(["Path"], ["Path", "Name", "ItemType", "Value", "Credential"], ["Force"],
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Type"] = "ItemType", ["Target"] = "Value" }),
        ["set-content"] = new(["Path", "Value"], ["Path", "LiteralPath", "Value", "Filter", "Include", "Exclude", "Credential", "Encoding", "Stream"],
            ["PassThru", "Force", "NoNewline", "AsByteStream"], PathAliases),
        ["add-content"] = new(["Path", "Value"], ["Path", "LiteralPath", "Value", "Filter", "Include", "Exclude", "Credential", "Encoding", "Stream"],
            ["PassThru", "Force", "NoNewline", "AsByteStream"], PathAliases),
        ["clear-content"] = new(["Path"], ["Path", "LiteralPath", "Filter", "Include", "Exclude", "Credential", "Stream"], ["Force"], PathAliases),
        ["out-file"] = new(["FilePath", "Encoding"], ["FilePath", "LiteralPath", "Encoding", "Width", "InputObject"], ["Append", "Force", "NoClobber", "NoNewline"],
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Path"] = "FilePath", ["PSPath"] = "LiteralPath", ["LP"] = "LiteralPath" }),
        ["tee-object"] = new(["FilePath"], ["FilePath", "LiteralPath", "Variable", "Encoding", "InputObject"], ["Append"],
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Path"] = "FilePath", ["PSPath"] = "LiteralPath", ["LP"] = "LiteralPath" }),
        ["export-csv"] = new(["Path"], ["Path", "LiteralPath", "Delimiter", "Encoding", "InputObject", "UseQuotes", "QuoteFields"],
            ["Append", "Force", "NoClobber", "NoTypeInformation", "IncludeTypeInformation", "UseCulture", "NoHeader"], PathAliases),
        ["export-clixml"] = new(["Path"], ["Path", "LiteralPath", "Depth", "Encoding", "InputObject"], ["Force", "NoClobber"], PathAliases),
    };

    /// <summary>PowerShell's built-in aliases for the cmdlets above. (Not `sc`: PowerShell 7 dropped it, so there it is sc.exe,
    /// the service tool.)</summary>
    private static readonly Dictionary<string, string> CmdletAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cd"] = "set-location", ["sl"] = "set-location", ["chdir"] = "set-location", ["pushd"] = "push-location",
        ["rm"] = "remove-item", ["del"] = "remove-item", ["erase"] = "remove-item", ["ri"] = "remove-item", ["rd"] = "remove-item",
        ["rmdir"] = "remove-item",
        ["mv"] = "move-item", ["move"] = "move-item", ["mi"] = "move-item",
        ["cp"] = "copy-item", ["copy"] = "copy-item", ["cpi"] = "copy-item",
        ["ren"] = "rename-item", ["rni"] = "rename-item",
        ["ni"] = "new-item",
        ["ac"] = "add-content", ["clc"] = "clear-content",
        ["tee"] = "tee-object", ["epcsv"] = "export-csv",
    };

    private static void PowerShellCommand(List<ShellWord> words, Action<string, FileEditOperation> add, Action<string> moveTo, Func<string?> folder)
    {
        // What runs: the call operator and `sudo` in front don't change it.
        var tokens = words.Where(w => !w.IsOperator || w.Text == ",").ToList();
        while (tokens.Count > 0 && !tokens[0].IsOperator && tokens[0].Text.Equals("sudo", StringComparison.OrdinalIgnoreCase)) tokens.RemoveAt(0);
        while (tokens.Count > 0 && tokens[0].IsOperator) tokens.RemoveAt(0);
        if (tokens.Count == 0) return;
        var program = ProgramName(tokens[0].Text);
        var rest = tokens.Skip(1).ToList();
        if (program == "git")
        {
            Git(rest.Where(t => !t.IsOperator).Select(t => t.Text).ToList(), add);
            return;
        }
        if (program == "touch")
        {
            foreach (var t in rest.Where(t => !t.IsOperator && !t.Text.StartsWith('-'))) add(t.Text, FileEditOperation.Created);
            return;
        }
        var name = CmdletAliases.GetValueOrDefault(program, program);
        if (!Cmdlets.TryGetValue(name, out var cmdlet)) return;
        var (bound, switches) = Bind(cmdlet, rest);
        if (switches.Contains("WhatIf")) return; // it only says what it would do
        List<string> Values(params string[] names) => names.SelectMany(n => bound.GetValueOrDefault(n) ?? []).ToList();
        var paths = Values("Path", "LiteralPath");
        switch (name)
        {
            case "set-location" or "push-location":
                if (paths.Count > 0) moveTo(paths[0]);
                break;
            case "remove-item":
                foreach (var path in paths) add(path, FileEditOperation.Deleted);
                break;
            case "move-item":
                if (paths.Count == 1 && Values("Destination") is [var to])
                {
                    add(paths[0], FileEditOperation.Deleted);
                    add(IntoFolder(to, paths[0]), FileEditOperation.Created);
                }
                break;
            case "copy-item":
                // A folder copied whole (-Recurse) names no single file.
                if (!switches.Contains("Recurse") && paths.Count == 1 && Values("Destination") is [var target])
                    add(IntoFolder(target, paths[0]), FileEditOperation.Created);
                break;
            case "rename-item":
                if (paths.Count == 1 && Values("NewName") is [var newName]) Rename(paths[0], newName, add, folder(), ShellKind.PowerShell);
                break;
            case "new-item":
                // Folders and links aren't files the panel lists.
                if (Values("ItemType") is [var type, ..] && (type.StartsWith('d') || type.StartsWith('D')
                        || type.Contains("link", StringComparison.OrdinalIgnoreCase) || type.Equals("junction", StringComparison.OrdinalIgnoreCase)))
                    break;
                if (Values("Name") is [var itemName])
                {
                    if (!IsPlainPath(itemName, ShellKind.PowerShell)) break;
                    var parent = paths.Count == 1 && IsPlainPath(paths[0], ShellKind.PowerShell) ? ResolveIn(paths[0], folder(), ShellKind.PowerShell) : folder();
                    add(parent is null ? itemName : FileEdits.Resolve(Separators(itemName, parent), parent), FileEditOperation.Created);
                }
                else foreach (var path in paths) add(path, FileEditOperation.Created);
                break;
            case "set-content" or "add-content" or "clear-content" or "export-csv" or "export-clixml":
                foreach (var path in paths) add(path, FileEditOperation.Modified);
                break;
            case "out-file" or "tee-object":
                foreach (var path in Values("FilePath", "LiteralPath")) add(path, FileEditOperation.Modified);
                break;
        }
    }

    /// <summary>Bind a PowerShell command's words to its parameters, as PowerShell does: `-Name value`, `-Name:value`, a
    /// parameter named by a prefix only it starts with, the rest by position; `a, b` is one list. Values of parameters that
    /// aren't paths (-Value, -Filter, -Encoding…) are bound too, so they are never read as paths.</summary>
    private static (Dictionary<string, List<string>> Bound, HashSet<string> Switches) Bind(Cmdlet cmdlet, List<ShellWord> words)
    {
        var bound = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var switches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var values = cmdlet.Values.Concat(CommonValues).ToList();
        var all = values.Concat(cmdlet.Switches).Concat(CommonSwitches).ToList();
        var position = 0;
        var i = 0;

        List<string> ReadList(string? first)
        {
            var list = new List<string>();
            if (first is not null) list.Add(first);
            else if (i < words.Count && !words[i].IsOperator) list.Add(words[i++].Text);
            while (i + 1 < words.Count && words[i].IsOperator && !words[i + 1].IsOperator)
            {
                list.Add(words[i + 1].Text);
                i += 2;
            }
            return list;
        }

        string? Parameter(string written)
        {
            if (cmdlet.Aliases?.TryGetValue(written, out var aliased) == true) return aliased;
            if (CommonAliases.TryGetValue(written, out var common)) return common;
            if (all.FirstOrDefault(p => p.Equals(written, StringComparison.OrdinalIgnoreCase)) is { } exact) return exact;
            var matches = all.Where(p => p.StartsWith(written, StringComparison.OrdinalIgnoreCase)).ToList();
            return matches.Count == 1 ? matches[0] : null;
        }

        while (i < words.Count)
        {
            var word = words[i];
            if (word.IsOperator)
            {
                i++;
                continue;
            }
            if (word.Text.Length > 1 && word.Text[0] == '-' && !char.IsAsciiDigit(word.Text[1]))
            {
                i++;
                var written = word.Text[1..];
                string? inline = null;
                var colon = written.IndexOf(':');
                if (colon >= 0)
                {
                    inline = written[(colon + 1)..];
                    written = written[..colon];
                }
                if (Parameter(written) is not { } parameter) continue; // unknown: taken as a switch
                if (!values.Contains(parameter, StringComparer.OrdinalIgnoreCase))
                {
                    if (!string.Equals(inline, "$false", StringComparison.OrdinalIgnoreCase)) switches.Add(parameter);
                    continue;
                }
                var list = ReadList(inline is { Length: > 0 } ? inline : null);
                if (!bound.TryGetValue(parameter, out var existing)) bound[parameter] = existing = [];
                existing.AddRange(list);
                continue;
            }
            var items = ReadList(null);
            // The next positional parameter not already given by name.
            while (position < cmdlet.Positional.Length && bound.ContainsKey(cmdlet.Positional[position])) position++;
            if (position < cmdlet.Positional.Length)
            {
                var parameter = cmdlet.Positional[position++];
                if (!bound.TryGetValue(parameter, out var existing)) bound[parameter] = existing = [];
                existing.AddRange(items);
            }
        }
        return (bound, switches);
    }

    // MARK: Paths

    /// <summary>"Remove-Item.exe", "C:\Windows\System32\del" → "remove-item", "del"; lower case (PowerShell and cmd don't mind case).</summary>
    private static string ProgramName(string word)
    {
        var name = FileEdits.NameOf(word).ToLowerInvariant();
        foreach (var extension in new[] { ".exe", ".cmd", ".bat" })
        {
            if (name.EndsWith(extension, StringComparison.Ordinal)) return name[..^extension.Length];
        }
        return name;
    }

    /// <summary>Whether a word names one file for certain: not empty, no wildcards or variables, not a null device.</summary>
    internal static bool IsPlainPath(string text, ShellKind kind)
    {
        if (text.Length == 0 || text == "/dev/null" || text.StartsWith("/dev/", StringComparison.Ordinal)) return false;
        if (text.TrimEnd(':').Equals("nul", StringComparison.OrdinalIgnoreCase)) return false;
        if (text.Any(c => "*?[]$`{}".Contains(c))) return false;
        return kind != ShellKind.Cmd || !text.Any(c => c is '%' or '!');
    }

    /// <summary>A word of a command made absolute against the folder the command is in. Git Bash and WSL write C:\x as
    /// /c/x and /mnt/c/x; PowerShell and cmd take / as well as \.</summary>
    internal static string ResolveIn(string raw, string? folder, ShellKind kind)
    {
        var windowsBase = FileEdits.IsWindowsRooted(folder ?? "") || OperatingSystem.IsWindows();
        if (kind == ShellKind.Bash)
        {
            if (windowsBase && MountedDrive().Match(raw) is { Success: true } mount)
                raw = char.ToUpperInvariant(mount.Groups[2].Value[0]) + @":\" + raw[mount.Length..];
        }
        else if (windowsBase) raw = raw.Replace('/', '\\');
        return FileEdits.Resolve(raw, folder);
    }

    /// <summary>A name written with the separators of the folder it goes in.</summary>
    private static string Separators(string name, string folder) =>
        FileEdits.IsWindowsRooted(folder) ? name.Replace('/', '\\') : name;

    [GeneratedRegex(@"^/(mnt/)?([a-zA-Z])(?:/|$)", RegexOptions.CultureInvariant)]
    private static partial Regex MountedDrive();
}
