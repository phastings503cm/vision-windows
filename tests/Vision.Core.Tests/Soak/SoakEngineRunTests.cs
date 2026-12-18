using Vision.Core.Tests.Soak;

namespace Vision.Core.Tests;

/// <summary>The soak's scripts played through the real engine, the real OpenAI client and the real tools over a loopback
/// socket: every tool call the server sends is one the tools take (in this machine's shell — PowerShell on Windows, bash
/// elsewhere), every turn ends in an answer, and the PTY script's reads and stops find the process their turn started. A few
/// turns of what the soak runs for a quarter of an hour, in every core run.</summary>
public sealed class SoakEngineRunTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-soak-engine");

    public void Dispose() => _root.Dispose();

    private const string Tail = ": check the workspace, run what is needed, and report.";

    /// <summary>A chat's folder as the soak makes it: an empty soak/ folder and 400 lines of notes.</summary>
    private string Workspace(string name)
    {
        var folder = _root[name];
        Directory.CreateDirectory(Path.Combine(folder, "soak"));
        File.WriteAllText(Path.Combine(folder, "notes.txt"),
            string.Join("\n", Enumerable.Range(1, 400).Select(n => $"note line {n}: the quick brown fox jumps over the lazy dog")));
        return folder;
    }

    private static Engine MakeEngine(SoakModelServer server, ToolRegistry registry, string workspace, AgentShell shell) =>
        new(new OpenAiClient(new ProviderProfile(ProviderKind.OpenAICompat, "soak", server.BaseUrl, "soak-model")), registry, "system",
            new EngineConfig("soak-model") { Shell = shell, MaxIterations = 12, ToolTimeout = TimeSpan.FromSeconds(60) },
            workspace, new PermissionPolicy(PermissionPreset.WorkspaceWrite, workspace), Gates.Allow);

    [Fact]
    public async Task TheMixedScriptsToolCallsRunInTheRealTools()
    {
        var shell = AgentShell.Default;
        using var server = new SoakModelServer(SoakFaults.None, SoakScript.Mixed, tokensPerSecond: 0, shell: shell.Kind);
        server.Start();
        var workspace = Workspace("mixed");
        var engine = MakeEngine(server, ToolRegistry.Standard(shell: shell), workspace, shell);
        // Three turns with tool rounds in them.
        var prompts = Enumerable.Range(0, 200).Select(n => $"Turn {n} of chat 3{Tail}").Where(p => SoakScripts.Fnv(p) % 5 >= 2).Take(3).ToList();

        var history = new List<LlmMessage>();
        var finished = new List<EngineEvent.ToolFinished>();
        foreach (var prompt in prompts)
        {
            var events = new EventRecorder();
            var result = await engine.RunAsync(history, prompt, sink: events.Record);
            history = [.. result.Messages];
            Assert.False(result.HitIterationLimit);
            Assert.False(string.IsNullOrWhiteSpace(result.FinalText));
            finished.AddRange(events.Of<EngineEvent.ToolFinished>());
        }

        Assert.All(finished, f => Assert.True(f.Ok, $"{f.Name} failed: {f.Summary}\n{f.Output}"));
        var stats = server.Stats;
        Assert.Equal(stats.ToolCallsSent, finished.Count);
        Assert.Equal(prompts.Count, stats.AnswersSent);
        if (finished.Any(f => f.Name == "write_file")) Assert.NotEmpty(Directory.GetFiles(Path.Combine(workspace, "soak"), "out-*.txt"));
    }

    [Fact]
    public async Task ThePtyScriptReadsAndStopsTheProcessItsTurnStarted()
    {
        var shell = AgentShell.Default;
        using var server = new SoakModelServer(SoakFaults.None, SoakScript.Pty, tokensPerSecond: 0, shell: shell.Kind);
        server.Start();
        var manager = new ProcessManager();
        var workspace = Workspace("pty");
        var engine = MakeEngine(server, new ToolRegistry([.. ToolRegistry.Standard(shell: shell).Tools, .. ProcessTools.All(manager)]),
                                workspace, shell);
        // A server that is read and then stopped, and a program that ignores the polite stop.
        string Prompt(ulong plan) => Enumerable.Range(1, 400).Select(n => $"Turn {n} of chat 1{Tail}").First(p => (SoakScripts.Fnv(p) >> 11) % 5 == plan);
        try
        {
            var history = new List<LlmMessage>();
            foreach (var prompt in new[] { Prompt(2), Prompt(4) })
            {
                var events = new EventRecorder();
                var result = await engine.RunAsync(history, prompt, sink: events.Record);
                history = [.. result.Messages];
                Assert.False(string.IsNullOrWhiteSpace(result.FinalText));
                Assert.All(events.Of<EngineEvent.ToolFinished>(), f => Assert.True(f.Ok, $"{f.Name} failed: {f.Summary}\n{f.Output}"));
            }

            // "Started pN" in the real result was found: the read and both stops went to the process, not to process_list.
            var stats = server.Stats;
            Assert.Equal(2, stats.ProcessStarts);
            Assert.Equal(1, stats.ProcessReads);
            Assert.Equal(2, stats.ProcessStops);
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (manager.All().Any(p => p.IsRunning) && DateTime.UtcNow < deadline) await Task.Delay(100);
            Assert.DoesNotContain(manager.All(), p => p.IsRunning);
        }
        finally
        {
            manager.StopAll();
        }
    }
}
