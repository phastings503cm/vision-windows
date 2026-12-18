using System.Text;
using System.Text.Json.Nodes;
using Vision.Core.Tests.Soak;

namespace Vision.Core.Tests;

/// <summary>The soak model's script, ported from Vision for macOS's SoakModelServer.swift: the same prompt gets the same turn
/// (FNV-1a over the text, xorshift words), the tool calls are well-formed for the real tools, and the PTY script reads and
/// stops the process its own turn started.</summary>
public sealed class SoakScriptsTests
{
    [Theory]
    [InlineData("", 0xcbf29ce484222325UL)]
    [InlineData("a", 0xaf63dc4c8601ec8cUL)]
    [InlineData("foobar", 0x85944171f73967e8UL)]
    public void FnvIsTheStandardSixtyFourBitHash(string text, ulong expected) => Assert.Equal(expected, SoakScripts.Fnv(text));

    [Fact]
    public void EachRoundOfATurnHasItsOwnSeed()
    {
        var turn = SoakScripts.Fnv("Turn 3 of chat 1: check the workspace, run what is needed, and report.");
        Assert.Equal(turn, SoakScripts.RequestSeed(turn, 0));
        Assert.Equal(unchecked(turn + 2 * SoakScripts.RoundStep), SoakScripts.RequestSeed(turn, 2));
    }

    [Fact]
    public void TextIsWordsFromTheListWithASentenceBreakEverySeventeen()
    {
        var tokens = SoakScripts.Text(40, 12345);
        Assert.Equal(40, tokens.Count);
        for (var i = 0; i < tokens.Count; i++)
        {
            var ending = i % 17 == 16 ? ".\n\n" : " ";
            Assert.EndsWith(ending, tokens[i]);
            Assert.Contains(tokens[i][..^ending.Length], SoakScripts.Words);
        }
        // The same seed, the same words; another seed, other words.
        Assert.Equal(tokens, SoakScripts.Text(40, 12345));
        Assert.NotEqual(tokens, SoakScripts.Text(40, 54321));
    }

    private static byte[] Request(bool tools, params (string Role, JsonNode Content)[] messages)
    {
        var body = new JsonObject
        {
            ["model"] = "soak-model",
            ["messages"] = new JsonArray(messages.Select(m => (JsonNode)new JsonObject { ["role"] = m.Role, ["content"] = m.Content }).ToArray()),
        };
        if (tools) body["tools"] = new JsonArray(new JsonObject { ["type"] = "function" });
        return Encoding.UTF8.GetBytes(body.ToJsonString());
    }

    [Fact]
    public void ARequestIsReadForItsLastPromptRoundsAndStartedProcess()
    {
        var seen = SoakScripts.Look(Request(true,
            ("system", "be brief"),
            ("user", "earlier prompt"),
            ("assistant", "done"),
            ("user", "Turn 2 of chat 4: check"),
            ("assistant", ""),
            ("tool", "Started p3 (pid 100): sleep 2"),
            ("assistant", ""),
            ("tool", "Started p9 (pid 101): echo quick"),
            ("tool", "no process here")));

        Assert.True(seen.HasTools);
        Assert.Equal("tool", seen.LastRole);
        Assert.Equal("Turn 2 of chat 4: check", seen.LastUser);
        Assert.Equal(2, seen.RoundsThisTurn);
        // The newest start of this turn.
        Assert.Equal("p9", seen.StartedProcess);
    }

    [Fact]
    public void APromptInPartsIsTheirTextJoined()
    {
        var parts = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "first" }, new JsonObject { ["type"] = "image_url" },
                                  new JsonObject { ["type"] = "text", ["text"] = "second" });
        var seen = SoakScripts.Look(Request(false, ("user", parts)));
        Assert.False(seen.HasTools);
        Assert.Equal("first\nsecond", seen.LastUser);
        Assert.Equal(0, seen.RoundsThisTurn);
        Assert.Null(seen.StartedProcess);
    }

    [Fact]
    public void ABodyThatIsNotJsonIsNothing() => Assert.Equal(SoakSeen.Nothing, SoakScripts.Look("nope"u8.ToArray()));

    [Fact]
    public void NumbersAreReadAfterTheirMarker()
    {
        Assert.Equal(12, SoakScripts.NumberAfter("of chat ", "Turn 3 of chat 12: check"));
        Assert.Equal(3, SoakScripts.NumberAfter("Turn ", "Turn 3 of chat 12: check"));
        Assert.Null(SoakScripts.NumberAfter("of chat ", "Turn 3"));
        Assert.Null(SoakScripts.NumberAfter("Turn ", "Turn x"));
    }

    [Fact]
    public void TheMixedScriptCallsTheRealToolsWithTheirOwnArguments()
    {
        var names = new HashSet<string>();
        for (ulong seed = 0; seed < 400; seed++)
        {
            var (call, big) = SoakScripts.ToolCall((int)(seed % 4), seed * 0x9E3779B97F4A7C15UL, 0, SoakCommands.Bash);
            Assert.False(big);
            names.Add(call.Name);
            switch (call.Name)
            {
                case "run_shell_command":
                    Assert.False(string.IsNullOrEmpty(call.Arguments["command"]?.GetValue<string>()));
                    Assert.Contains(call.Description, new[] { "list", "wait", "count" });
                    break;
                case "write_file":
                    Assert.StartsWith("soak/out-", call.Arguments["file_path"]!.GetValue<string>());
                    Assert.Equal(60, call.Arguments["content"]!.GetValue<string>().Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
                    break;
                case "read_file":
                    Assert.Equal("notes.txt", call.Arguments["file_path"]!.GetValue<string>());
                    break;
                case "list_directory":
                    Assert.Equal(".", call.Arguments["path"]!.GetValue<string>());
                    break;
                default:
                    Assert.Fail($"unexpected tool {call.Name}");
                    break;
            }
        }
        Assert.Equal(["list_directory", "read_file", "run_shell_command", "write_file"], names.Order());

        // At a rate of 1 every call is the one that prints ~200 KB.
        var (bigCall, isBig) = SoakScripts.ToolCall(0, 42, 1, SoakCommands.PowerShell);
        Assert.True(isBig);
        Assert.Equal("big output", bigCall.Description);
        Assert.Equal(SoakCommands.PowerShell.BigOutput, bigCall.Arguments["command"]!.GetValue<string>());
    }

    [Fact]
    public void PowerShellCommandsAvoidWhatWindowsPowerShellCannotRun()
    {
        var ps = SoakCommands.PowerShell;
        foreach (var command in new[] { ps.BigOutput, ps.List(3), ps.Wait, ps.Count, ps.Watcher, ps.ShortJob, ps.Build, ps.Check, ps.Server, ps.FailsFast, ps.Stubborn })
            Assert.DoesNotContain("&&", command);
        Assert.Same(SoakCommands.PowerShell, SoakCommands.For(ShellKind.PowerShell));
        Assert.Same(SoakCommands.Bash, SoakCommands.For(ShellKind.Bash));
        Assert.Equal("echo soak-7 && ls -la", SoakCommands.Bash.List(7));
    }

    private static SoakSeen Turn(int turn, int chat, string? started = null) =>
        new(true, "user", $"Turn {turn} of chat {chat}: check the workspace, run what is needed, and report.", 0, started);

    [Fact]
    public void EveryFifthChatLeavesAWatcherRunningOnItsFirstTurn()
    {
        var plan = SoakScripts.PtyPlan(Turn(0, 10), 3, SoakCommands.Bash);
        Assert.Equal(["process_start", "process_list"], plan.Select(c => c.Name));
        Assert.Equal("watcher", plan[0].Description);
        Assert.Equal(SoakCommands.Bash.Watcher, plan[0].Arguments["command"]!.GetValue<string>());

        // Not on a later turn, and not in another chat.
        Assert.NotEqual("watcher", SoakScripts.PtyPlan(Turn(1, 10), 3, SoakCommands.Bash)[0].Description);
        Assert.NotEqual("watcher", SoakScripts.PtyPlan(Turn(0, 11), 3, SoakCommands.Bash)[0].Description);
    }

    [Theory]
    [InlineData(0UL, "short job", new[] { "process_start", "process_read" })]
    [InlineData(1UL, "build", new[] { "process_start", "process_read", "run_shell_command" })]
    [InlineData(2UL, "server", new[] { "process_start", "process_read", "process_stop" })]
    [InlineData(3UL, "fails fast", new[] { "process_start" })]
    [InlineData(4UL, "stubborn", new[] { "process_start", "process_stop" })]
    public void ThePtyPlanUsesTheProcessItsTurnStarted(ulong seed, string description, string[] calls)
    {
        var plan = SoakScripts.PtyPlan(Turn(4, 2, started: "p17"), seed, SoakCommands.PowerShell);
        Assert.Equal(calls, plan.Select(c => c.Name));
        Assert.Equal(description, plan[0].Description);
        foreach (var call in plan.Where(c => c.Name is "process_read" or "process_stop"))
            Assert.Equal("p17", call.Arguments["id"]!.GetValue<string>());
    }

    [Fact]
    public void AReadOrStopWithoutAStartedProcessListsInstead()
    {
        // The start was refused (the chat's limit of 8, or the app's 40): nothing to read or stop.
        var plan = SoakScripts.PtyPlan(Turn(4, 2), 2, SoakCommands.Bash);
        Assert.Equal(["process_start", "process_list", "process_list"], plan.Select(c => c.Name));

        var read = SoakScripts.PtyPlan(Turn(4, 2, "p5"), 0, SoakCommands.Bash)[1];
        Assert.Equal("done", read.Arguments["until"]!.GetValue<string>());
        Assert.Equal(10, read.Arguments["timeout"]!.GetValue<int>());
    }
}
