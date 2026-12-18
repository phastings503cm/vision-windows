using System.IO;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>An unfinished goal end to end through AgentHost against the fake model server: what the Resume Goal bar and the
/// plan panel offer (SessionVM.ResumableGoal), a bare /goal resuming with its progress, a goal that failed saying why, the ✕
/// forgetting it for good, a goal cut off by a restart coming back — and a compaction's key facts kept as notes of the chat.
/// (The Mac's GoalResumeHostTests and the key-facts hook in AppTransport.applyCompaction.)</summary>
public sealed class GoalResumeHostTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-goal-resume-{Guid.NewGuid():N}");
    private readonly FakeModelServer _server = new();

    public GoalResumeHostTests()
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
            // A log file still closing; the temp folder is cleaned eventually.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // MARK: - Harness

    private string Project(string name)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private AgentHost MakeHost()
    {
        var config = new AppConfig(Path.Combine(_dir, "settings.json"));
        config.Activate(new ProviderProfile(ProviderKind.OpenAICompat, "stub", "http://stub.test/v1", "stub-model"));
        config.Preset = PermissionPreset.FullAccess.RawValue();
        config.ComputerToolsEnabled = false;
        config.BrowserToolsEnabled = false;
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

    private void Run(Func<AgentHost, Task> body) => UiThread.Run(async () =>
    {
        var host = MakeHost();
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

    private static Task WaitUntil(string what, Func<bool> condition, double seconds = 15) =>
        WaitUntil(() => what, condition, seconds);

    private static async Task WaitUntil(Func<string> what, Func<bool> condition, double seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"timed out waiting for: {what()}");
            await Task.Delay(10);
        }
    }

    private static List<string> Notes(SessionVM vm) =>
        vm.Entries.OfType<MessageEntryVM>().Where(m => m.Role is MessageRole.Notice or MessageRole.Error).Select(m => m.Text).ToList();

    // MARK: - The Resume Goal bar's state

    [Fact]
    public void AStoppedGoalOffersResumeAndForgetEndsIt() => Run(async host =>
    {
        var never = new TaskCompletionSource();
        _server.Reset((_, _) => new FakeReply.Gated(never.Task, "never"));
        var vm = host.NewSession(Project("main"));
        host.Send("/goal ship it", vm.Id);
        await WaitUntil("the goal at the model", () => vm.Running && _server.Seen.Count == 1);
        Assert.Null(vm.OfferedGoal); // nothing is offered while it works

        host.StopSession(vm.Id);
        await WaitUntil("stopped", () => !vm.Running);
        Assert.Equal(GoalEnd.Stopped, vm.ResumableGoal?.End);
        Assert.Equal("ship it", vm.OfferedGoal?.Goal);
        Assert.Equal("Stopped after 1 round", GoalRecall.ProgressLine(vm.ResumableGoal!));
        Assert.Contains(Notes(vm), n => n.StartsWith("Stopped.") && n.Contains("(or press Resume Goal)"));

        // The ✕: forgotten, and the notice keeps it so — /goal-resume and a bare /goal find nothing.
        host.ForgetGoal(vm);
        Assert.Null(vm.ResumableGoal);
        Assert.Null(vm.OfferedGoal);
        Assert.Equal("Goal forgotten: ship it", Notes(vm).Last());
        Assert.Null(AgentHost.LastGoalIn(vm.Entries));
        host.Send("/goal-resume", vm.Id);
        Assert.Equal(GoalRecall.NothingToResume, Notes(vm).Last());
        host.Send("/goal", vm.Id);
        Assert.StartsWith("Usage: `/goal", Notes(vm).Last());
        Assert.Single(_server.Seen);

        // …and after a restart too.
        var again = MakeHost();
        var loaded = again.Sessions.Single(s => s.Id == vm.Id);
        again.Hydrate(loaded);
        Assert.Null(loaded.ResumableGoal);
        again.StopAll();
    });

    [Fact]
    public void APausedGoalIsOfferedWithItsQuestionAndADroppedOneIsNot() => Run(async host =>
    {
        _server.Reset((_, _) => new FakeReply.ToolCall("goal_blocked", """{"reason":"Which branch should I merge?"}"""));
        var vm = host.NewSession(Project("main"));
        host.Send("/goal merge the branch", vm.Id);
        await WaitUntil("paused", () => !vm.Running && vm.BlockedGoal is not null);
        Assert.Equal(GoalEnd.Paused, vm.ResumableGoal?.End);
        Assert.Equal("Which branch should I merge?", vm.ResumableGoal?.Reason);
        Assert.NotNull(vm.OfferedGoal);

        // Dropped on purpose: /goal-resume still brings it back, but the bar doesn't nag about it.
        host.Send("/goal stop", vm.Id);
        Assert.Equal(GoalEnd.Dropped, vm.ResumableGoal?.End);
        Assert.Null(vm.OfferedGoal);
    });

    // MARK: - Resuming

    [Fact]
    public void ABareGoalResumesWithItsProgress() => Run(async host =>
    {
        var never = new TaskCompletionSource();
        _server.Reset((_, n) => n == 1 ? new FakeReply.Text("Wrote the first half.") : new FakeReply.Gated(never.Task, "never"));
        var vm = host.NewSession(Project("main"));
        host.Send("/goal finish the report", vm.Id);
        await WaitUntil("round 2 at the model", () => vm.Running && _server.Seen.Count == 2);
        host.StopSession(vm.Id);
        await WaitUntil("stopped", () => !vm.Running);
        Assert.Equal(2, vm.ResumableGoal?.Rounds);

        _server.Reset((_, _) => new FakeReply.ToolCall("goal_complete", """{"summary":"Finished."}"""));
        host.Send("/goal", vm.Id);
        await WaitUntil(() => $"resumed and done; notes: {string.Join(" | ", Notes(vm))}",
                        () => !vm.Running && _server.Seen.Count >= 1 && vm.ResumableGoal is null);

        var kickoff = _server.Seen[0].LastUser;
        Assert.StartsWith("[Resuming]", kickoff);
        Assert.Contains("2 rounds", kickoff);
        Assert.Contains("Wrote the first half.", kickoff);
        Assert.Contains(Notes(vm), n => n.StartsWith("↩ Resuming the goal “finish the report” where it was stopped — round 3"));
        Assert.Contains(Notes(vm), n => n.StartsWith("✅ Goal complete after 3 rounds"));
    });

    [Fact]
    public void AGoalThatFailedIsOfferedAndResumedWithItsError() => Run(async host =>
    {
        // The server refuses every request: the goal gives up after too many errors in a row.
        _server.Reset((_, _) => new FakeReply.Http(400, """{"error":{"message":"template error","code":400}}"""));
        var vm = host.NewSession(Project("main"));
        host.Send("/goal render the docs", vm.Id);
        await WaitUntil("gave up", () => !vm.Running && _server.Seen.Count >= GoalProtocol.MaxConsecutiveErrors);
        Assert.Equal(GoalEnd.Failed, vm.ResumableGoal?.End);
        Assert.False(string.IsNullOrEmpty(vm.ResumableGoal?.Reason));
        Assert.StartsWith("Failed after ", GoalRecall.ProgressLine(vm.ResumableGoal!));
        Assert.NotNull(vm.OfferedGoal);

        _server.Reset((_, _) => new FakeReply.ToolCall("goal_complete", """{"summary":"Rendered."}"""));
        host.Send("/goal-resume", vm.Id);
        await WaitUntil("resumed", () => !vm.Running && _server.Seen.Count >= 1);
        Assert.Contains("after it failed on an error: ", _server.Seen[0].LastUser);
        Assert.Contains(Notes(vm), n => n.StartsWith("↩ Resuming the goal “render the docs” where it failed on an error"));
    });

    [Fact]
    public void AGoalCutOffByARestartIsPickedUpAfterARelaunch() => Run(async host =>
    {
        // What a goal mid-round leaves in the chat's timeline when the app dies: a kickoff, three rounds, no end.
        var vm = host.NewSession(Project("main"));
        var id = vm.Id;
        host.Log.RecordItem(id, "user", GoalRecall.KickoffPrefix + "port the tests");
        host.Log.RecordItem(id, "tool", "Task list updated", toolName: TodoWriteTool.ToolName, argSummary: "2 steps",
            output: "Task list updated:\n✓ port unit tests\n☐ port UI tests");
        host.Log.RecordItem(id, "assistant", "Unit tests ported.");
        host.Log.RecordItem(id, "user", "↻ round 2: keep going");
        host.Log.RecordItem(id, "user", "↻ round 3: keep going");
        host.Log.RecordItem(id, "assistant", "Starting on the UI tests.");

        var again = MakeHost();
        var reopened = again.Sessions.Single(s => s.Id == id);
        again.Hydrate(reopened);
        Assert.Equal(GoalEnd.Interrupted, reopened.ResumableGoal?.End);
        Assert.Equal("Interrupted after 3 rounds · 1 of 2 steps done", GoalRecall.ProgressLine(reopened.ResumableGoal!));
        Assert.Equal("port the tests", reopened.OfferedGoal?.Goal);

        _server.Reset((_, _) => new FakeReply.Text("Ported.\nGOAL_COMPLETE"));
        again.Send("/goal-resume", id);
        await WaitUntil(() => $"the resumed goal to finish; notes: {string.Join(" | ", Notes(reopened))}",
                        () => !reopened.Running && _server.Seen.Count >= 1 && reopened.ResumableGoal is null);
        var kickoff = _server.Seen[0].LastUser;
        Assert.Contains("after it was interrupted", kickoff);
        Assert.Contains("✓ port unit tests\n☐ port UI tests", kickoff);
        Assert.Contains("Starting on the UI tests.", kickoff);
        Assert.Contains(Notes(reopened), n => n.StartsWith("✅ Goal complete after 4 rounds")); // the count carries on
        again.StopAll();
    });

    // MARK: - A compaction's key facts

    [Fact]
    public void ACompactionKeepsItsKeyFactsAsNotesOfTheChat() => Run(async host =>
    {
        _server.Reset((request, _) => request.System.StartsWith("You write concise", StringComparison.Ordinal)
            ? new FakeReply.Text("- Task: answer questions about deploying\n- State: answered\n\nKey facts:\n- The user deploys from main.\n")
            : new FakeReply.Text("Ok."));
        var vm = host.NewSession(Project("main"));
        host.Send("hello", vm.Id);
        await WaitUntil("the first answer", () => !vm.Running && _server.Seen.Count == 1);
        host.Send("how do we deploy?", vm.Id);
        await WaitUntil("the second answer", () => !vm.Running && _server.Seen.Count == 2);

        host.Send("/compact", vm.Id);
        await WaitUntil("compacted", () => !vm.Running && vm.Entries.OfType<CompactionEntryVM>().Any());
        await WaitUntil("the fact kept", () => host.Memory.All().Any(n => n.Source == CompactionFacts.Source));

        var note = host.Memory.All().Single(n => n.Source == CompactionFacts.Source);
        Assert.Equal(("The user deploys from main.", vm.Id, MemoryKinds.Fact), (note.Body, note.ChatId, note.Kind));
        Assert.Equal(MemoryStore.NormalizeProject(Project("main")), note.Project);
        // On the timeline of its project, as learned in this chat. (A timeline without a project lists only notes kept everywhere.)
        var timeline = host.Memory.Timeline(new MemoryTimelineOptions { Project = Project("main"), ChatId = vm.Id });
        Assert.Contains(note.Id, timeline.Select(e => e.Item.Id));
    });
}
