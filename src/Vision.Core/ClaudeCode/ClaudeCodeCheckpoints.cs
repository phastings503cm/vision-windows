using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Vision.Core;

// MARK: - What Claude Code's own tools change, kept for the turn's checkpoint
//
// Claude Code edits files and runs commands with its own tools, so Vision's never see them. It is asked to say before each
// call that may change a file (a PreToolUse hook answered over the control protocol: ClaudeCodeCommand.Initialize), and waits
// for the answer: the files as they are then are what a rewind puts back. That happens in every permission mode — Full access
// asks no permission question — for the calls of its own subagents too, and before the question where there is one. While a
// question waits, the person may go on editing, so a call answered yes after a while is looked at again just before it goes
// ahead. A call Vision only hears of when it is done (a CLI that knows no such hook) is recorded as far as that goes.

/// <summary>A tool call Claude Code is about to make (a <c>hook_callback</c> control request): it waits for the answer.</summary>
public sealed record ClaudeCodeHookCall(string RequestId, string? ToolUseId, string Tool, JsonNode? Input, string? Folder)
{
    public static ClaudeCodeHookCall From(string requestId, JsonNode? request)
    {
        var input = request?["input"];
        return new ClaudeCodeHookCall(requestId, ClaudeCodePermissionRequest.Str(request?["tool_use_id"]) ?? ClaudeCodePermissionRequest.Str(input?["tool_use_id"]),
            ClaudeCodePermissionRequest.Str(input?["tool_name"]) ?? "", input?["tool_input"], ClaudeCodePermissionRequest.Str(input?["cwd"]));
    }
}

/// <summary>Records the files one run of the CLI changes with its own tools in the turn's checkpoint. Thread-safe.</summary>
/// <param name="recorder">The turn the changes belong to.</param>
/// <param name="workspace">The folder the CLI works in, as Windows sees it.</param>
/// <param name="mapPath">Paths as Claude Code writes them → as Windows sees them (the CLI inside WSL); null = as they are.</param>
public sealed class ClaudeCodeCheckpoints(TurnRecorder recorder, string workspace, Func<string, string>? mapPath = null)
{
    private sealed record Call(string Tool, string Folder, ShellSnapshot? Before, long KeptAt)
    {
        /// <summary>A permission question about it waits for its answer: it hasn't run.</summary>
        public bool Waiting { get; init; }
        /// <summary>Its call has answered, and the command goes on.</summary>
        public bool InBackground { get; init; }
        public string By => ClaudeCodeTools.VisionName(Tool);
    }

    /// <summary>A question answered sooner than this: nobody edited a file meanwhile.</summary>
    private static readonly TimeSpan JustKept = TimeSpan.FromSeconds(1);

    private readonly Lock _lock = new();
    /// <summary>The calls that began and aren't done, by their tool-use id.</summary>
    private readonly Dictionary<string, Call> _calls = new(StringComparer.Ordinal);

    /// <summary>A call is about to run: keep the files it names, and for a command what git lists.</summary>
    public void Starting(string id, string tool, JsonNode? input, string? folder) =>
        Do(() => Keep(id, tool, input, folder is { Length: > 0 } ? Map(folder) : workspace));

    /// <summary>Claude Code asks whether the call may run: until it may, what changes in its files is somebody else's doing.</summary>
    public void Asked(string id) => Do(() =>
    {
        if (!_calls.TryGetValue(id, out var call)) return;
        if (call.Before is { } before) recorder.Release(before);
        _calls[id] = call with { Waiting = true };
    });

    /// <summary>The answer is yes: it runs as soon as Claude Code hears it.</summary>
    public void Allowed(string id, string tool, JsonNode? input) => Do(() =>
    {
        var known = _calls.GetValueOrDefault(id);
        if (known is null || Stopwatch.GetElapsedTime(known.KeptAt) >= JustKept)
        {
            Keep(id, tool, input, known?.Folder ?? workspace);
            return;
        }
        if (known.Before is { } before) recorder.Resume(before);
        _calls[id] = known with { Waiting = false };
    });

    /// <summary>The answer is no: it never runs.</summary>
    public void Refused(string id) => Do(() =>
    {
        if (_calls.Remove(id, out var call) && call.Before is { } before) recorder.Release(before);
    });

    /// <summary>The call answered: what it changed joins the turn, also when it failed (a command that exits with an error may have
    /// done half its work). Returns the changes found, the files the call names that were looked at to find them (none when the
    /// command goes on: it may still change them), and the folder it ran in, when that is known.</summary>
    /// <param name="tool">The tool, when the main conversation called it (null: one of Claude Code's subagents did).</param>
    /// <param name="result">Its structured result, when there is one.</param>
    public (IReadOnlyList<FileChange> Changes, IReadOnlyList<string> Looked, string? Folder) Finished(string id, string? tool, JsonNode? input,
                                                                                                      JsonNode? result, bool isError)
    {
        IReadOnlyList<string> looked = [];
        string? folder = null;
        var changes = Find(() =>
        {
            if (!_calls.Remove(id, out var call))
            {
                if (!isError && tool is not null) Heard(tool, input, result);
                return [];
            }
            folder = call.Folder;
            if (call.Before is not { } before || (call.Waiting && isError)) return []; // (its question was withdrawn: it never ran)
            if (!call.InBackground && ClaudeCodePermissionRequest.Str(result?["backgroundTaskId"]) is null)
            {
                var found = recorder.AfterShell(before, call.By);
                looked = before.Looked;
                return found;
            }
            _calls[id] = call with { InBackground = true };
            return recorder.AfterShell(before, call.By, stillRunning: true);
        });
        return (changes, looked, folder);
    }

    /// <summary>A command that went on in the background after its call has ended.</summary>
    public IReadOnlyList<FileChange> Ended(string id) => Find(() =>
    {
        if (_calls.GetValueOrDefault(id) is not { InBackground: true } call) return [];
        _calls.Remove(id);
        return call.Before is { } before ? recorder.AfterBackground(before) : [];
    });

    /// <summary>The CLI is gone. Calls it never finished (the turn was stopped) may have changed files all the same.</summary>
    public void Settle() => Do(() =>
    {
        foreach (var call in _calls.Values)
        {
            if (call.Waiting || call.Before is not { } before) continue;
            if (call.InBackground) recorder.AfterBackground(before);
            else recorder.AfterShell(before, call.By);
        }
        _calls.Clear();
    });

    private void Do(Action work) => Find(() =>
    {
        work();
        return [];
    });

    /// <summary>One at a time — and whatever goes wrong with a checkpoint is Vision's affair: Claude Code's work goes on.</summary>
    private IReadOnlyList<FileChange> Find(Func<IReadOnlyList<FileChange>> work)
    {
        lock (_lock)
        {
            try
            {
                return work();
            }
            catch (Exception error)
            {
                DiagnosticLog.Error(DiagnosticCategory.Persistence, $"Claude Code checkpoint: {error.Message}");
                return [];
            }
        }
    }

    private void Keep(string id, string tool, JsonNode? input, string folder)
    {
        if (_calls.Remove(id, out var earlier) && earlier.Before is { } old) recorder.Release(old);
        string? Text(string key) => ClaudeCodePermissionRequest.Str(input?[key]);
        ShellSnapshot? before;
        var background = false;
        if (tool is "Bash" or "PowerShell")
        {
            background = input?["run_in_background"] is JsonValue flag && flag.TryGetValue<bool>(out var on) && on;
            before = recorder.BeforeShell(workspace, new ShellCommandLine(Text("command") ?? "", folder,
                tool == "PowerShell" ? ShellKind.PowerShell : ShellKind.Bash, ClaudeCodeTools.VisionName(tool), background));
        }
        else
        {
            if (PathOf(input) is not { } path) return;
            before = recorder.Hold([Path.Combine(folder, Map(path))], ClaudeCodeTools.VisionName(tool));
        }
        _calls[id] = new Call(tool, folder, before, Stopwatch.GetTimestamp()) { InBackground = background };
    }

    /// <summary>A call nothing was heard of before it was made.</summary>
    private void Heard(string tool, JsonNode? input, JsonNode? result)
    {
        foreach (var change in ClaudeCodeTools.Changes(tool, input, result, Map))
            recorder.Reported(change.Path, ClaudeCodeTools.VisionName(tool), change.Kind == FileChangeKind.Created,
                ClaudeCodePermissionRequest.Str(result?["originalFile"]));
    }

    private static string? PathOf(JsonNode? input) =>
        ClaudeCodePermissionRequest.Str(input?["file_path"]) ?? ClaudeCodePermissionRequest.Str(input?["notebook_path"]);

    private string Map(string path) => mapPath?.Invoke(path) ?? path;
}
