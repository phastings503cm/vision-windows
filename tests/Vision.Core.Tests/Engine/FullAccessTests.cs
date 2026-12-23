namespace Vision.Core.Tests;

/// <summary>Ported from FullAccessTests.swift (Vision for macOS 0.24): under full access no tool's question reaches the user —
/// not the shell, a write anywhere, a plugin command, a tool that asks before it acts (MCP, the model server, ElevenLabs,
/// Meshy, the browser) — in the chat or in a subagent it starts. The other presets still ask.</summary>
public sealed class FullAccessTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-full-access");

    public void Dispose() => _root.Dispose();

    /// <summary>A tool that asks the user before it does anything, the way plugins, MCP tools, the model server, the paid
    /// integrations and the browser do: it answers with whether it was allowed.</summary>
    private sealed class AskingTool : IToolExecutor
    {
        public const string ToolName = "asking";
        public string Name => ToolName;
        public ToolSpec Spec { get; } = new(ToolName, "asks first", """{"type":"object","properties":{}}""");

        public async Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
        {
            var allowed = await context.RequestPermission("ask-1", ToolName, "May I?");
            return allowed ? "allowed" : "Error: denied";
        }
    }

    /// <summary>Stands in for run_shell_command (the engine gates it by name) without starting a shell.</summary>
    private sealed class FakeShell : IToolExecutor
    {
        public int Runs;
        public string Name => RunShellCommandTool.ToolName;
        public ToolSpec Spec { get; } = new(RunShellCommandTool.ToolName, "shell", """{"type":"object","properties":{"command":{"type":"string"}}}""");

        public Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Runs);
            return Task.FromResult<ToolResult>("ran");
        }
    }

    /// <summary>Counts the questions that reach the user, and answers no to each.</summary>
    private sealed class GateLog
    {
        private int _count;
        public int Asked => Volatile.Read(ref _count);

        private bool Ask()
        {
            Interlocked.Increment(ref _count);
            return false;
        }

        public PermissionGate Gate => (_, _, _) => Task.FromResult(Ask());
    }

    private async Task<RunResult> Run(IReadOnlyList<ToolCall> calls, PermissionPreset preset, GateLog gate, ToolRegistry? registry = null)
    {
        var client = new ScriptedClient(Turn.Calling([.. calls]), new Turn("done"));
        var engine = new Engine(client, registry ?? new ToolRegistry([new AskingTool()]), "system",
            new EngineConfig("test") { MaxIterations = 5, ToolTimeout = TimeSpan.FromSeconds(30) },
            _root.Path, new PermissionPolicy(preset, _root.Path), gate.Gate);
        return await engine.RunAsync([], "go");
    }

    private static List<string> ToolOutputs(RunResult result) =>
        result.Messages.Where(m => m.Role == MessageRole.Tool).Select(m => m.Content ?? "").ToList();

    /// <summary>A tool's own question never reaches the user under full access: it is answered yes.</summary>
    [Fact]
    public async Task ToolQuestionsAreAnsweredYesUnderFullAccess()
    {
        var gate = new GateLog();
        var result = await Run([new ToolCall("c1", AskingTool.ToolName, "{}")], PermissionPreset.FullAccess, gate);
        Assert.Equal(0, gate.Asked); // full access must never put a question in front of the user
        Assert.Equal(["allowed"], ToolOutputs(result));
        Assert.Equal(0, result.DeniedCount);
    }

    /// <summary>The same tool still asks under the other presets.</summary>
    [Theory]
    [InlineData(PermissionPreset.WorkspaceWrite)]
    [InlineData(PermissionPreset.Plan)]
    public async Task ToolQuestionsStillAskOutsideFullAccess(PermissionPreset preset)
    {
        var gate = new GateLog();
        var result = await Run([new ToolCall("c1", AskingTool.ToolName, "{}")], preset, gate);
        Assert.Equal(1, gate.Asked);
        Assert.Equal(["Error: denied"], ToolOutputs(result));
    }

    /// <summary>Commands and writes anywhere go ahead without a question under full access — the ones that ask under workspace
    /// write (a mutating command, a write outside the project) included.</summary>
    [Fact]
    public async Task ShellAndWritesNeverAskUnderFullAccess()
    {
        var gate = new GateLog();
        using var elsewhere = new TempDirectory("vision-full-access-out");
        var outside = elsewhere["out.txt"];
        var write = new ToolCall("w1", WriteFileTool.ToolName,
            System.Text.Json.JsonSerializer.Serialize(new { file_path = outside, content = "hi" }));
        var shell = new FakeShell();
        var command = new ToolCall("s1", RunShellCommandTool.ToolName, """{"command":"mkdir sub && echo ok > sub/out.txt"}""");
        await Run([write, command], PermissionPreset.FullAccess, gate, new ToolRegistry([new WriteFileTool(), shell]));
        Assert.Equal(0, gate.Asked);
        Assert.Equal("hi", File.ReadAllText(outside));
        Assert.Equal(1, shell.Runs);

        // Under workspace write the same two calls each ask (and, refused, neither runs).
        var asking = new GateLog();
        var refusedShell = new FakeShell();
        File.Delete(outside);
        await Run([write, command], PermissionPreset.WorkspaceWrite, asking, new ToolRegistry([new WriteFileTool(), refusedShell]));
        Assert.Equal(2, asking.Asked);
        Assert.False(File.Exists(outside));
        Assert.Equal(0, refusedShell.Runs);
    }

    /// <summary>A plugin command (which asks before every run by default) runs without asking under full access.</summary>
    [Fact]
    public async Task PluginCommandsDoNotAskUnderFullAccess()
    {
        var gate = new GateLog();
        var tool = new PluginTool("demo", new PluginToolSpec("say_hi", "says hi", null, "echo hi-from-plugin"));
        var result = await Run([new ToolCall("p1", "say_hi", "{}")], PermissionPreset.FullAccess, gate, new ToolRegistry([tool]));
        Assert.Equal(0, gate.Asked);
        var outputs = string.Join("", ToolOutputs(result));
        Assert.Contains("hi-from-plugin", outputs);
    }

    /// <summary>A subagent inherits the gate: its tools' questions don't reach the user under full access either.</summary>
    [Fact]
    public async Task SubagentsDoNotAskUnderFullAccess()
    {
        var gate = new GateLog();
        var client = new ScriptedClient(
            Turn.Calling(new ToolCall("a1", AgentTool.ToolName, """{"description":"look","prompt":"ask, then report"}""")),
            Turn.Calling(new ToolCall("s1", AskingTool.ToolName, "{}")), // the subagent's tool call
            new Turn("sub report: allowed"),
            new Turn("done"));
        var engine = new Engine(client, new ToolRegistry([new AgentTool(), new AskingTool()]), "system",
            new EngineConfig("test") { MaxIterations = 5, ToolTimeout = TimeSpan.FromSeconds(30) },
            _root.Path, new PermissionPolicy(PermissionPreset.FullAccess, _root.Path), gate.Gate);
        var result = await engine.RunAsync([], "go");
        Assert.Equal(0, gate.Asked);
        Assert.Contains(result.Messages, m => m.Role == MessageRole.Tool && m.Content?.Contains("sub report: allowed") == true);
    }

    [Fact]
    public async Task PolicyGateHelper()
    {
        var gate = new GateLog();
        var full = PermissionPolicy.Gate(gate.Gate, PermissionPreset.FullAccess);
        var asking = PermissionPolicy.Gate(gate.Gate, PermissionPreset.WorkspaceWrite);
        Assert.True(await full("a", "b", "c"));
        Assert.False(await asking("a", "b", "c"));
        Assert.Equal(1, gate.Asked);
        Assert.False(new PermissionPolicy(PermissionPreset.FullAccess, _root.Path).AsksQuestions);
        Assert.True(new PermissionPolicy(PermissionPreset.WorkspaceWrite, _root.Path).AsksQuestions);
        Assert.True(new PermissionPolicy(PermissionPreset.Plan, _root.Path).AsksQuestions);
    }

    /// <summary>Plan mode's refusals are denials, not questions: full access answering yes doesn't reach them (and they
    /// still apply under the plan preset).</summary>
    [Fact]
    public void PlanRefusalsStayRefusals() =>
        Assert.Equal(PermissionVerdict.Deny, new PermissionPolicy(PermissionPreset.Plan, _root.Path).CheckComputer(ComputerAccess.Control).Verdict);
}
