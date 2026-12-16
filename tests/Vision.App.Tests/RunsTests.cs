using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>Items 6, 11 and 2 of 10-18 end to end through AgentHost against a fake model server: the turn's phases and the
/// Prompts timeline (what was asked and how it ended, on disk), the validation loop-back of a /goal, "Add to tasks" while the
/// agent works, the activity list, and a subagent really running on its worker route.</summary>
public sealed class RunsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-runs-{Guid.NewGuid():N}");
    private readonly FakeModelServer _server = new();

    public RunsTests()
    {
        Directory.CreateDirectory(_dir);
        _server.Reset((_, _) => new FakeReply.Text("Done."));
        AgentHost.QueueBusyPoll = TimeSpan.FromMilliseconds(50);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    private AgentHost MakeHost(HttpMessageHandler? handler = null, Action<AppConfig>? configure = null)
    {
        var config = new AppConfig(Path.Combine(_dir, "settings.json"));
        if (config.ActiveProvider is null)
            config.Activate(new ProviderProfile(ProviderKind.OpenAICompat, "stub", "http://stub.test/v1", "stub-model"));
        config.Preset = PermissionPreset.FullAccess.RawValue();
        config.ComputerToolsEnabled = false;
        configure?.Invoke(config);
        return new AgentHost(config, new ConversationLog(Path.Combine(_dir, "log")), Dispatcher.CurrentDispatcher,
            queueFile: Path.Combine(_dir, "task-queue.json"),
            skillLocations: new SkillLocations(_dir, Path.Combine(_dir, "support")),
            vault: new CredentialVault(Path.Combine(_dir, "vault"), new MemoryBlobStore()),
            memory: new MemoryStore(Path.Combine(_dir, "memory")))
        {
            HttpHandlerForTesting = handler ?? _server,
            RetryPolicy = new RetryPolicy { Delay = _ => TimeSpan.FromMilliseconds(50) },
            GoalErrorBackoff = _ => TimeSpan.FromMilliseconds(50),
            // Never the real %APPDATA%\Vision (the installer test needs it absent).
            AttachmentsRootForTesting = Path.Combine(_dir, "attachments"),
        };
    }

    private void Run(Func<AgentHost, Task> body, HttpMessageHandler? handler = null) => UiThread.Run(async () =>
    {
        var host = MakeHost(handler);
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

    private SessionVM Chat(AgentHost host)
    {
        var folder = Path.Combine(_dir, "project");
        Directory.CreateDirectory(folder);
        return host.NewSession(folder);
    }

    private static async Task WaitUntil(string what, Func<bool> condition, double seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"timed out waiting for: {what}");
            await Task.Delay(10);
        }
    }

    private static List<string> UserRows(SessionVM vm) =>
        vm.Entries.OfType<MessageEntryVM>().Where(m => m.Role == MessageRole.User).Select(m => m.Text).ToList();

    // MARK: Phases and the Prompts timeline

    [Fact]
    public void APromptIsRecordedWithHowItEndedAndTheTurnShowsItsResults() => Run(async host =>
    {
        var chat = Chat(host);
        host.Send("What does the report print?", chat.Id);
        await WaitUntil("turn done", () => !chat.Running && chat.PromptHistory.Count == 1 && chat.PromptHistory[0].Outcome != PromptOutcome.Running);

        var record = chat.PromptHistory.Single();
        Assert.Equal(("What does the report print?", PromptSource.Typed, PromptOutcome.Completed), (record.Text, record.Source, record.Outcome));
        Assert.Equal("Completed with results", record.Headline); // the closing summary is its evidence
        Assert.Equal(("stub-model", "stub"), (record.Model, record.Route));
        Assert.Equal("What does the report print?", record.EntryText);
        Assert.True(record.EtaSeconds > 0);
        Assert.Equal((100L, 20L), (record.PromptTokens, record.CompletionTokens));
        Assert.Contains("Validated: the reply matches what was asked.", record.CompletionNote);

        var phase = chat.TurnPhase!;
        Assert.Equal(TurnPhase.Results, phase.Phase);
        Assert.Equal("Completed with results", phase.Headline);
        Assert.Equal(record.TurnId, phase.TurnId);

        // On disk, in the Mac's format, and the ETA cache beside it.
        var file = JsonNode.Parse(File.ReadAllText(host.PromptStore.FilePath(chat.Id)))!;
        Assert.Equal("vision.prompts/1", (string)file["schema"]!);
        Assert.Equal("completed", (string)file["prompts"]![0]!["outcome"]!);
        Assert.True(File.Exists(Path.Combine(_dir, TurnPhaseRunner.FileName)));
        // The jump finds its row.
        Assert.Equal(chat.Entries.OfType<MessageEntryVM>().First(m => m.IsUser).Id, host.EntryIdFor(record, chat));
    });

    [Fact]
    public void AReplyThatReportsAnErrorFinishesWithIssues() => Run(async host =>
    {
        _server.Reset((_, _) => new FakeReply.Text("I tried.\nError: the build failed on Stock.cs"));
        var chat = Chat(host);
        host.Send("Build it", chat.Id);
        await WaitUntil("turn done", () => !chat.Running && chat.PromptHistory.SingleOrDefault()?.Outcome is not (null or PromptOutcome.Running));
        var record = chat.PromptHistory.Single();
        Assert.Equal(PromptOutcome.Issues, record.Outcome);
        Assert.Equal("the reply reports an error (Error:)", record.Reason);
        Assert.Equal("Finished with issues", chat.TurnPhase!.Headline);
        Assert.Single(_server.Seen); // a plain turn is never re-run by itself
    });

    [Fact]
    public void AStoppedPromptIsRecordedAsStopped() => Run(async host =>
    {
        var gate = new TaskCompletionSource();
        _server.Reset((_, _) => new FakeReply.Gated(gate.Task, "late"));
        var chat = Chat(host);
        host.Send("Take your time", chat.Id);
        await WaitUntil("request out", () => _server.Seen.Count == 1);
        host.StopSession(chat.Id);
        await WaitUntil("stopped", () => !chat.Running && chat.PromptHistory.Single().Outcome != PromptOutcome.Running);
        Assert.Equal(PromptOutcome.Stopped, chat.PromptHistory.Single().Outcome);
        Assert.Equal("Stopped before finishing.", chat.TurnPhase!.EndedReason);
        gate.SetResult();
    });

    [Fact]
    public void AGoalThatReportsAnErrorIsSentBackUntilItPasses() => Run(async host =>
    {
        _server.Reset((seen, _) => seen.LastUser.Contains("Validation of your work found a problem", StringComparison.Ordinal)
            ? new FakeReply.Text("Fixed it; all 14 tests pass.\nGOAL_COMPLETE")
            : new FakeReply.Text("Error: 2 tests failed\nGOAL_COMPLETE"));
        var chat = Chat(host);
        host.Send("/goal Make the tests pass", chat.Id);
        await WaitUntil("goal done", () => !chat.Running && chat.PromptHistory.SingleOrDefault()?.Outcome is PromptOutcome.Completed or PromptOutcome.Issues);

        Assert.Contains("↻ validation: fix and check again (attempt 2)", UserRows(chat));
        var record = chat.PromptHistory.Single();
        Assert.Equal((PromptSource.Goal, PromptOutcome.Completed, 2), (record.Source, record.Outcome, record.Attempts));
        Assert.Equal("Make the tests pass", record.Text);
        Assert.Null(chat.TurnPhase!.LastValidationFailure);
        Assert.Equal(1, chat.TurnPhase.Loopbacks);
        Assert.Contains(chat.Entries.OfType<MessageEntryVM>(), m => m.Text.StartsWith("⚠️ Validation failed: the reply reports an error (Error:)", StringComparison.Ordinal));
        // /goal's own strings are untouched: a finished goal still reads as finished.
        Assert.Null(AgentHost.LastGoalIn(chat.Entries));
    });

    [Fact]
    public void AGoalThatMakesNoProgressStopsAfterTwoMoreAttempts() => Run(async host =>
    {
        _server.Reset((_, _) => new FakeReply.Text("Error: still failing\nGOAL_COMPLETE"));
        var chat = Chat(host);
        host.Send("/goal Make the tests pass", chat.Id);
        await WaitUntil("goal done", () => !chat.Running && chat.PromptHistory.SingleOrDefault()?.Outcome is not (null or PromptOutcome.Running));
        var record = chat.PromptHistory.Single();
        Assert.Equal((PromptOutcome.Issues, 3), (record.Outcome, record.Attempts));
        Assert.Equal(3, _server.Seen.Count);
        Assert.Equal("Finished with issues", chat.TurnPhase!.Headline);
        Assert.Contains(chat.TurnPhase.Evidence, e => e.Title == "Validation stopped: no progress in two attempts");
        Assert.Contains(chat.Entries.OfType<MessageEntryVM>(), m => m.Text.StartsWith("✅ Goal complete after 3 rounds — but validation still found a problem", StringComparison.Ordinal));
    });

    [Fact]
    public void TheValidationRetryCapIsHonoured() => UiThread.Run(async () =>
    {
        var host = MakeHost(configure: c => c.ValidationRetryCap = 1);
        try
        {
            var replies = 0;
            _server.Reset((_, _) => new FakeReply.Text($"Error: attempt {++replies} failed\nGOAL_COMPLETE"));
            var chat = Chat(host);
            host.Send("/goal Make the tests pass", chat.Id);
            await WaitUntil("goal done", () => !chat.Running && chat.PromptHistory.SingleOrDefault()?.Outcome is not (null or PromptOutcome.Running));
            Assert.Equal(2, _server.Seen.Count); // the first try and one retry
            Assert.Contains(chat.TurnPhase!.Evidence, e => e.Title == "Validation hit the retry cap");
        }
        finally
        {
            host.StopAll();
        }
    });

    [Fact]
    public void AChatFromBeforeTheTimelineIsBackfilledOnce() => UiThread.Run(async () =>
    {
        var first = MakeHost();
        var chat = Chat(first);
        first.Log.RecordItem(chat.Id, "user", "🎯 /goal Ship 1.0");
        first.Log.RecordItem(chat.Id, "assistant", "Shipped.");
        first.Log.RecordItem(chat.Id, "notice", "✅ Goal complete after 1 round.");
        first.Log.RecordItem(chat.Id, "user", "Thanks");
        var id = chat.Id;
        first.StopAll();
        await Task.Delay(20);

        var second = MakeHost();
        var all = second.AllPromptRecords();
        Assert.Equal([("Ship 1.0", PromptSource.Goal, PromptOutcome.Completed), ("Thanks", PromptSource.Typed, PromptOutcome.Unknown)],
            all.Where(r => r.ChatId == id).Select(r => (r.Text, r.Source, r.Outcome)));
        Assert.True(File.Exists(second.PromptStore.FilePath(id)));
        second.StopAll();
    });

    // MARK: Add to tasks

    [Fact]
    public void APromptAddedWhileTheAgentWorksRunsByItselfAfter() => Run(async host =>
    {
        var gate = new TaskCompletionSource();
        _server.Reset((seen, _) => seen.LastUser.Contains("first", StringComparison.Ordinal) ? new FakeReply.Gated(gate.Task, "First done.") : new FakeReply.Text("Second done."));
        var chat = Chat(host);
        host.Send("the first thing", chat.Id);
        await WaitUntil("first out", () => _server.Seen.Count == 1 && chat.Running);

        var task = host.AddToTasks(chat.Id, "the second thing\nwith details")!;
        Assert.True(task.AsPrompt);
        Assert.Equal("the second thing", task.Title);
        Assert.Contains(chat.Entries.OfType<MessageEntryVM>(), m => m.Text == "📋 Added to this chat's tasks (#1) — it starts when the current work finishes.");
        // The chat's first task is the running prompt; the added one waits behind it.
        Assert.Equal(("the first thing", "Prompt"), (host.CurrentWorkFor(chat)!.Title, host.CurrentWorkFor(chat)!.Kind));
        Assert.Equal(QueueTaskStatus.Queued, host.Queue.Find(task.Id)!.Status);

        gate.SetResult();
        await WaitUntil("second ran", () => host.Queue.Find(task.Id)?.Status == QueueTaskStatus.Complete);
        // It was sent as the chat's next prompt, exactly as written — not as an unattended goal.
        var second = _server.Seen.Last(r => r.Fresh);
        Assert.Contains("the second thing\nwith details", second.LastUser);
        Assert.DoesNotContain("GOAL:", second.LastUser);
        Assert.Equal(["the first thing", "the second thing\nwith details"], UserRows(chat));
        await WaitUntil("recorded", () => chat.PromptHistory.Count == 2 && chat.PromptHistory[1].Outcome == PromptOutcome.Completed);
        Assert.Equal(PromptSource.Task, chat.PromptHistory[1].Source);
        await WaitUntil("list stopped", () => !host.IsQueueRunning(chat.Id));
        Assert.DoesNotContain(chat.Id, host.Config.QueueResumeChats);
    });

    [Fact]
    public void QueuedPromptsRunInOrderAndAStopHoldsTheRest() => Run(async host =>
    {
        var gate = new TaskCompletionSource();
        _server.Reset((seen, _) => seen.LastUser.Contains("slow", StringComparison.Ordinal) ? new FakeReply.Gated(gate.Task, "ok") : new FakeReply.Text("ok"));
        var chat = Chat(host);
        host.Send("slow one", chat.Id);
        await WaitUntil("out", () => chat.Running && _server.Seen.Count == 1);
        var a = host.AddToTasks(chat.Id, "task a")!;
        var b = host.AddToTasks(chat.Id, "task b")!;
        host.QueueMoveBy(b.Id, -1); // reorder while it runs: b first
        host.StopSession(chat.Id);
        await WaitUntil("stopped", () => !chat.Running);
        Assert.Equal("Paused — you stopped the current work.", host.ChatTasksPaused(chat.Id));
        await Task.Delay(300);
        Assert.Equal((QueueTaskStatus.Queued, QueueTaskStatus.Queued), (host.Queue.Find(a.Id)!.Status, host.Queue.Find(b.Id)!.Status));
        Assert.Single(_server.Seen);

        host.ResumeChatTasks(chat.Id);
        await WaitUntil("both ran", () => host.Queue.Find(a.Id)?.Status == QueueTaskStatus.Complete && host.Queue.Find(b.Id)?.Status == QueueTaskStatus.Complete);
        // The stopped prompt never reached the model, so its row says so; the queued ones ran in their new order.
        Assert.Equal(["task b", "task a"], UserRows(chat));
        Assert.Contains(chat.Entries.OfType<MessageEntryVM>(), m => m.Text == "Not delivered to the model: slow one");
        // Its record still finds that row.
        var stopped = chat.PromptHistory.First(r => r.Text == "slow one");
        Assert.Equal(PromptOutcome.Stopped, stopped.Outcome);
        Assert.NotNull(host.EntryIdFor(stopped, chat));
        gate.TrySetResult();
    });

    [Fact]
    public void AFailedPromptTaskPausesTheList() => Run(async host =>
    {
        _server.Reset((seen, _) => seen.LastUser.Contains("bad", StringComparison.Ordinal) ? new FakeReply.Http(400, """{"error":{"message":"bad request"}}""") : new FakeReply.Text("ok"));
        var chat = Chat(host);
        var bad = host.AddToTasks(chat.Id, "bad one")!;
        var next = host.AddToTasks(chat.Id, "next one")!;
        await WaitUntil("bad failed", () => host.Queue.Find(bad.Id)?.Status == QueueTaskStatus.Failed);
        await WaitUntil("paused", () => host.ChatTasksPaused(chat.Id) == "Paused — the last task failed.");
        await Task.Delay(200);
        Assert.Equal(QueueTaskStatus.Queued, host.Queue.Find(next.Id)!.Status);
    });

    [Fact]
    public void ALargePasteIsQueuedWhileAGoalRunsAndLaterGoesWithItsParts() => Run(async host =>
    {
        // 10-18 #11 × #5: a 10,000-line prompt becomes a chip; Enter while a /goal works puts it on the tasks, chip and all.
        var gate = new TaskCompletionSource();
        _server.Reset((seen, _) => seen.LastUser.Contains("GOAL: Long job", StringComparison.Ordinal) && seen.Fresh
            ? new FakeReply.Gated(gate.Task, "Working on it.\nGOAL_COMPLETE")
            : new FakeReply.Text("Read it.\nGOAL_COMPLETE"));
        var chat = Chat(host);
        host.Send("/goal Long job", chat.Id);
        await WaitUntil("goal out", () => chat.Running && _server.Seen.Count == 1);

        var log = string.Join("\n", Enumerable.Range(1, 10_000).Select(i => $"{i:D6} " + (i == 7_777 ? "ERROR the cache is cold" : new string('x', 33))));
        var task = host.AddToTasks(chat.Id, "Summarise this log", attachments: [PastedText.Attachment(log)])!;
        Assert.True(task.AsPrompt);
        Assert.Equal("Summarise this log", task.Title);
        Assert.Equal([QueuedAttachment.PastedKind], task.Attachments.Select(a => a.Kind));
        Assert.Contains(chat.Entries.OfType<MessageEntryVM>(), m => m.Text == "📋 Added to this chat's tasks (#1) — it starts when the current work finishes. Its attachment goes with it.");
        // Only a chip, no text: it still goes on the list, named after what it carries.
        var only = host.AddToTasks(chat.Id, "", attachments: [PastedText.Attachment("a\nb\nc")])!;
        Assert.Equal("📎 Pasted text", only.Title);
        // On disk with the task, so a relaunch keeps it.
        Assert.Contains("\"kind\": \"pasted\"", File.ReadAllText(Path.Combine(_dir, "task-queue.json")));

        gate.SetResult();
        await WaitUntil("both ran", () => host.Queue.Find(task.Id)?.Status == QueueTaskStatus.Complete && host.Queue.Find(only.Id)?.Status == QueueTaskStatus.Complete, 30);
        // It went as the chat's next prompt with its paste: the contents list and first parts, and read_attachment for the rest.
        var sent = _server.Seen.First(r => r.Fresh && r.LastUser.Contains("Summarise this log\n\n[Attached file: pasted-text.txt", StringComparison.Ordinal));
        Assert.Contains("[Attached file: pasted-text.txt — Pasted text · 10,000 lines", sent.LastUser);
        Assert.Contains("read_attachment", sent.Tools);
        var row = chat.Entries.OfType<MessageEntryVM>().First(m => m.IsUser && m.Text == "Summarise this log");
        Assert.Matches(@"^Pasted text · 10,000 lines · \d+ KB · sent as text in \d+ parts$", Assert.Single(row.Attachments).Label);
        await WaitUntil("recorded", () => chat.PromptHistory.Count(r => r.Source == PromptSource.Task) == 2);

        // Deleting a finished task deletes what it kept.
        var folder = Path.Combine(host.AttachmentStoreFor(chat.Id).Directory, AttachmentStore.QueuedFolder);
        Assert.Equal(2, Directory.GetDirectories(folder).Length);
        host.QueueRemove(task.Id);
        Assert.Single(Directory.GetDirectories(folder));
    });

    [Fact]
    public void AQueuedPromptWaitsForItsOwnChatsServerToFinishSwitching() => Run(async host =>
    {
        // 10-18 #11 × #9: the chat's own box (not the primary's) is switching models. The queued prompt waits for it — it is
        // never marked complete without running.
        var switching = true;
        host.IsServerSwitching = () => false;
        host.IsRouteSwitching = _ => switching;
        var chat = Chat(host);
        var a = host.AddToTasks(chat.Id, "task a")!;
        var b = host.AddToTasks(chat.Id, "task b")!;
        await Task.Delay(400);
        Assert.Empty(_server.Seen);
        Assert.Equal((QueueTaskStatus.Queued, QueueTaskStatus.Queued), (host.Queue.Find(a.Id)!.Status, host.Queue.Find(b.Id)!.Status));
        Assert.True(host.IsQueueRunning(chat.Id));

        switching = false;
        await WaitUntil("both ran", () => host.Queue.Find(a.Id)?.Status == QueueTaskStatus.Complete && host.Queue.Find(b.Id)?.Status == QueueTaskStatus.Complete);
        Assert.Equal(["task a", "task b"], UserRows(chat));
    });

    [Fact]
    public void AQueuedPromptRefusedByASwitchJustStartingGoesBackInLine() => Run(async host =>
    {
        // The switch starts between the list's check and the send: the send is refused, and the task waits instead of being
        // marked complete (the checks run in order: the list's wait, then the send's own).
        var calls = 0;
        host.IsServerSwitching = () => false;
        host.IsRouteSwitching = _ => ++calls == 2;
        var chat = Chat(host);
        var a = host.AddToTasks(chat.Id, "task a")!;
        await WaitUntil("it ran after all", () => host.Queue.Find(a.Id)?.Status == QueueTaskStatus.Complete);
        Assert.Equal(["task a"], UserRows(chat));
        Assert.Contains(chat.Entries.OfType<MessageEntryVM>(), m => m.Text == AgentHost.QueuedWhileSwitchingNotice);
        Assert.Contains(host.Queue.Find(a.Id)!.Log, l => l.Text == "Waiting — the model server was switching models; it runs once it's ready.");
        Assert.True(calls >= 4);
    });

    [Fact]
    public void PromptTasksWaitForResumeAfterARelaunch() => UiThread.Run(async () =>
    {
        var first = MakeHost();
        var chat = Chat(first);
        first.Queue.Add("later", "later", chatId: chat.Id, asPrompt: true);
        var id = chat.Id;
        first.StopAll();
        await Task.Delay(20);
        var second = MakeHost();
        Assert.Equal(ChatTaskRules.PausedAtLaunch, second.ChatTasksPaused(id));
        await Task.Delay(200);
        Assert.Empty(_server.Seen);
        second.StopAll();
    });

    // MARK: Background activity

    [Fact]
    public void TheActivityListShowsTheMainAgentWithItsModelAndWhatItWasGiven() => Run(async host =>
    {
        var gate = new TaskCompletionSource();
        _server.Reset((_, _) => new FakeReply.Gated(gate.Task, "ok"));
        var chat = Chat(host);
        host.Send("/goal Ship the report", chat.Id);
        await WaitUntil("out", () => _server.Seen.Count == 1);
        host.AddToTasks(chat.Id, "then the docs");
        var items = host.ActivityItems();
        var main = items.Single(i => i.Kind == ActivityKind.MainAgent);
        Assert.Equal(("Goal: Ship the report", "stub-model on stub"), (main.Assignment, main.Placement));
        Assert.StartsWith("Planning · round 1", main.Status);
        Assert.Contains(items, i => i.Kind == ActivityKind.QueueRunner && i.Status == "1 waiting");
        Assert.Equal(2, host.ActivityCount()); // the main agent and the chat's task list
        host.StopActivity(main);
        await WaitUntil("stopped", () => !chat.Running);
        gate.TrySetResult();
    });

    // MARK: Active Agents (the sidebar list)

    [Fact]
    public void TheActiveAgentsListShowsAWorkingChatWithItsModelAndPhaseAndStopsIt() => Run(async host =>
    {
        var gate = new TaskCompletionSource();
        _server.Reset((_, _) => new FakeReply.Gated(gate.Task, "ok"));
        var registry = new ActiveAgentsRegistry(host, TimeSpan.FromMilliseconds(20));
        registry.Start();
        try
        {
            Assert.Empty(registry.Agents);
            var chat = Chat(host);
            host.Send("/goal Ship the report", chat.Id);
            await WaitUntil("out", () => _server.Seen.Count == 1);
            // The change schedules the refresh: no one has to ask.
            await WaitUntil("listed", () => registry.Agents.Count == 1);
            var agent = registry.Agents.Single();
            Assert.Equal((ActiveAgentGroup.Chats, chat.Id, "stub-model"), (agent.Group, agent.SessionId, agent.Model));
            Assert.StartsWith("Goal round 1", agent.Phase);
            Assert.Equal(chat.Goal!.Started, agent.StartedAt);
            Assert.Equal(new ActiveAgentStop(ActiveAgentStopKind.Session, chat.Id), agent.Stop);

            host.StopActiveAgent(agent);
            await WaitUntil("stopped", () => !chat.Running);
            await WaitUntil("gone from the list", () => registry.Agents.Count == 0);
        }
        finally
        {
            registry.Stop();
            gate.TrySetResult();
        }
    });

    /// <summary>A stopped turn keeps its phases; a later run that begins none must not read the old turn's start (Mac e2ffee8).</summary>
    [Fact]
    public void AStoppedTurnsPhaseDoesNotSetALaterRunsClock() => Run(host =>
    {
        var chat = Chat(host);
        var phase = new TurnPhaseState();
        phase.BeginPlanning(TaskKind.OpenEnded, 1, DateTimeOffset.Now.AddHours(-1));
        chat.TurnPhase = phase;
        var watching = DateTimeOffset.Now.AddHours(-2);
        var seen = DateTimeOffset.Now;
        chat.Running = true;
        try
        {
            var agent = ActiveAgents.Collect(host.ActiveAgentSources((_, running) => running ? seen : null), watching).Single();
            Assert.Equal((seen, "Working"), (agent.StartedAt, agent.Phase));
            phase.StartedAt = seen.AddSeconds(-1);
            agent = ActiveAgents.Collect(host.ActiveAgentSources((_, running) => running ? seen : null), watching).Single();
            Assert.Equal((seen.AddSeconds(-1), "Planning"), (agent.StartedAt, agent.Phase));
        }
        finally
        {
            chat.Running = false;
        }
        return Task.CompletedTask;
    });

    /// <summary>The sidebar hidden and shown again: the list is announced even when it is what it was (the panel's elapsed
    /// clock starts again with it), and a chat that finished and started again unseen gets a fresh clock (Mac 319ee89).</summary>
    [Fact]
    public void TheActiveAgentsListStartsAfreshEachTimeItIsShown() => Run(host =>
    {
        var now = new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);
        var registry = new ActiveAgentsRegistry(host, TimeSpan.FromMilliseconds(20), () => now);
        var changes = 0;
        registry.Changed += () => changes++;
        var chat = Chat(host);
        chat.Running = true;
        try
        {
            registry.Start();
            Assert.Equal(1, changes);
            Assert.Equal(now, registry.Agents.Single().StartedAt);

            // Hidden, then shown with nothing changed: told all the same.
            registry.Stop();
            registry.Start();
            Assert.Equal(2, changes);
            Assert.Equal(now, registry.Agents.Single().StartedAt);

            // Hidden at 10:01; the turn ends and another starts at 10:20, unseen; shown at 10:21.
            now = now.AddMinutes(1);
            registry.Stop();
            chat.Running = false;
            now = now.AddMinutes(19);
            chat.Running = true;
            now = now.AddMinutes(1);
            registry.Start();
            Assert.Equal(3, changes);
            Assert.Equal(now, registry.Agents.Single().StartedAt); // not 10:00
        }
        finally
        {
            registry.Stop();
            chat.Running = false;
        }
        return Task.CompletedTask;
    });

    /// <summary>A task list's row stops the list (as its own Stop does): the task goes back in line and the chat stops.</summary>
    [Fact]
    public void ATaskListsRowStopsTheListAndPutsItsTaskBackInLine() => Run(async host =>
    {
        var gate = new TaskCompletionSource();
        _server.Reset((_, _) => new FakeReply.Gated(gate.Task, "ok"));
        var registry = new ActiveAgentsRegistry(host, TimeSpan.FromMilliseconds(20));
        registry.Start();
        try
        {
            var chat = Chat(host);
            var task = host.QueueAdd(chat.Id, "Write the README");
            host.StartQueue(chat.Id);
            await WaitUntil("out", () => _server.Seen.Count == 1);
            await WaitUntil("listed as the list's task", () =>
            {
                registry.Refresh();
                return registry.Agents.Any(a => a.Id == chat.Id && a.Group == ActiveAgentGroup.Unattended);
            });
            var agent = registry.Agents.Single(a => a.Id == chat.Id);
            Assert.Equal(new ActiveAgentStop(ActiveAgentStopKind.Queue, chat.Id), agent.Stop);

            host.StopActiveAgent(agent);
            Assert.False(host.IsQueueRunning(chat.Id));
            await WaitUntil("stopped", () => !host.IsQueueStopping(chat.Id) && !chat.Running);
            Assert.Equal(QueueTaskStatus.Queued, host.Queue.Find(task.Id)?.Status);
            await WaitUntil("gone from the list", () => registry.Agents.Count == 0);
        }
        finally
        {
            registry.Stop();
            gate.TrySetResult();
        }
    });

    /// <summary>A background agent's row stops that agent alone, through its chat's background pool.</summary>
    [Fact]
    public void ABackgroundAgentsRowStopsThatAgent() => Run(async host =>
    {
        var neverFinishes = new TaskCompletionSource();
        _server.Reset((request, _) =>
        {
            if (request.System.StartsWith("You are a focused subagent", StringComparison.Ordinal)) return new FakeReply.Gated(neverFinishes.Task, "Report.");
            if (request.LastUser.Contains("Your background agents finished")) return new FakeReply.Text("Noted.");
            if (request.Fresh) return new FakeReply.ToolCall("agent", """{"description":"Audit the tests","prompt":"look","run_in_background":true}""");
            return new FakeReply.Text("Launched.");
        });
        var registry = new ActiveAgentsRegistry(host, TimeSpan.FromMilliseconds(20));
        registry.Start();
        try
        {
            var chat = Chat(host);
            host.Send("audit the tests in the background", chat.Id);
            await WaitUntil("launched", () => !chat.Running && chat.RunningBackgroundJobs.Count == 1);
            await WaitUntil("listed", () => registry.Agents.Any(a => a.Stop?.Kind == ActiveAgentStopKind.BackgroundJob));
            var agent = registry.Agents.Single(a => a.Stop?.Kind == ActiveAgentStopKind.BackgroundJob);
            var job = chat.RunningBackgroundJobs.Single();
            Assert.Equal((ActiveAgentGroup.Subagents, chat.Id, "Audit the tests"), (agent.Group, agent.SessionId, agent.Title));
            Assert.Equal(new ActiveAgentStop(ActiveAgentStopKind.BackgroundJob, chat.Id, job.Id), agent.Stop);

            host.StopActiveAgent(agent);
            await WaitUntil("stopped", () => chat.RunningBackgroundJobs.Count == 0);
            await WaitUntil("gone from the list", () => registry.Agents.All(a => a.Stop?.Kind != ActiveAgentStopKind.BackgroundJob));
        }
        finally
        {
            registry.Stop();
            neverFinishes.TrySetResult();
        }
    });

    /// <summary>Which mode a row opens its chat in: an Agent thread in Agent mode; an ordinary chat where it is listed.</summary>
    [Fact]
    public void ARowOpensItsChatInTheModeThatListsIt()
    {
        Assert.Equal(WorkspaceMode.Agent, AppModel.RevealMode(WorkspaceMode.Chat, agentThread: true));
        Assert.Equal(WorkspaceMode.Agent, AppModel.RevealMode(WorkspaceMode.Automations, agentThread: true));
        Assert.Equal(WorkspaceMode.Agent, AppModel.RevealMode(WorkspaceMode.Agent, agentThread: true));
        Assert.Equal(WorkspaceMode.Chat, AppModel.RevealMode(WorkspaceMode.Chat, agentThread: false));
        Assert.Equal(WorkspaceMode.Code, AppModel.RevealMode(WorkspaceMode.Code, agentThread: false));
        Assert.Equal(WorkspaceMode.Chat, AppModel.RevealMode(WorkspaceMode.Agent, agentThread: false));
        Assert.Equal(WorkspaceMode.Chat, AppModel.RevealMode(WorkspaceMode.Automations, agentThread: false));
    }

    // MARK: Subagents on their route

    /// <summary>The fake server, with a hosted worker (api.kimi.com) whose key can't list models — and every request body kept.</summary>
    private sealed class WorkerHandler(FakeModelServer inner) : DelegatingHandler(inner)
    {
        public List<(string Host, string Body)> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var host = request.RequestUri?.Host ?? "";
            if (host == "api.kimi.com" && request.RequestUri!.AbsolutePath.Contains("model", StringComparison.Ordinal) && !request.RequestUri.AbsolutePath.EndsWith("completions", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            if (body.Length > 0)
                lock (Bodies) Bodies.Add((host, body));
            return await base.SendAsync(request, cancellationToken);
        }
    }

    [Fact]
    public void ASubagentRunsOnItsHostedWorkerWithThatRoutesSettings() => UiThread.Run(async () =>
    {
        var handler = new WorkerHandler(_server);
        var host = MakeHost(handler, config =>
        {
            config.Providers.First(p => p.RouteId == config.ActiveRoute).Temperature = 0.6;
            config.Providers.Add(new ProviderProfile(ProviderKind.OpenAICompat, "Kimi Code", "https://api.kimi.com/coding/v1", "kimi-for-coding") { SubagentWorker = true });
        });
        try
        {
            host.RefreshFleet();
            _server.Reset((seen, _) => seen.Host == "api.kimi.com" ? new FakeReply.Text("worker report")
                : seen.Messages.Any(m => m.Role == "tool") ? new FakeReply.Text("All done.")
                : new FakeReply.ToolCall("agent", """{"description":"Find callers","prompt":"find every caller of Remove"}"""));
            var chat = Chat(host);
            host.Send("Find the callers", chat.Id);
            await WaitUntil("turn done", () => !chat.Running && chat.PromptHistory.SingleOrDefault()?.Outcome == PromptOutcome.Completed);

            // It ran on the worker — the hosted route whose key couldn't list its models — not on the main model.
            var worker = handler.Bodies.Where(b => b.Host == "api.kimi.com").Select(b => JsonNode.Parse(b.Body)!).ToList();
            var request = Assert.Single(worker);
            Assert.Equal("kimi-for-coding", (string)request["model"]!);
            Assert.Null(request["temperature"]);  // the main route's 0.6 is the main route's
            var main = handler.Bodies.Where(b => b.Host == "stub.test").Select(b => JsonNode.Parse(b.Body)!.AsObject()).ToList();
            Assert.True(main.Any(b => b["temperature"] is not null),
                "the main requests carry the main route's temperature; their keys: " + string.Join(" | ", main.Select(b => string.Join(",", b.Select(p => p.Key)))));
            var run = Assert.Single(chat.Agents);
            Assert.Equal(("Kimi Code", "kimi-for-coding", "kimi-for-coding on Kimi Code"), (run.Route, run.Model, run.PlacementLabel));
            Assert.Null(run.Placement);
            Assert.Contains(run.Log, l => l.Text == "Running on kimi-for-coding · Kimi Code — least busy");
        }
        finally
        {
            host.StopAll();
        }
    });
}
