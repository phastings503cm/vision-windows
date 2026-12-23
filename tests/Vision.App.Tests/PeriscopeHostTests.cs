using System.IO;
using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>Periscope capture in the app (Vision for macOS 0.24): with the setting on, an open model's answer is recorded when
/// its turn ends, the person's next message judges it, /periscope marks it (an answer marked right also goes into the default
/// knowledge pack), and a /goal that completes accepts its last answer. Closed models and chats with the setting off record
/// nothing. Every capture is read back only after its writes are flushed.</summary>
public sealed class PeriscopeHostTests : RunControlHarness
{
    private string Captures => Path.Combine(Dir, "captures");

    /// <summary>Capture on, into a scratch folder, with the chat's model on a private server (so it counts as an open model).</summary>
    private void Recording(AppConfig config)
    {
        config.PeriscopeCapture = true;
        config.PeriscopeFolder = Captures;
        config.KnowledgeFolder = Path.Combine(Dir, "packs");
        config.Activate(new ProviderProfile(ProviderKind.OpenAICompat, "stub", "http://stub.test/v1", "stub-model") { IsPrivate = true });
    }

    private static async Task<IReadOnlyList<PeriscopeEpisode>> Episodes(AgentHost host, SessionVM vm)
    {
        var capture = host.PeriscopeCaptureFor(vm);
        await capture.Flush().WaitAsync(TimeSpan.FromSeconds(15));
        return new PeriscopeChatCapture(vm.Id, capture.Folder).Episodes;
    }

    private static List<string> Notes(SessionVM vm) => Texts(vm, MessageRole.Notice);

    [Fact]
    public void AnOpenModelsAnswerIsRecordedAndTheNextMessageJudgesIt() => Run(async host =>
    {
        Server.Reset((_, n) => new FakeReply.Text(n == 1 ? "Use a lookup table." : "Cached the switch result."));
        var vm = Chat(host);
        host.Send("make it faster", vm.Id);
        await WaitUntil("the first turn ends", () => Server.Seen.Count == 1 && !vm.Running);
        var first = Assert.Single(await Episodes(host, vm));
        Assert.Equal(PeriscopeVerdict.Unrated, first.Verdict);
        Assert.Equal("Use a lookup table.", first.Response);
        Assert.Equal("make it faster", first.Messages[^1].Content);
        Assert.Equal("stub · stub-model", first.Route);
        Assert.True(File.Exists(Path.Combine(Captures, vm.Id + ".jsonl")));

        host.Send("no, keep the switch and cache instead", vm.Id);
        await WaitUntil("the second turn ends", () => Server.Seen.Count == 2 && !vm.Running);
        var episodes = await Episodes(host, vm);
        Assert.Equal(2, episodes.Count);
        Assert.Equal(PeriscopeVerdict.Corrected, episodes[0].Verdict);
        Assert.Equal(PeriscopeSignal.Followup, episodes[0].Signal);
        Assert.Equal(1, episodes[1].CorrectionOf); // a preference pair
    }, Recording);

    [Fact]
    public void NothingIsRecordedWithTheSettingOffOrOnAClosedModel()
    {
        Run(async host =>
        {
            var vm = Chat(host);
            host.Send("hello", vm.Id);
            await WaitUntil("the turn ends", () => Server.Seen.Count == 1 && !vm.Running);
            Assert.Empty(await Episodes(host, vm));
        }, config =>
        {
            Recording(config);
            config.PeriscopeCapture = false;
        });
        Run(async host =>
        {
            var vm = Chat(host);
            host.Send("hello", vm.Id);
            await WaitUntil("the turn ends", () => Server.Seen.Count >= 1 && !vm.Running);
            Assert.Empty(await Episodes(host, vm)); // stub-model on a hosted address is no open model
            Assert.False(Directory.Exists(Captures) && Directory.GetFiles(Captures).Length > 0);
        }, config =>
        {
            Recording(config);
            config.Activate(new ProviderProfile(ProviderKind.OpenAICompat, "stub", "http://stub.test/v1", "stub-model") { IsPrivate = false });
        });
    }

    [Fact]
    public void PeriscopeAcceptMarksTheLastAnswerAndTeachesIt() => Run(async host =>
    {
        Server.Reset((_, _) => new FakeReply.Text("Set velocity.y, then move_and_slide()."));
        var vm = Chat(host);
        host.Send("how do I jump?", vm.Id);
        await WaitUntil("the turn ends", () => Server.Seen.Count == 1 && !vm.Running);
        host.Send("/periscope accept spot on", vm.Id);
        await WaitUntil("the mark is said", () => Notes(vm).Any(n => n.StartsWith("Periscope: marked as right", StringComparison.Ordinal)));
        Assert.Contains("Periscope: marked as right — “spot on”.", Notes(vm));
        var episode = Assert.Single(await Episodes(host, vm));
        Assert.Equal(PeriscopeVerdict.Accepted, episode.Verdict);
        Assert.Equal(PeriscopeSignal.Explicit, episode.Signal);
        Assert.Equal("spot on", episode.Feedback);
        // Marked right: it is worth keeping, so it went into the default pack as a behaviour too.
        await WaitUntil("the answer is taught", () => Notes(vm).Any(n => n.StartsWith("Taught", StringComparison.Ordinal)));
        var pack = KnowledgePacks.Find(AppConfig.DefaultKnowledgePack, host.Config.KnowledgeRoots);
        Assert.Equal("Set velocity.y, then move_and_slide().", KnowledgeJson.Str(Assert.Single(pack!.Behaviours()), "accepted"));
        Assert.Single(Server.Seen); // the commands never reach the model
    }, Recording);

    [Fact]
    public void ARejectFromTheMenuMarksTheAnswerItWasOpenedOn() => Run(async host =>
    {
        Server.Reset((_, n) => new FakeReply.Text($"answer {n}"));
        var vm = Chat(host);
        host.Send("first", vm.Id);
        await WaitUntil("the first turn ends", () => Server.Seen.Count == 1 && !vm.Running);
        host.Send("second", vm.Id);
        await WaitUntil("the second turn ends", () => Server.Seen.Count == 2 && !vm.Running);
        await host.PeriscopeMark(PeriscopeVerdict.Corrected, vm.Id, response: "answer 1");
        var episodes = await Episodes(host, vm);
        Assert.Equal(PeriscopeVerdict.Corrected, episodes[0].Verdict);
        Assert.Equal(PeriscopeSignal.Explicit, episodes[0].Signal);
        // "second" judged the first answer before the menu did; the menu's word is the last.
        Assert.Equal(PeriscopeVerdict.Unrated, episodes[1].Verdict);
        Assert.Null(KnowledgePacks.Find(AppConfig.DefaultKnowledgePack, host.Config.KnowledgeRoots)); // a wrong answer teaches nothing
    }, Recording);

    [Fact]
    public void AGoalThatCompletesAcceptsItsLastAnswer() => Run(async host =>
    {
        var vm = Chat(host);
        host.Send("/goal tidy the README", vm.Id);
        await WaitUntil("the goal ends", () => Server.Seen.Count >= 1 && !vm.Running && vm.Goal is null);
        var episodes = await Episodes(host, vm);
        Assert.NotEmpty(episodes);
        Assert.Equal(PeriscopeVerdict.Accepted, episodes[^1].Verdict);
        Assert.Equal(PeriscopeSignal.GoalComplete, episodes[^1].Signal);
    }, Recording);

    [Fact]
    public void ThePeriscopeCommandTurnsItOnAndOffAndShowsTheCapture() => Run(async host =>
    {
        var revealed = new List<string>();
        host.RevealFile = revealed.Add;
        var vm = Chat(host);
        host.Send("/periscope", vm.Id);
        Assert.StartsWith("Periscope capture is off.", Notes(vm)[^1]);
        host.Send("/periscope on", vm.Id);
        Assert.True(host.Config.PeriscopeCapture);
        Assert.Contains("Periscope capture is on: chats with open models are recorded to " + Captures, Notes(vm)[^1]);
        Assert.Contains("this chat isn't recorded", Notes(vm)[^1]); // stub-model on a hosted address
        host.Send("/periscope export", vm.Id);
        await WaitUntil("nothing to show", () => Notes(vm)[^1].StartsWith("Nothing recorded in this chat yet", StringComparison.Ordinal));
        Assert.Empty(revealed);
        host.Send("/periscope folder " + Path.Combine(Dir, "elsewhere"), vm.Id);
        Assert.Equal(Path.Combine(Dir, "elsewhere"), host.PeriscopeFolderPath);
        host.Send("/periscope sideways", vm.Id);
        Assert.StartsWith("Usage: `/periscope", Notes(vm)[^1]);
        host.Send("/periscope off", vm.Id);
        Assert.False(host.Config.PeriscopeCapture);
        Assert.StartsWith("Periscope capture is off. What was recorded stays in", Notes(vm)[^1]);
        Assert.Empty(Server.Seen);
    }, config =>
    {
        config.PeriscopeFolder = Path.Combine(Dir, "captures");
    });

    [Fact]
    public void ExportShowsTheCaptureInExplorer() => Run(async host =>
    {
        var revealed = new List<string>();
        host.RevealFile = revealed.Add;
        var vm = Chat(host);
        host.Send("hello", vm.Id);
        await WaitUntil("the turn ends", () => Server.Seen.Count == 1 && !vm.Running);
        await Episodes(host, vm);
        host.Send("/periscope export", vm.Id);
        await WaitUntil("the capture is shown", () => Notes(vm).LastOrDefault()?.StartsWith("This chat's Periscope capture:", StringComparison.Ordinal) == true);
        Assert.Equal([Path.Combine(Captures, vm.Id + ".jsonl")], revealed);
        Assert.Contains("(1 turn)", Notes(vm)[^1]);
    }, Recording);
}
