using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Vision.Core;

namespace Vision.Core.Tests.Soak;

// MARK: - What the soak's model says
//
// SoakModelServer answers from the request alone, the same way every time: the last user message picks the turn (an FNV-1a
// hash of its text), the assistant messages after it say how far into the turn the chat is, and a small xorshift generator
// turns that into words and tool calls. Ported byte for byte from Vision for macOS (SoakModelServer.swift), so the same prompt
// gets the same turn on both platforms. Only the shell commands differ: the default agent shell on Windows is PowerShell.

/// <summary>Which script the server plays.</summary>
public enum SoakScript
{
    /// <summary>0 to 4 rounds of real tools per turn (shell commands, file reads and writes), then an answer.</summary>
    Mixed,
    /// <summary>The background-process tools: process_start, process_read, process_stop and process_list.</summary>
    Pty,
}

/// <summary>What the server read from a chat request.</summary>
/// <param name="HasTools">The request offered tools (a chat's own turn; naming and summaries offer none).</param>
/// <param name="LastUser">The last user message's text (its parts' text joined with "\n").</param>
/// <param name="RoundsThisTurn">Assistant messages after the last user message: the tool rounds so far.</param>
/// <param name="StartedProcess">The newest background process this turn started ("Started p12 (pid …)" in a tool result).</param>
public sealed record SoakSeen(bool HasTools, string LastRole, string LastUser, int RoundsThisTurn, string? StartedProcess)
{
    public static SoakSeen Nothing { get; } = new(false, "", "", 0, null);
}

/// <summary>One tool call of the script.</summary>
public sealed record SoakCall(string Name, JsonObject Arguments)
{
    public string? Description => Arguments["description"]?.GetValue<string>();
}

/// <summary>The commands the scripts run, in one shell's language.</summary>
public sealed record SoakCommands(string BigOutput, Func<int, string> List, string Wait, string Count, string Watcher, string ShortJob,
                                  string Build, string Check, string Server, string FailsFast, string Stubborn)
{
    /// <summary>The Mac's own commands (bash, and the shell elsewhere off Windows).</summary>
    public static SoakCommands Bash { get; } = new(
        BigOutput: "head -c 150000 /dev/urandom | base64",
        List: slot => $"echo soak-{slot} && ls -la",
        Wait: "sleep 1 && echo slept",
        Count: "cat notes.txt | wc -l && date",
        Watcher: "while :; do echo tick; sleep 5; done",
        ShortJob: "sleep 2; echo done",
        Build: "for i in 1 2 3 4 5 6; do echo \"[$i/6] compiling module$i.swift\"; sleep 0.4; done; echo \"build ok\"",
        Check: "echo checked && ls",
        Server: "while true; do echo serving; sleep 1; done",
        FailsFast: "echo quick; exit 3",
        // Ignores TERM, so process_stop has to follow up with KILL.
        Stubborn: "trap '' TERM; while :; do echo stubborn; sleep 1; done");

    /// <summary>The same work in PowerShell, the default agent shell on Windows. ';' rather than '&&', which Windows PowerShell
    /// 5.1 doesn't have.</summary>
    public static SoakCommands PowerShell { get; } = new(
        // ~200 KB of base64, like the Mac's.
        BigOutput: "$b = [byte[]]::new(150000); [Random]::new().NextBytes($b); [Convert]::ToBase64String($b, 'InsertLineBreaks')",
        List: slot => $"Write-Output soak-{slot}; Get-ChildItem -Force",
        Wait: "Start-Sleep -Seconds 1; Write-Output slept",
        Count: "(Get-Content notes.txt).Count; Get-Date",
        Watcher: "while ($true) { Write-Output tick; Start-Sleep -Seconds 5 }",
        ShortJob: "Start-Sleep -Seconds 2; Write-Output done",
        Build: """foreach ($i in 1..6) { Write-Output "[$i/6] compiling module$i.cs"; Start-Sleep -Milliseconds 400 }; Write-Output 'build ok'""",
        Check: "Write-Output checked; Get-ChildItem",
        Server: "while ($true) { Write-Output serving; Start-Sleep -Seconds 1 }",
        FailsFast: "Write-Output quick; exit 3",
        // Ctrl+C read as a key: process_stop's Ctrl+C is ignored, so it has to end the tree after its grace period (the
        // Windows counterpart of the Mac's ignored TERM).
        Stubborn: "[Console]::TreatControlCAsInput = $true; while ($true) { Write-Output stubborn; Start-Sleep -Seconds 1 }");

    /// <summary>The commands for <paramref name="shell"/>: PowerShell's for PowerShell, bash's otherwise.</summary>
    public static SoakCommands For(ShellKind shell) => shell == ShellKind.PowerShell ? PowerShell : Bash;
}

/// <summary>The scripts themselves (see the file comment).</summary>
public static class SoakScripts
{
    /// <summary>The words every streamed text is made of.</summary>
    public static readonly IReadOnlyList<string> Words =
    [
        "the", "agent", "checked", "workspace", "files", "and", "found", "everything",
        "in", "order", "build", "passes", "tests", "green", "next", "step", "is", "to",
        "refactor", "module", "carefully", "while", "keeping", "behaviour", "stable",
        "notes", "updated", "summary", "follows", "below", "done",
    ];

    /// <summary>The golden ratio's 64-bit constant: each round of a turn gets its own seed.</summary>
    public const ulong RoundStep = 0x9E3779B97F4A7C15;

    private static readonly Regex StartedPattern = new("Started (p[0-9]+)", RegexOptions.CultureInvariant);

    /// <summary>A small stable hash (FNV-1a, 64-bit, over the text's UTF-8): stable across runs and platforms.</summary>
    public static ulong Fnv(string text)
    {
        var hash = 0xcbf29ce484222325UL;
        foreach (var b in Encoding.UTF8.GetBytes(text)) hash = unchecked((hash ^ b) * 0x100000001b3UL);
        return hash;
    }

    /// <summary>The seed of round <paramref name="round"/> of the turn whose seed is <paramref name="turnSeed"/>.</summary>
    public static ulong RequestSeed(ulong turnSeed, int round) => unchecked(turnSeed + (ulong)round * RoundStep);

    /// <summary><paramref name="tokens"/> words from <see cref="Words"/>, picked by xorshift from <paramref name="seed"/>: each
    /// ends with a space, every seventeenth with ".\n\n".</summary>
    public static List<string> Text(int tokens, ulong seed)
    {
        var output = new List<string>(tokens);
        var x = seed | 1;
        for (var i = 0; i < tokens; i++)
        {
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            var word = Words[(int)(x % (ulong)Words.Count)];
            output.Add(i % 17 == 16 ? word + ".\n\n" : word + " ");
        }
        return output;
    }

    /// <summary>What a chat request says (see <see cref="SoakSeen"/>); <see cref="SoakSeen.Nothing"/> for a body that isn't a JSON
    /// object.</summary>
    public static SoakSeen Look(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return SoakSeen.Nothing;
            var hasTools = root.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array && tools.GetArrayLength() > 0;
            var messages = root.TryGetProperty("messages", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().ToList()
                : [];
            var lastRole = messages.Count > 0 ? Role(messages[^1]) : "";
            var lastUser = "";
            var rounds = 0;
            string? started = null;
            var lastUserIndex = messages.FindLastIndex(m => Role(m) == "user");
            if (lastUserIndex >= 0)
            {
                lastUser = TextOf(messages[lastUserIndex]);
                foreach (var message in messages.Skip(lastUserIndex + 1))
                {
                    var role = Role(message);
                    if (role == "assistant") rounds++;
                    if (role != "tool") continue;
                    if (message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String
                        && StartedPattern.Match(content.GetString()!) is { Success: true } match)
                        started = match.Groups[1].Value;
                }
            }
            return new SoakSeen(hasTools, lastRole, lastUser, rounds, started);
        }
        catch (JsonException)
        {
            return SoakSeen.Nothing;
        }
    }

    private static string Role(JsonElement message) =>
        message.ValueKind == JsonValueKind.Object && message.TryGetProperty("role", out var role) && role.ValueKind == JsonValueKind.String
            ? role.GetString()!
            : "";

    /// <summary>A message's text: its string content, or its parts' text joined with "\n".</summary>
    private static string TextOf(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content)) return "";
        if (content.ValueKind == JsonValueKind.String) return content.GetString()!;
        if (content.ValueKind != JsonValueKind.Array) return "";
        return string.Join("\n", content.EnumerateArray()
            .Where(p => p.ValueKind == JsonValueKind.Object && p.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
            .Select(p => p.GetProperty("text").GetString()));
    }

    /// <summary>The mixed script's tool call for round <paramref name="round"/> of a turn; <c>Big</c> when it is the tool that
    /// prints ~200 KB (picked at <paramref name="rateBigToolOutput"/>).</summary>
    public static (SoakCall Call, bool Big) ToolCall(int round, ulong seed, double rateBigToolOutput, SoakCommands commands)
    {
        var pick = (int)((seed >> 8) % 100);
        var slot = (int)(seed % 20);
        if ((int)((seed >> 20) % 1000) / 1000.0 < rateBigToolOutput)
            return (Shell(commands.BigOutput, "big output"), true);
        var call = ((pick + round * 37) % 100) switch
        {
            < 25 => Shell(commands.List(slot), "list"),
            < 40 => Shell(commands.Wait, "wait"),
            < 50 => Shell(commands.Count, "count"),
            < 68 => new SoakCall("write_file", new JsonObject
            {
                ["file_path"] = $"soak/out-{slot}.txt",
                ["content"] = string.Concat(Enumerable.Repeat($"line {slot} of the soak file\n", 60)),
            }),
            < 90 => new SoakCall("read_file", new JsonObject { ["file_path"] = "notes.txt" }),
            _ => new SoakCall("list_directory", new JsonObject { ["path"] = "." }),
        };
        return (call, false);
    }

    /// <summary>Whether a mixed-script reply carries two calls at once (one round in ten).</summary>
    public static bool Parallel(ulong requestSeed) => (requestSeed >> 40) % 10 == 0;

    /// <summary>The PTY script: the tool calls of one turn, in order. The id a read or a stop needs comes from the turn's own
    /// process_start result; when the start was refused (the chat's or the app's process limit) they fall back to process_list.</summary>
    public static List<SoakCall> PtyPlan(SoakSeen seen, ulong seed, SoakCommands commands)
    {
        var chat = NumberAfter("of chat ", seen.LastUser) ?? 0;
        var turn = NumberAfter("Turn ", seen.LastUser) ?? 1;
        var id = seen.StartedProcess;
        SoakCall List() => new("process_list", new JsonObject());
        SoakCall Read(string until, int timeout) =>
            id is null ? List() : new SoakCall("process_read", new JsonObject { ["id"] = id, ["until"] = until, ["timeout"] = timeout });
        SoakCall Stop() => id is null ? List() : new SoakCall("process_stop", new JsonObject { ["id"] = id });
        SoakCall Start(string command, string description) =>
            new("process_start", new JsonObject { ["command"] = command, ["description"] = description });

        // Left running until the end of the run, like a dev server the user asked for.
        if (turn == 0 && chat % 5 == 0) return [Start(commands.Watcher, "watcher"), List()];
        return (seed % 5) switch
        {
            0 => [Start(commands.ShortJob, "short job"), Read("done", 10)],
            1 => [Start(commands.Build, "build"), Read("build ok", 15), Shell(commands.Check, "check")],
            2 => [Start(commands.Server, "server"), Read("serving", 5), Stop()],
            // Exits at once and is never read again: nothing but its console notices it went.
            3 => [Start(commands.FailsFast, "fails fast")],
            _ => [Start(commands.Stubborn, "stubborn"), Stop()],
        };
    }

    /// <summary>The number right after the first <paramref name="marker"/> in <paramref name="text"/>, if there is one.</summary>
    public static int? NumberAfter(string marker, string text)
    {
        var at = text.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0) return null;
        var start = at + marker.Length;
        var end = start;
        while (end < text.Length && char.IsAsciiDigit(text[end])) end++;
        return end > start && int.TryParse(text.AsSpan(start, end - start), out var number) ? number : null;
    }

    private static SoakCall Shell(string command, string description) =>
        new("run_shell_command", new JsonObject { ["command"] = command, ["description"] = description });
}
