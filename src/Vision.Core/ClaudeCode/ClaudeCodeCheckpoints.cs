using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Vision.Core;

// MARK: - Claude Code's file changes in the turn's checkpoint
//
// Claude Code writes files with its own tools, so the turn's recorder (TurnRecorder) doesn't see them the way it sees Vision's
// file tools. Two moments tell it. A permission question Vision answers yes comes just before the call runs, so what the call is
// about to change is kept then, exactly as for Vision's own tools: the file it writes or edits, or, for a command, the files it
// names and the repository's changed files (as for run_shell_command). A call that ran without asking (Full access accepts edits)
// is recorded from its result afterwards (TurnRecorder.Reported). Either way the changed-files panel lists the file, and the turn
// ends with its "Files changed (N)" row.

/// <summary>Records one Claude Code turn's file changes in the chat's checkpoint slot. Thread-safe: permission questions and the
/// stream are read on different threads.</summary>
public sealed class ClaudeCodeCheckpoints(CheckpointSlot slot, string? workspace, Func<string, string>? mapPath = null)
{
    private readonly Func<string, string> _map = mapPath ?? (p => p);
    /// <summary>Commands allowed and not finished yet, by tool call: what was kept before each ran.</summary>
    private readonly ConcurrentDictionary<string, ShellSnapshot> _commands = new(StringComparer.Ordinal);

    /// <summary>A permission question was answered yes: the call runs next, so what it is about to change is kept as it is now.</summary>
    public void Allowed(ClaudeCodePermissionRequest request)
    {
        if (slot.Current is not { } recorder) return;
        var input = request.Input;
        switch (request.ToolName)
        {
            case "Write" or "Edit" or "MultiEdit" or "NotebookEdit":
                if ((Text(input?["file_path"]) ?? Text(input?["notebook_path"])) is { Length: > 0 } path)
                    recorder.BeforeChange(_map(path), ClaudeCodeTools.VisionName(request.ToolName));
                break;
            case "Bash" or "PowerShell" when workspace is not null && request.ToolUseId is { } id && Text(input?["command"]) is { Length: > 0 } command:
            {
                var kind = request.ToolName == "PowerShell" ? ShellKind.PowerShell : ShellKind.Bash;
                if (recorder.BeforeShell(workspace, ShellTargets.Of(command, kind, workspace)) is { } snapshot) _commands[id] = snapshot;
                break;
            }
        }
    }

    /// <summary>A call finished (<paramref name="reported"/>: the files its result says it wrote). They are recorded in the turn, and a
    /// command's changes are found as for run_shell_command. Returns the changes, for the editor and the chat's file chips.</summary>
    public IReadOnlyList<FileChange> Finished(string toolUseId, string tool, JsonNode? result, IReadOnlyList<FileChange> reported)
    {
        var recorder = slot.Current;
        if (_commands.TryRemove(toolUseId, out var snapshot)) return recorder?.AfterShell(snapshot, RunShellCommandTool.ToolName) ?? [];
        if (recorder is null || reported.Count == 0) return reported;
        var original = Original(tool, result);
        foreach (var change in reported) recorder.Reported(change, ClaudeCodeTools.VisionName(tool), original);
        return reported;
    }

    /// <summary>What the file held before the call, as its result tells it: Edit's and Write's (on an update) <c>originalFile</c>,
    /// MultiEdit's <c>originalFileContents</c>. Null when the result doesn't say.</summary>
    internal static string? Original(string tool, JsonNode? result) => tool switch
    {
        "Edit" or "Write" => Text(result?["originalFile"]),
        "MultiEdit" => Text(result?["originalFileContents"]) ?? Text(result?["originalFile"]),
        _ => null,
    };

    /// <summary>A string value, empty included (an empty file's content).</summary>
    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
