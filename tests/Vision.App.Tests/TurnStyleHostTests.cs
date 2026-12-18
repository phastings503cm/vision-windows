using System.IO;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>The plan card only for planned work (Vision for macOS TurnStyle, Settings › General › Planning): a question is simply
/// answered, a step list or a goal shows the card, Always plan shows it on every turn and Just talk keeps it for goals and
/// task-list tasks — end to end through AgentHost against a fake model server.</summary>
public sealed class TurnStyleHostTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-turnstyle-{Guid.NewGuid():N}");
    private readonly FakeModelServer _server = new();

    public TurnStyleHostTests()
    {
        Directory.CreateDirectory(_dir);
        _server.Reset((_, _) => new FakeReply.Text("Done."));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private string Project(string name)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private AgentHost MakeHost(TurnStyle style)
    {
        var config = new AppConfig(Path.Combine(_dir, "settings.json"));
        config.Activate(new ProviderProfile(ProviderKind.OpenAICompat, "stub", "http://stub.test/v1", "stub-model"));
        config.Preset = PermissionPreset.FullAccess.RawValue();
        config.ComputerToolsEnabled = false;
        config.BrowserToolsEnabled = false;
        config.TurnStyle = style;
        return new AgentHost(config, new ConversationLog(Path.Combine(_dir, "log")), Dispatcher.CurrentDispatcher,
            queueFile: Path.Combine(_dir, "task-queue.json"),
            skillLocations: new SkillLocations(_dir, Path.Combine(_dir, "support")),
            vault: new CredentialVault(Path.Combine(_dir, "vault"), new MemoryBlobStore()),
            memory: new MemoryStore(Path.Combine(_dir, "memory")))
        {
            HttpHandlerForTesting = _server,
            RetryPolicy = new RetryPolicy { Delay = _ => TimeSpan.FromMilliseconds(50) },
            GoalErrorBackoff = _ => TimeSpan.FromMilliseconds(50),
        };
    }

    private void Run(TurnStyle style, Func<AgentHost, Task> body) => UiThread.Run(async () =>
    {
        var host = MakeHost(style);
        host.AdoptProject(Project("main"));
        try
        {
            await body(host);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    private static async Task WaitUntil(string what, Func<bool> condition, double seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"timed out waiting for: {what}");
            await Task.Delay(10);
        }
    }

    private static string Todos(int count) =>
        "{\"todos\":[" + string.Join(",", Enumerable.Range(1, count).Select(i => $"{{\"content\":\"step {i}\",\"status\":\"{(i == 1 ? "in_progress" : "pending")}\"}}")) + "]}";

    /// <summary>A turn that writes a to-do list of <paramref name="count"/> items, then answers.</summary>
    private void TodoTurn(int count) =>
        _server.Reset((_, n) => n == 1 ? new FakeReply.ToolCall("todo_write", Todos(count)) : new FakeReply.Text("Working through it."));

    [Fact]
    public void AQuestionIsJustAnswered() => Run(TurnStyle.Automatic, async host =>
    {
        var opened = 0;
        host.PlanAppeared += _ => opened++;
        var vm = host.NewSession(Project("main"));
        host.Send("what does this function return?", vm.Id);
        await WaitUntil("answered", () => !vm.Running && _server.Seen.Count == 1);
        Assert.NotNull(vm.TurnPhase); // the phases still ran: they time the turn and feed the Prompts timeline
        Assert.False(vm.TurnPlanned);
        Assert.Equal(0, opened);
    });

    [Fact]
    public void TwoTodosShowThePlanCard() => Run(TurnStyle.Automatic, async host =>
    {
        var opened = 0;
        host.PlanAppeared += _ => opened++;
        TodoTurn(2);
        var vm = host.NewSession(Project("main"));
        host.Send("move the service to port 9000", vm.Id);
        await WaitUntil("planned", () => !vm.Running && _server.Seen.Count == 2);
        Assert.Equal(2, vm.Todos.Count);
        Assert.True(vm.TurnPlanned);
        Assert.Equal(1, opened); // the plan panel opens by itself, once

        // The next turn starts without the card again: a question is simply answered. (Reset forgets the requests seen so far.)
        _server.Reset((_, _) => new FakeReply.Text("Port 9000."));
        host.Send("which port is it on now?", vm.Id);
        await WaitUntil("answered", () => !vm.Running && _server.Seen.Count == 1);
        Assert.False(vm.TurnPlanned);
    });

    [Fact]
    public void OneTodoIsANoteNotAPlan() => Run(TurnStyle.Automatic, async host =>
    {
        var opened = 0;
        host.PlanAppeared += _ => opened++;
        TodoTurn(1);
        var vm = host.NewSession(Project("main"));
        host.Send("fix the typo", vm.Id);
        await WaitUntil("done", () => !vm.Running && _server.Seen.Count == 2);
        Assert.Single(vm.Todos);
        Assert.False(vm.TurnPlanned);
        Assert.Equal(0, opened); // the panel stays shut, and its once-per-chat chance isn't spent
    });

    [Fact]
    public void JustTalkKeepsTheCardAwayButAGoalGetsIt() => Run(TurnStyle.Conversational, async host =>
    {
        var opened = 0;
        host.PlanAppeared += _ => opened++;
        TodoTurn(3);
        var vm = host.NewSession(Project("main"));
        host.Send("refactor the parser", vm.Id);
        await WaitUntil("done", () => !vm.Running && _server.Seen.Count == 2);
        Assert.Equal(3, vm.Todos.Count);
        Assert.False(vm.TurnPlanned);
        Assert.Equal(0, opened);

        _server.Reset((_, _) => new FakeReply.ToolCall("goal_complete", """{"summary":"Done."}"""));
        host.Send("/goal ship the release", vm.Id);
        await WaitUntil("goal done", () => !vm.Running && _server.Seen.Count == 1); // one round: Reset forgot the first turn's two
        Assert.True(vm.TurnPlanned);
    });

    [Fact]
    public void AlwaysPlanShowsItOnEveryTurn() => Run(TurnStyle.AlwaysPlan, async host =>
    {
        var vm = host.NewSession(Project("main"));
        host.Send("what does this function return?", vm.Id);
        await WaitUntil("answered", () => !vm.Running && _server.Seen.Count == 1);
        Assert.True(vm.TurnPlanned);
        Assert.NotNull(vm.TurnPhase);
    });

    [Fact]
    public void ATaskQueueTaskGetsTheCardInJustTalk() => Run(TurnStyle.Conversational, async host =>
    {
        _server.Reset((_, _) => new FakeReply.ToolCall("goal_complete", """{"summary":"Done."}"""));
        var vm = host.NewSession(Project("main"));
        host.QueueAdd(vm.Id, "Update the changelog");
        host.StartQueue(vm.Id);
        await WaitUntil("task done", () => !host.IsQueueRunning(vm.Id), 20);
        Assert.True(vm.TurnPlanned);
    });

    [Fact]
    public void ThePlanningSettingIsKeptAndAnUnknownValueMeansAutomatic()
    {
        var path = Path.Combine(_dir, "settings.json");
        var config = new AppConfig(path);
        Assert.Equal(TurnStyle.Automatic, config.TurnStyle);
        config.SaveNow();
        Assert.False(JsonNode.Parse(File.ReadAllText(path))!.AsObject().ContainsKey("turnStyle")); // the default isn't written

        config.TurnStyle = TurnStyle.Conversational;
        config.SaveNow();
        Assert.Equal("conversational", JsonNode.Parse(File.ReadAllText(path))!["turnStyle"]!.GetValue<string>());
        Assert.Equal(TurnStyle.Conversational, new AppConfig(path).TurnStyle);

        var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        json["turnStyle"] = "planned";
        File.WriteAllText(path, json.ToJsonString());
        Assert.Equal(TurnStyle.Automatic, new AppConfig(path).TurnStyle);
    }
}
