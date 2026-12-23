using System.IO;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>"Allow subagents" per provider as the app keeps it and says it (Vision for macOS 0.26: ProviderSubagentsTests.swift):
/// settings from before behave as they did, a no is remembered, the card says where subagents run, and a chat whose models allow
/// none isn't offered the subagent tools at all. Secrets stay in memory; settings, chats and the log go to a temporary folder.</summary>
[Collection(GuardianSerial.Name)]
public sealed class ProviderSubagentsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-subagents-{Guid.NewGuid():N}");
    private readonly bool _memoryOnly = SecretStore.UseMemoryOnly;
    private readonly FakeModelServer _server = new();
    private readonly string _tag = Guid.NewGuid().ToString("N")[..8];

    public ProviderSubagentsTests()
    {
        Directory.CreateDirectory(_dir);
        SecretStore.UseMemoryOnly = true;
        _server.Reset((_, _) => new FakeReply.Text("Done."));
    }

    public void Dispose()
    {
        SecretStore.UseMemoryOnly = _memoryOnly;
        FailoverClient.ForgetShared();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string SettingsPath => Path.Combine(_dir, "settings.json");

    private ProviderProfile Route(string name, string baseUrl = "http://stub.test/v1", string model = "stub-model") =>
        new(ProviderKind.OpenAICompat, $"{name} {_tag}", baseUrl, model);

    private AppConfig Config(params ProviderProfile[] routes)
    {
        var config = new AppConfig(SettingsPath);
        config.Providers.Clear();
        foreach (var route in routes) config.Store(route);
        config.ActiveRoute = routes.FirstOrDefault()?.RouteId;
        config.Preset = PermissionPreset.FullAccess.RawValue();
        config.ComputerToolsEnabled = false;
        config.MemoryEnabled = false;
        return config;
    }

    private AgentHost Host(AppConfig config) =>
        // Folders are handed to the constructor, which reads them: an object initializer would run after it.
        new(config, new ConversationLog(Path.Combine(_dir, "log")), Dispatcher.CurrentDispatcher,
            queueFile: Path.Combine(_dir, "task-queue.json"),
            skillLocations: new SkillLocations(_dir, Path.Combine(_dir, "support")),
            vault: new CredentialVault(Path.Combine(_dir, "vault"), new MemoryBlobStore()),
            memory: new MemoryStore(Path.Combine(_dir, "memory")))
        {
            HttpHandlerForTesting = _server,
            RetryPolicy = new RetryPolicy { Delay = _ => TimeSpan.FromMilliseconds(20) },
        };

    // MARK: Settings

    [Fact]
    public void RoutesFromBeforeTheSettingBehaveAsTheyDid()
    {
        var primary = Route("Spark");
        var other = Route("Bedrock", "https://bedrock.example/v1");
        var worker = Route("Spare", "http://10.0.0.9:8000/v1");
        worker.SubagentWorker = true;
        var c = Config(primary, other, worker);
        Assert.True(c.AllowsSubagents(c.Providers[0]));   // the primary runs its own subagents, as it always did
        Assert.False(c.AllowsSubagents(c.Providers[1]));  // another route takes none
        Assert.True(c.AllowsSubagents(c.Providers[2]));   // a worker stays one
        Assert.Equal(4, c.SubagentLimit(c.Providers[0]));
        Assert.Equal(2, c.SubagentLimit(c.Providers[2]));
    }

    [Fact]
    public void ANoIsRememberedAcrossARestart()
    {
        var c = Config(Route("Spark"), Route("Other", "http://10.0.0.9:8000/v1"));
        c.SetSubagentWorker(c.Providers[0].RouteId, false);
        c.SetSubagentParallel(c.Providers[1].RouteId, 3);
        c.SetSubagentModel(c.Providers[1].RouteId, "small");
        c.SaveNow();
        var again = new AppConfig(SettingsPath);
        var spark = again.Providers.First(p => p.Name == $"Spark {_tag}");
        Assert.False(spark.SubagentChoice());
        Assert.False(again.AllowsSubagents(spark));
        var other = again.Providers.First(p => p.Name == $"Other {_tag}");
        Assert.Equal((3, "small"), (other.SubagentParallel ?? 0, other.SubagentModel));
    }

    [Fact]
    public void AProviderTheUserSaidNoToStaysOffSubagentsWhoeverLeads()
    {
        var c = Config(Route("Spark"), Route("Other", "http://10.0.0.9:8000/v1"));
        c.SetSubagentWorker(c.Providers[1].RouteId, false);
        c.MakePrimary(c.Providers[1].RouteId);
        Assert.False(c.AllowsSubagents(c.Providers[1]));
        Assert.False(c.AllowsSubagents(c.Providers[0])); // the old primary, nobody decided: it no longer leads
    }

    [Fact]
    public void AModelForSubagentsIsKeptOnlyWhenItIsAnotherOne()
    {
        var c = Config(Route("Spark"));
        var id = c.Providers[0].RouteId;
        c.SetSubagentModel(id, "stub-model");
        Assert.Null(c.Providers[0].SubagentModel);
        c.SetSubagentModel(id, "  small ");
        Assert.Equal("small", c.Providers[0].SubagentModel);
        c.SetSubagentModel(id, "");
        Assert.Null(c.Providers[0].SubagentModel);
    }

    // MARK: Where they run, in words

    [Fact]
    public void TheCardSaysWhereSubagentsRunWithASingleProviderToo() => UiThread.Run(() =>
    {
        var host = Host(Config(Route("Spark")));
        var summary = host.PrimarySubagentSummary()!;
        Assert.Equal($"Subagents run on Spark {_tag}, next to the chat, up to 4 at a time", summary.Headline);
        Assert.Null(summary.Detail); // one model: nothing else to tick
        Assert.Null(summary.Offer);
        Assert.Null(summary.Cost);   // its own server: no plan or bill

        host.Config.SetSubagentModel(host.Config.Providers[0].RouteId, "stub-small");
        Assert.Equal($"Subagents run on Spark {_tag} with stub-small, next to the chat, up to 4 at a time", host.PrimarySubagentSummary()!.Headline);

        host.Config.SetSubagentWorker(host.Config.Providers[0].RouteId, false);
        var off = host.PrimarySubagentSummary()!;
        Assert.Equal("Subagents are off", off.Headline);
        Assert.Equal(host.Config.Providers[0].RouteId, off.Offer?.RouteId);
        Assert.Contains("The chat does everything itself.", off.Detail);
        return Task.CompletedTask;
    });

    [Fact]
    public void TheCardCountsTheOthersAndThePrimaryAsOverflow() => UiThread.Run(() =>
    {
        var other = Route("Bedrock", "https://bedrock-runtime.us-east-1.amazonaws.com");
        other.Kind = ProviderKind.Bedrock;
        other.SubagentWorker = true;
        var host = Host(Config(Route("Spark"), other));
        var summary = host.PrimarySubagentSummary()!;
        Assert.Equal($"Spark {_tag} leads · subagents run on 1 other model first, up to 6 at a time", summary.Headline);
        Assert.Equal($"Subagents on Bedrock {_tag} are billed to your AWS account: more at once, a faster bill.", summary.Cost);
        host.Config.SubagentsUsePrimary = false;
        Assert.Equal($"Spark {_tag} leads · subagents run on 1 other model, up to 2 at a time", host.PrimarySubagentSummary()!.Headline);
        return Task.CompletedTask;
    });

    // MARK: Off means off

    [Fact]
    public void WithNoModelAllowingThemTheChatIsntOfferedSubagents() => UiThread.Run(async () =>
    {
        var config = Config(Route("Spark"));
        config.SetSubagentWorker(config.Providers[0].RouteId, false);
        var host = Host(config);
        var project = Path.Combine(_dir, "project");
        Directory.CreateDirectory(project);
        var vm = host.NewSession(project);
        // (A chat's turns carry its tools; a naming request, should one go out, carries none.)
        List<SeenRequest> Turns() => _server.Seen.Where(r => r.Tools.Count > 0).ToList();
        host.Send("hi", vm.Id);
        for (var i = 0; i < 1500 && (vm.Running || Turns().Count == 0); i++) await Task.Delay(10);
        var request = Assert.Single(Turns());
        foreach (var tool in AgentHost.SubagentTools) Assert.DoesNotContain(tool, request.Tools);
        var system = request.Messages.First(m => m.Role == "system").Content ?? "";
        Assert.DoesNotContain("hand it to a subagent with `agent`", system);
        Assert.Contains("Background work: Long-running programs", system);
        Assert.Equal("off", host.SubagentStatus(vm));

        // Allowed again: the next turn has them.
        config.SetSubagentWorker(config.Providers[0].RouteId, true);
        host.Send("again", vm.Id);
        for (var i = 0; i < 1500 && (vm.Running || Turns().Count < 2); i++) await Task.Delay(10);
        Assert.Contains(AgentTool.ToolName, Turns()[1].Tools);
        Assert.Contains(DelegateTool.ToolName, Turns()[1].Tools);
        Assert.StartsWith("on ", host.SubagentStatus(vm));
    });

    [Fact]
    public void ThePromptWithoutSubagentsKeepsBackgroundWork()
    {
        var without = AgentHost.WithoutSubagents(AgentHost.DefaultSystemPrompt);
        Assert.DoesNotContain("`delegate`", without);
        Assert.Contains("Background work: Long-running programs (dev servers, game engines, REPLs) go in `process_start`.", without);
        Assert.Contains("queue_task", without);
        Assert.Contains(AgentHost.ParallelWork, AgentHost.DefaultSystemPrompt);
        Assert.Contains("Only one subagent works at a time here", AgentHost.OneSubagentAtATime);
    }
}
