namespace Vision.Core.Tests.IntegrationTests;

/// <summary>The engine around the integration tools: the watchdog gives meshy_generate_3d its own wait and two minutes more
/// (so the model the user paid for isn't dropped at the default limit), and their rows show what they make, not the first
/// argument in alphabetical order.</summary>
public sealed class IntegrationEngineTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-integration-engine");

    public void Dispose() => _root.Dispose();

    /// <summary>Stands in for meshy_generate_3d: answers after <paramref name="delay"/>.</summary>
    private sealed class SlowMeshy(TimeSpan delay) : IToolExecutor
    {
        public string Name => MeshyGenerate3DTool.ToolName;
        public ToolSpec Spec => new(Name, "slow", "{}");

        public async Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
        {
            await Task.Delay(delay, cancellationToken);
            return "Saved the model.";
        }
    }

    [Fact]
    public async Task TheWatchdogWaitsForMeshyAsLongAsTheCallAsked()
    {
        var call = new ToolCall("c1", MeshyGenerate3DTool.ToolName, """{"prompt":"a chest","timeout_seconds":60}""");
        var client = new ScriptedClient(Turn.Calling(call), new Turn("done"));
        var engine = new Engine(client, new ToolRegistry([new SlowMeshy(TimeSpan.FromSeconds(2))]), "system",
            new EngineConfig("test") { MaxIterations = 5, ToolTimeout = TimeSpan.FromSeconds(1) },
            _root.Path, new PermissionPolicy(PermissionPreset.FullAccess, _root.Path), Gates.Allow);
        var result = await engine.RunAsync([], "make a chest");
        Assert.Equal("Saved the model.", result.Messages[2].Content); // not "tool timed out after 1s"
    }

    [Fact]
    public void TheWatchdogIsTheCallsOwnWaitPlusTwoMinutes()
    {
        var five = TimeSpan.FromMinutes(5);
        Assert.Equal(TimeSpan.FromSeconds(720), MeshyGenerate3DTool.Watchdog("meshy_generate_3d", "{}", five));
        Assert.Equal(TimeSpan.FromSeconds(1_620), MeshyGenerate3DTool.Watchdog("meshy_generate_3d", """{"timeout_seconds":99999}""", five));
        Assert.Equal(TimeSpan.FromHours(1), MeshyGenerate3DTool.Watchdog("meshy_generate_3d", """{"timeout_seconds":60}""", TimeSpan.FromHours(1)));
        Assert.Equal(five, MeshyGenerate3DTool.Watchdog("elevenlabs_speech", """{"timeout_seconds":1500}""", five));
    }

    [Fact]
    public void TheirRowsShowWhatTheyMake()
    {
        Assert.Equal("Welcome to the game!", Engine.Preview(new ToolCall("1", "elevenlabs_speech", """{"text":"Welcome to the game!","model":"eleven_v4"}""")));
        Assert.Equal("list voices", Engine.Preview(new ToolCall("2", "elevenlabs_speech", """{"voices":true}""")));
        Assert.Equal("a red fox", Engine.Preview(new ToolCall("3", "meshy_generate_3d", """{"prompt":"a red fox","ai_model":"latest"}""")));
        Assert.Equal("sketch.png", Engine.Preview(new ToolCall("4", "meshy_generate_3d", """{"image":"sketch.png","ai_model":"latest"}""")));
        Assert.Equal("task old-1", Engine.Preview(new ToolCall("5", "meshy_generate_3d", """{"task_id":"old-1","format":"usdz"}""")));
        Assert.Equal("3D model", Engine.Preview(new ToolCall("6", "meshy_generate_3d", "{}")));
    }
}
