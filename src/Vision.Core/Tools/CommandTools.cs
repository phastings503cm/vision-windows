using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vision.Core;

// MARK: - run_shell_command

public sealed class RunShellCommandTool : IToolExecutor
{
    public const string ToolName = "run_shell_command";
    public string Name => ToolName;

    /// <summary>The spec names the shell the command will run in, so the model writes the right syntax.</summary>
    public ToolSpec Spec { get; }

    public RunShellCommandTool(AgentShell? shell = null) => Spec = SpecFor(shell ?? AgentShell.Default);

    public static ToolSpec SpecFor(AgentShell shell) => new(ToolName,
        $"Run a command in the project folder with {shell.DisplayName}. {shell.SyntaxHint} " +
        "stdout and stderr are captured and returned (truncated to ~16 KB). Nothing can be typed into the command: " +
        "stdin is closed, so pass flags that answer prompts (e.g. -y, --yes, -Force). A command that prints a prompt " +
        "and then goes silent is stopped after ~45 s, and its output includes the prompt it was stuck on. " +
        "Long-running commands get a timeout (default 120 s, max 600 s); quiet long-running builds run to the full timeout.",
        """{"type":"object","properties":{"command":{"type":"string","description":"The command to run"},"timeout":{"type":"integer","description":"Timeout in seconds (default 120)"},"description":{"type":"string","description":"Short summary of what the command does"}},"required":["command"]}""");

    public async Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var args = JsonArgs.Object(arguments);
        var command = JsonArgs.String(args, "command");
        if (string.IsNullOrWhiteSpace(command)) return "Error: command is required.";
        // Not when it would change a file another agent has, or the whole folder under agents at work in it.
        var (refusal, note) = await context.CommandRefusalAsync(command, context.Workspace, cancellationToken).ConfigureAwait(false);
        if (refusal is not null) return refusal;
        var ran = await RunAsync(command, args, context, cancellationToken).ConfigureAwait(false);
        return note is null ? ran : ran with { Output = ran.Output + "\n" + note };
    }

    private static async Task<ToolResult> RunAsync(string command, JsonObject args, ToolContext context, CancellationToken cancellationToken)
    {
        var timeoutSec = Math.Clamp(JsonArgs.Int(args, "timeout", 120), 5, 600);
        var timeout = TimeSpan.FromSeconds(timeoutSec);
        // A timeout the model chose says how long it expects this to take, quiet stretches included.
        var idle = ShellRunner.IdleLimit(timeout, explicitTimeout: args["timeout"] is not null);

        // What the command changes is found through git afterwards, and by the files it names where git doesn't look, so the turn
        // can be rewound.
        var snapshot = context.Checkpoint?.BeforeShell(context.Workspace, new ShellCommandLine(command, context.Workspace, context.Shell.Kind, ToolName));
        IReadOnlyList<FileChange> changed = [];
        ShellResult result;
        try
        {
            result = await ShellRunner.RunAsync(command, context.Workspace, context.Shell, timeout,
                cancellationToken: cancellationToken, idleLimit: idle).ConfigureAwait(false);
        }
        finally
        {
            if (snapshot is not null) changed = context.Checkpoint!.AfterShell(snapshot, ToolName);
        }
        return new ToolResult(Describe(result, timeoutSec, idle)) { Files = changed, Looked = snapshot?.Looked ?? [] };
    }

    /// <summary>How long the engine's watchdog gives this call: a little past the command's own limit, so the command's
    /// answer (what it printed, which limit ran out) comes back instead of a bare "tool timed out".</summary>
    public static TimeSpan WatchdogLimit(string arguments) =>
        TimeSpan.FromSeconds(Math.Clamp(JsonArgs.Int(arguments, "timeout", 120), 5, 600) + 15);

    internal static string Describe(ShellResult result, int timeoutSec, TimeSpan idleLimit)
    {
        var text = result.Output.Trim();
        if (result.TimedOut)
        {
            var idle = (int)idleLimit.TotalSeconds;
            string note;
            if (text.Length == 0)
                note = $"Command timed out after {timeoutSec}s (it produced no output).";
            else if (result.StoppedAtPrompt)
                note = $"Stopped — the command appears to be waiting for interactive input (silent at a prompt for ~{idle}s). Rerun with flags that answer the prompt, or tell the user what input it needs.";
            else
                // The full limit ran out on a command that was still going (or quiet without looking like a prompt):
                // calling that a prompt would send the model hunting for one that isn't there.
                note = $"Command timed out after {timeoutSec}s while still running. If it needs longer, rerun with a larger timeout (up to 600), or start it with process_start and follow it with process_read.";
            return $"{note}\n{TerminalText(text)}";
        }
        if (result.ExitCode == -1 && text.StartsWith("Could not start", StringComparison.Ordinal))
            return $"Error: {text}";
        if (result.ExitCode == 0) return text.Length == 0 ? "(no output)" : TerminalText(text);
        return $"Command exited with code {result.ExitCode}.\n{TerminalText(text)}";
    }

    /// <summary>Keep the tail of long output (~16 KB).</summary>
    private static string TerminalText(string s, int limit = 16_000) =>
        s.Length <= limit ? s : $"… [truncated {s.Length - limit} chars] …\n" + TextUtil.Suffix(s, limit);
}

// MARK: - web_fetch

public sealed partial class WebFetchTool : IToolExecutor
{
    public const string ToolName = "web_fetch";
    public string Name => ToolName;
    public ToolSpec Spec { get; } = new(ToolName,
        "Fetch a URL and return its content as text. HTML is converted to readable text (scripts/styles stripped, tags removed). Useful for reading docs or API responses.",
        """{"type":"object","properties":{"url":{"type":"string","description":"Absolute http(s) URL"},"description":{"type":"string"}},"required":["url"]}""");

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(15),
    })
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    public async Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var raw = JsonArgs.String(arguments, "url");
        if (raw is null || !Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
            return "Error: a valid http(s) url is required.";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) Vision/{AppInfo.Version}");
        try
        {
            using var response = await Http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return $"Error: HTTP {(int)response.StatusCode} for {url}.";
            var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var text = contentType.Contains("html") || contentType.Contains("xml") ? HtmlToText(body) : body;
            var cut = text.Length > 24_000 ? TextUtil.Prefix(text, 24_000) + "\n\n… [truncated]" : text;
            return $"URL: {url}\n\n{cut}";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return $"Error: fetch failed: no answer from {url.Host} within 30 s.";
        }
        catch (HttpRequestException ex)
        {
            return $"Error: fetch failed: {ex.Message}";
        }
    }

    /// <summary>A quick-and-dirty HTML → text converter: strip script/style/head/nav/footer, block-level
    /// tags become newlines, all other tags are removed, entities decoded.</summary>
    public static string HtmlToText(string html)
    {
        var s = JunkBlocks().Replace(html, " ");
        s = BlockBreaks().Replace(s, "\n");
        s = Tags().Replace(s, " ");
        s = WebUtility.HtmlDecode(s).Replace((char)0x00A0, ' ');
        s = Spaces().Replace(s, " ");
        s = BlankLines().Replace(s, "\n\n");
        return s.Trim();
    }

    [GeneratedRegex(@"<script.*?</script>|<style.*?</style>|<head.*?</head>|<nav.*?</nav>|<footer.*?</footer>|<!--.*?-->",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex JunkBlocks();

    [GeneratedRegex(@"<(br|/p|/div|/h[1-6]|/li|/tr|/pre)[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockBreaks();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"[ \t]{2,}")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"\n\s*\n(\s*\n)+")]
    private static partial Regex BlankLines();
}

// MARK: - todo_write

public sealed class TodoWriteTool : IToolExecutor
{
    public const string ToolName = "todo_write";
    public string Name => ToolName;
    // Nothing is required: a call sends the plan, or only what changed in it.
    public ToolSpec Spec { get; } = new(ToolName,
        "The plan the user follows a long job by. Write it once: todos = [{content, status: pending|in_progress|completed}]. After that send only what changed, by step number: current = the step you are starting (before you start it), done = steps that are finished and checked (right away, not at the end), drop = steps that aren't needed. {\"done\":[2],\"current\":3} ticks step 2 and starts step 3. Send todos again to add or reword steps, or for a new plan; an empty list clears it.",
        """{"type":"object","properties":{"todos":{"type":"array","items":{"type":"object","properties":{"content":{"type":"string"},"status":{"type":"string","enum":["pending","in_progress","completed"]}},"required":["content","status"]},"description":"The plan's steps in order, to write or rewrite it. Leave it out to tick steps"},"done":{"type":"array","items":{"type":"integer"},"description":"Numbers of the steps that are finished and checked"},"current":{"type":"integer","description":"Number of the step you are starting now"},"drop":{"type":"array","items":{"type":"integer"},"description":"Numbers of steps that aren't needed any more"}}}""");

    public Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        JsonObject sent;
        try
        {
            sent = JsonNode.Parse(string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments) switch
            {
                JsonObject fields => fields,
                // Some models send the list by itself.
                JsonArray list => new JsonObject { ["todos"] = list.DeepClone() },
                _ => new JsonObject(),
            };
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException or InvalidOperationException)
        {
            sent = new JsonObject();
        }
        // (A context-less call, as a test makes one, works on no plan.)
        var outcome = context is null ? WorkPlan.Apply(sent, []) : WorkPlan.Apply(sent, context.Todos, context.TodosAreCurrent, context.TodosAreAGuess);
        return Task.FromResult(new ToolResult(outcome.Output) { Todos = outcome.Items });
    }

    /// <summary>How a task list reads as a tool result. The chat stores it, so /goal-resume reads the list back from it
    /// (see GoalRecall.ParseTaskList); Claude Code's TodoWrite results are written the same way.</summary>
    public static string Describe(IReadOnlyList<TodoItem> items)
    {
        var summary = string.Join("\n", items.Select(t => t.Status switch
        {
            TodoStatus.InProgress => "◐ ",
            TodoStatus.Completed => "✓ ",
            _ => "☐ ",
        } + t.Content));
        return summary.Length == 0 ? "Task list cleared." : $"Task list updated:\n{summary}";
    }
}
