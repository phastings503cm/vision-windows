namespace Vision.Core;

// MARK: - A run of tool calls, said as a sentence
//
// Vision for macOS 0.23 (ToolRunSummary.swift). The chat folds every run of finished tool calls into one quiet line with this
// sentence on it — "Ran 2 commands, edited 3 files, 1 failed" — so a long agent run reads as its prose with a few grey lines
// between, not as a wall of cards. The working line under the transcript names the call still running and counts its time
// with Elapsed ("Run dotnet test · 2m 10s").

/// <summary>A run of tool calls said the way a person would say it: "Ran 2 commands, edited 3 files, 1 failed".</summary>
public static class ToolRunSummary
{
    /// <summary>The most kinds of work named before the rest become "N more".</summary>
    internal const int MaxPhrases = 3;

    /// <summary>The sentence for <paramref name="calls"/>: each call's tool name, its preview (the path or command it worked on)
    /// and whether it worked. Kinds are named in the order they first happened; "" for no calls.</summary>
    public static string Sentence(IReadOnlyList<(string Name, string Preview, bool Ok)> calls)
    {
        if (calls.Count == 0) return "";
        var order = new List<Kind>();
        var counts = new Dictionary<Kind, int>();
        var targets = new Dictionary<Kind, HashSet<string>>();
        foreach (var call in calls)
        {
            var kind = KindOf(call.Name);
            if (!counts.TryGetValue(kind, out var n)) order.Add(kind);
            counts[kind] = n + 1;
            if (call.Preview.Length == 0) continue;
            if (!targets.TryGetValue(kind, out var set)) targets[kind] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(call.Preview);
        }
        var phrases = new List<string>();
        foreach (var kind in order.Take(MaxPhrases))
        {
            // File work counts the files (reading one file three times is "read a file"); the rest count the calls.
            var n = kind.CountsTargets ? Math.Max(1, targets.TryGetValue(kind, out var set) ? set.Count : counts[kind]) : counts[kind];
            phrases.Add(kind.Phrase(n));
        }
        var others = order.Skip(MaxPhrases).Sum(kind => counts[kind]);
        if (others > 0) phrases.Add($"{others} more");
        var failed = calls.Count(c => !c.Ok);
        if (failed > 0) phrases.Add($"{failed} failed");
        var joined = string.Join(", ", phrases);
        return joined.Length == 0 ? joined : char.ToUpperInvariant(joined[0]) + joined[1..];
    }

    /// <summary>How long something has run, the way the working line says it: "42s", "3m 05s", "1h 02m".</summary>
    public static string Elapsed(int seconds)
    {
        seconds = Math.Max(0, seconds);
        if (seconds < 60) return $"{seconds}s";
        if (seconds < 3_600) return $"{seconds / 60}m {seconds % 60:00}s";
        return $"{seconds / 3_600}h {seconds % 3_600 / 60:00}m";
    }

    /// <summary>What a call did, for counting. <see cref="Other"/> carries the tool's own name.</summary>
    internal readonly record struct Kind(string Name, string? Other = null)
    {
        public static readonly Kind Command = new("command");
        public static readonly Kind Read = new("read");
        public static readonly Kind Write = new("write");
        public static readonly Kind Edit = new("edit");
        public static readonly Kind Search = new("search");
        public static readonly Kind List = new("list");
        public static readonly Kind Fetch = new("fetch");
        public static readonly Kind Todo = new("todo");
        public static readonly Kind Subagent = new("subagent");
        public static readonly Kind Browser = new("browser");
        public static readonly Kind Screen = new("screen");
        public static readonly Kind Process = new("process");
        public static readonly Kind Skill = new("skill");

        public static Kind OtherTool(string name) => new("other", name);

        /// <summary>File work counts the files it touched, not the calls.</summary>
        public bool CountsTargets => this == Read || this == Write || this == Edit;

        public string Phrase(int n)
        {
            var one = n == 1;
            return Name switch
            {
                "command" => one ? "ran a command" : $"ran {n} commands",
                "read" => one ? "read a file" : $"read {n} files",
                "write" => one ? "wrote a file" : $"wrote {n} files",
                "edit" => one ? "edited a file" : $"edited {n} files",
                "search" => one ? "searched the code" : $"searched {n} times",
                "list" => one ? "listed a folder" : $"listed {n} folders",
                "fetch" => one ? "fetched a page" : $"fetched {n} pages",
                "todo" => "updated the to-do list",
                "subagent" => one ? "started a subagent" : $"started {n} subagents",
                "browser" => one ? "used the browser" : $"used the browser {n} times",
                "screen" => one ? "used the screen" : $"used the screen {n} times",
                "process" => one ? "managed a process" : $"managed processes {n} times",
                "skill" => one ? "used a skill" : $"used {n} skills",
                _ => one ? $"used {Words}" : $"used {Words} {n} times",
            };
        }

        private string Words => (Other ?? "").Replace('_', ' ');
    }

    internal static Kind KindOf(string name) => name switch
    {
        "run_shell_command" => Kind.Command,
        "read_file" or "read_many_files" => Kind.Read,
        "write_file" => Kind.Write,
        "edit" => Kind.Edit,
        "grep" or "glob" => Kind.Search,
        "list_directory" => Kind.List,
        "web_fetch" => Kind.Fetch,
        "todo_write" => Kind.Todo,
        "agent" or "delegate" => Kind.Subagent,
        "use_skill" => Kind.Skill,
        "screenshot" or "list_windows" or "screen_watch" or RecordVideo.ToolName or "ui_tree" or "mouse" or "keyboard" or "focus_app" => Kind.Screen,
        _ when name.StartsWith("browser_", StringComparison.Ordinal) => Kind.Browser,
        _ when name.StartsWith("process_", StringComparison.Ordinal) || name == "inspect_process" => Kind.Process,
        _ => Kind.OtherTool(name),
    };
}
