using System.Collections;
using System.IO;
using System.Reflection;
using System.Windows.Threading;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>Vision for macOS 0.23's session health, as the host does it: a deleted chat leaves nothing behind (even one
/// deleted mid-turn), memory pressure lets idle chats other than the one on screen go without rewriting their files, saves that
/// fail are said in the banner (and not again for two minutes), and chats that couldn't be read are named at launch.
/// (SessionHealthTests: testADeletedChatLeavesNothingBehind, testAChatDeletedMidTurnLeavesNothingBehind,
/// testMemoryPressureLetsIdleChatsGoButNotTheOneOnScreen.)</summary>
public sealed class SessionHealthTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-health-{Guid.NewGuid():N}");
    private readonly FakeModelServer _server = new();

    public SessionHealthTests()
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cleaned eventually.
        }
    }

    private string LogFolder => Path.Combine(_dir, "log");

    private AgentHost MakeHost(string? queueFile = null)
    {
        var config = new AppConfig(Path.Combine(_dir, "settings.json"));
        config.Activate(new ProviderProfile(ProviderKind.OpenAICompat, "stub", "http://stub.test/v1", "stub-model"));
        config.Preset = PermissionPreset.FullAccess.RawValue();
        config.ComputerToolsEnabled = false;
        config.MemoryEnabled = false;
        return new AgentHost(config, new ConversationLog(LogFolder), Dispatcher.CurrentDispatcher,
            queueFile: queueFile ?? Path.Combine(_dir, "task-queue.json"),
            skillLocations: new SkillLocations(_dir, Path.Combine(_dir, "support")),
            vault: new CredentialVault(Path.Combine(_dir, "vault"), new MemoryBlobStore()),
            memory: new MemoryStore(Path.Combine(_dir, "memory")))
        {
            HttpHandlerForTesting = _server,
            RetryPolicy = new RetryPolicy { Delay = _ => TimeSpan.FromMilliseconds(50) },
            AttachmentsRootForTesting = Path.Combine(_dir, "attachments"),
        };
    }

    private string Project(string name)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(path);
        return path;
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

    private static List<string> Answers(SessionVM vm) =>
        vm.Entries.OfType<MessageEntryVM>().Where(m => m.Role == MessageRole.Assistant).Select(m => m.Text).ToList();

    /// <summary>Every per-chat dictionary, set and list the host keeps (its instance fields) that still mentions
    /// <paramref name="id"/>.</summary>
    private static List<string> FieldsMentioning(AgentHost host, string id)
    {
        var found = new List<string>();
        foreach (var field in typeof(AgentHost).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
        {
            // Kept on purpose: a deleted chat's draft is never written back by a late save (AgentHost.Composer.cs).
            if (field.Name == "_deletedDrafts") continue;
            var mentions = field.GetValue(host) switch
            {
                IDictionary map => map.Contains(id),
                ICollection<string> set => set.Contains(id),
                _ => false,
            };
            if (mentions) found.Add(field.Name);
        }
        return found;
    }

    private static bool Holds(AgentHost host, string field, string id) =>
        typeof(AgentHost).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host) is IDictionary map && map.Contains(id);

    // MARK: A deleted chat leaves nothing behind

    [Fact]
    public void ADeletedChatLeavesNothingBehind() => UiThread.Run(async () =>
    {
        var gate = new TaskCompletionSource();
        _server.Reset((_, index) => index == 1 ? new FakeReply.Gated(gate.Task, "First.") : new FakeReply.Text("Done."));
        var host = MakeHost();
        try
        {
            var vm = host.NewSession(Project("p1"));
            host.Send("hi", vm.Id);
            await WaitUntil("the turn to start", () => vm.Running && _server.Seen.Count == 1);
            Assert.NotNull(host.Steer(vm.Id, "and the tests")); // a steering inbox of its own
            gate.SetResult();
            await WaitUntil("everything to finish", () => !vm.Running && Answers(vm).Count >= 1);
            await Task.Delay(300);
            await WaitUntil("everything to finish", () => !vm.Running);
            host.SetGitSyncFor(vm.Id, off: true);
            Assert.NotEmpty(FieldsMentioning(host, vm.Id)); // it holds things while it lives

            host.DeleteSession(vm.Id);
            Assert.Empty(FieldsMentioning(host, vm.Id));
            // The chat log deletes on its writer, after what was queued: wait for that before asking it for the chat's rows.
            host.Log.Flush(wait: true);
            Assert.Empty(host.Log.LoadItems(vm.Id));
            Assert.False(File.Exists(Path.Combine(LogFolder, vm.Id + ".json")));
            host.FlushGatheredWrites();
            Assert.False(File.Exists(host.PromptStore.FilePath(vm.Id)));
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void AChatDeletedMidTurnLeavesNothingBehind() => UiThread.Run(async () =>
    {
        _server.Reset((_, _) => new FakeReply.Slow(TimeSpan.FromMilliseconds(400), "Too late."));
        var host = MakeHost();
        try
        {
            var vm = host.NewSession(Project("p2"));
            host.Send("hi", vm.Id);
            await WaitUntil("the request to go out", () => vm.Running && _server.Seen.Count == 1);
            host.DeleteSession(vm.Id);
            Assert.False(vm.Running);
            // The reply arrives after the chat went: nothing comes back.
            await Task.Delay(1_000);
            Assert.Empty(FieldsMentioning(host, vm.Id));
            // The chat log deletes on its writer, after what was queued: wait for that before asking it for the chat's rows.
            host.Log.Flush(wait: true);
            Assert.Empty(host.Log.LoadItems(vm.Id));
            Assert.False(File.Exists(Path.Combine(LogFolder, vm.Id + ".json")));
            Assert.DoesNotContain(host.Sessions, s => s.Id == vm.Id);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void AChatDeletedWhileItsMergeWaitsLeavesNothingBehind() => UiThread.Run(async () =>
    {
        var never = new TaskCompletionSource();
        _server.Reset((request, _) =>
            request.System.StartsWith("You are a focused subagent", StringComparison.Ordinal) ? new FakeReply.Gated(never.Task, "Nothing.")
            : request.Fresh ? new FakeReply.ToolCall("agent", """{"description":"look","prompt":"Look around","run_in_background":true}""")
            : new FakeReply.Text("Started one."));
        var host = MakeHost();
        host.Config.GitSyncEnabled = false;
        var git = new ScriptedGit(Path.Combine(_dir, "app"));
        host.Worktrees = git.Make();
        try
        {
            var vm = (await host.NewWorktreeChatAsync(git.Repo, "Feature"))!;
            host.SetWorktreeAutoMerge(vm, true);
            host.Send("look around", vm.Id);
            // Its turn is over, and the merge waits for the agent it started.
            await WaitUntil("the merge to wait", () => !vm.Running
                && vm.Entries.OfType<MessageEntryVM>().Any(m => m.Text == WorktreeAutoMerge.WaitsForBackgroundAgents));
            Assert.Contains("_mergesDue", FieldsMentioning(host, vm.Id));
            host.DeleteSession(vm.Id);
            await Task.Delay(300);
            Assert.Empty(FieldsMentioning(host, vm.Id));
            Assert.DoesNotContain(git.Calls, c => c.StartsWith("merge", StringComparison.Ordinal));
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    // MARK: Memory pressure

    [Fact]
    public void MemoryPressureLetsIdleChatsGoButNotTheOneOnScreen() => UiThread.Run(async () =>
    {
        var host = MakeHost();
        try
        {
            var background = host.NewSession(Project("bg"));
            host.Send("hello", background.Id);
            await WaitUntil("the background chat's turn", () => !background.Running && Answers(background).Count == 1);
            var onScreen = host.NewSession(Project("fg"));
            host.Send("hello", onScreen.Id);
            await WaitUntil("the on-screen chat's turn", () => !onScreen.Running && Answers(onScreen).Count == 1);
            host.SelectedId = onScreen.Id;
            Assert.True(Holds(host, "_transcripts", background.Id));
            Assert.True(Holds(host, "_engines", background.Id));
            var file = Path.Combine(LogFolder, background.Id + ".json");
            // (Chats are written a moment after they change: what was gathered is on disk first.)
            host.Log.Flush(wait: true);
            var before = File.ReadAllBytes(file);

            Assert.Equal(1, host.RelieveMemoryPressure());

            Assert.False(Holds(host, "_transcripts", background.Id));
            Assert.False(Holds(host, "_engines", background.Id));
            Assert.Equal(before, File.ReadAllBytes(file)); // nothing re-encoded or rewritten
            Assert.True(Holds(host, "_transcripts", onScreen.Id)); // the chat on screen keeps everything
            Assert.NotEmpty(onScreen.Entries);
            Assert.Equal(0, host.RelieveMemoryPressure()); // nothing left to let go

            // The chat let go still answers with its history: its transcript is rebuilt from its timeline.
            _server.Reset((_, _) => new FakeReply.Text("Again."));
            host.Send("and again", background.Id);
            await WaitUntil("the next turn", () => !background.Running && Answers(background).Count == 2);
            Assert.Contains("hello", _server.Seen.Last().AllUserText);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void AWorkingChatIsNeverLetGo() => UiThread.Run(async () =>
    {
        var gate = new TaskCompletionSource();
        _server.Reset((_, _) => new FakeReply.Gated(gate.Task, "Done."));
        var host = MakeHost();
        try
        {
            var working = host.NewSession(Project("busy"));
            var other = host.NewSession(Project("other"));
            host.SelectedId = other.Id;
            host.Send("work", working.Id);
            await WaitUntil("the turn to start", () => working.Running && _server.Seen.Count == 1);
            Assert.Equal(0, host.RelieveMemoryPressure());
            Assert.True(Holds(host, "_transcripts", working.Id));
            gate.SetResult();
            await WaitUntil("the turn to end", () => !working.Running);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    // MARK: Saves that didn't land

    [Fact]
    public void ASaveFailureIsSaidInTheBannerAndNotAgainForTwoMinutes() => UiThread.Run(async () =>
    {
        var host = MakeHost();
        var now = new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);
        host.SaveFailureClock = () => now;
        host.Banner = null;

        host.ReportSaveFailure("the task queue", "There is not enough space on the disk.");
        Assert.Equal($"Vision couldn't save the task queue: There is not enough space on the disk. Check that the disk has room and that {_dir} can be written to — until then, new work may not survive a restart.",
            host.Banner);
        host.Banner = null; // closed
        now += TimeSpan.FromSeconds(60);
        host.ReportSaveFailure("the task queue", "There is not enough space on the disk.");
        Assert.Null(host.Banner); // a repeat within two minutes raises no banner
        host.ReportSaveFailure("the prompt history", "Access is denied");
        Assert.StartsWith("Vision couldn't save the prompt history: Access is denied. Check", host.Banner); // another kind does
        host.Banner = null;
        now += TimeSpan.FromSeconds(61);
        host.ReportSaveFailure("the task queue", "There is not enough space on the disk.");
        Assert.NotNull(host.Banner);

        // A save that lands again takes its banner down, and the next failure speaks at once.
        host.ClearSaveFailure("the task queue");
        Assert.Null(host.Banner);
        host.ReportSaveFailure("the task queue", "There is not enough space on the disk.");
        Assert.NotNull(host.Banner);
        await Task.CompletedTask;
    });

    [Fact]
    public void AFailureReportedOffTheUiThreadReachesTheBanner() => UiThread.Run(async () =>
    {
        var host = MakeHost();
        host.Banner = null;
        await Task.Run(() => host.ReportSaveFailure("this conversation", new IOException("The device is not ready.")));
        await WaitUntil("the banner", () => host.Banner is not null);
        Assert.StartsWith("Vision couldn't save this conversation: The device is not ready.", host.Banner);
    });

    [Fact]
    public void AQueueThatCantBeWrittenSaysSoInTheBanner() => UiThread.Run(async () =>
    {
        // A file where the queue's folder should be.
        var blocker = Path.Combine(_dir, "blocked");
        File.WriteAllText(blocker, "not a folder");
        var host = MakeHost(queueFile: Path.Combine(blocker, "task-queue.json"));
        host.Banner = null;
        var vm = host.NewSession(Project("q"));
        host.Queue.Add("Later", chatId: vm.Id);
        host.Queue.Flush();
        await WaitUntil("the banner", () => host.Banner is not null);
        Assert.StartsWith("Vision couldn't save the task queue: ", host.Banner);
    });

    [Fact]
    public void ChatsThatCouldntBeReadAreNamedAtLaunch() => UiThread.Run(async () =>
    {
        Directory.CreateDirectory(LogFolder);
        File.WriteAllText(Path.Combine(LogFolder, "bad.json"), "{ not a chat");
        var host = MakeHost();
        Assert.Equal($"1 chat couldn't be read and isn't in the sidebar. The file is untouched in {LogFolder} (bad.json).", host.Banner);
        Assert.True(File.Exists(Path.Combine(LogFolder, "bad.json")));

        Assert.Equal($"4 chats couldn't be read and aren't in the sidebar. The files are untouched in C:\\x (a.json, b.json, c.json, …).",
            AgentHost.UnreadableChatsText([@"C:\x\a.json", @"C:\x\b.json", @"C:\x\c.json", @"C:\x\d.json"], @"C:\x"));
        Assert.Null(AgentHost.UnreadableChatsText([], LogFolder));
        await Task.CompletedTask;
    });

    [Fact]
    public void BeforeTheAppWatchesASaveFailureIsOnlyLogged()
    {
        // No app running (tests, the self-test): reporting through AppHealth never throws.
        AppHealth.ReportSaveFailure("your automations", new IOException("disk full"));
        AppHealth.ClearSaveFailure("your automations");
    }
}
