using System.IO;
using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>Ported from SessionHealthTests.swift, ShellResponsivenessTests.swift and ConversationLogDiskTests.swift: a chat's
/// timeline is read when it is opened (a long one off the UI thread, landing in one change), chats opened long ago let it go
/// while keeping the model's exact transcript, and idle chats let their memory go when their work ends or memory runs low.</summary>
public sealed class ChatMemoryTests : RunControlHarness
{
    private string LogFolder => Path.Combine(Dir, "log");

    private static DateTimeOffset At(int seconds) => DateTimeOffset.FromUnixTimeSeconds(1_700_000_000 + seconds);

    /// <summary>Chats on disk before the app launches, each with <c>rows</c> rows ("hi", "hello" for two; long text otherwise).</summary>
    private void Seed(params (string Id, int UpdatedAt, int Rows)[] chats)
    {
        var log = new ConversationLog(LogFolder);
        foreach (var (id, updatedAt, count) in chats)
        {
            var rows = Enumerable.Range(0, count).Select(i => new LogItemRow(id, i, i % 2 == 0 ? "user" : "assistant",
                count == 2 ? (i == 0 ? "hi" : "hello") : $"{i} " + new string('w', 400), null, null, null, false, At(updatedAt))).ToList();
            log.Import(new LogSession { Id = id, Title = id, UpdatedAt = At(updatedAt), Preset = "fullAccess" }, rows);
        }
        log.Flush(wait: true);
    }

    /// <summary>Launch on the seeded folders and run <paramref name="body"/> on a UI thread.</summary>
    private void Launch(Func<AgentHost, Task> body) => UiThread.Run(async () =>
    {
        var host = MakeHost();
        try
        {
            await body(host);
        }
        finally
        {
            host.StopAll();
            host.StopWatchingKeepAwake();
            host.Log.Flush(wait: true);
            await Task.Delay(50);
        }
    });

    private static async Task Ask(AgentHost host, SessionVM vm, string text)
    {
        var answers = Texts(vm, MessageRole.Assistant).Count;
        host.Send(text, vm.Id);
        await WaitUntil($"an answer to “{text}”", () => !vm.Running && Texts(vm, MessageRole.Assistant).Count > answers);
    }

    // MARK: Letting go

    [Fact]
    public void ReleasingATimelineKeepsTheTranscriptAndTheShieldLine() => Run(async host =>
    {
        var vm = Chat(host);
        await Ask(host, vm, "first");
        await Ask(host, vm, "second");
        var answers = vm.Entries.OfType<MessageEntryVM>().Where(m => m.IsAssistant).ToList();
        Assert.Equal(2, answers.Count);
        // The shield's line under the second answer, as a turn through the shield leaves it (on screen and in the log).
        answers[1].Shield = "Masked 1 email before sending to stub";
        host.Log.UpdateLast(vm.Id, "assistant", r => r with { ArgSummary = "Masked 1 email before sending to stub" });
        var transcript = host.TranscriptOf(vm.Id);
        Assert.NotNull(transcript);
        host.SelectedId = null;

        Assert.True(host.ReleaseTimeline(vm));
        Assert.False(vm.Loaded);
        Assert.Empty(vm.Entries);
        Assert.Same(transcript, host.TranscriptOf(vm.Id)); // the agent keeps exactly what it saw, not a replay of the timeline
        Assert.False(host.HoldsEngine(vm.Id));             // the engine is rebuilt as it was

        host.Hydrate(vm);
        var reloaded = vm.Entries.OfType<MessageEntryVM>().Where(m => m.IsAssistant).ToList();
        Assert.Equal(2, reloaded.Count);
        Assert.Equal("Masked 1 email before sending to stub", reloaded[1].Shield); // the line comes back on the same answer
        Assert.Null(reloaded[0].Shield);
        Assert.Same(transcript, host.TranscriptOf(vm.Id)); // reopening doesn't replace it

        // Carrying on works as before.
        await Ask(host, vm, "third");
        Assert.Equal(3, Texts(vm, MessageRole.Assistant).Count);
    });

    [Fact]
    public void ChatsOpenedLongAgoLetTheirTimelinesGo()
    {
        var count = AgentHost.OpenedChatsKept + 3;
        Seed(Enumerable.Range(0, count).Select(i => ($"c{i}", 1000 + i, 2)).ToArray());
        Launch(host =>
        {
            var ordered = Enumerable.Range(0, count).Select(i => host.Sessions.Single(s => s.Id == $"c{i}")).ToList();
            var busy = ordered[1];
            foreach (var vm in ordered)
            {
                host.SelectedId = vm.Id;
                host.Hydrate(vm);
                host.RememberOpened(vm);
                if (vm == busy) vm.Running = true;
            }
            Assert.False(ordered[0].Loaded); // opened long ago: its timeline went
            Assert.Empty(ordered[0].Entries);
            Assert.Null(host.Log.ItemsInMemory("c0")); // and the log's copy with it
            Assert.True(busy.Loaded);        // a working chat keeps its timeline
            Assert.True(ordered[count - 1].Loaded);
            Assert.True(ordered[count - AgentHost.OpenedChatsKept].Loaded);
            // Opened again, it reads back as it was.
            host.Hydrate(ordered[0]);
            Assert.Equal(["hi", "hello"], ordered[0].Entries.OfType<MessageEntryVM>().Select(m => m.Text));
            busy.Running = false;
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void ANoticeShownWhileTheTimelineWasAwayIsShownOnce() => Run(async host =>
    {
        var vm = Chat(host);
        await Ask(host, vm, "hello");
        host.SelectedId = null;
        Assert.True(host.ReleaseTimeline(vm));
        // Shown and recorded while it was let go (the way most notices are), and one only shown.
        vm.Note("Heads up");
        host.Log.RecordItem(vm.Id, "notice", "Heads up");
        vm.Note("Only on screen");
        host.Hydrate(vm);
        var notices = Texts(vm, MessageRole.Notice);
        Assert.Single(notices, n => n == "Heads up");
        Assert.Equal("Only on screen", notices[^1]);
        Assert.Equal(["hello"], Texts(vm, MessageRole.User));
    });

    [Fact]
    public void AnAutomationRunLetsItsMemoryGoWhenItEnds() => Run(async host =>
    {
        host.StartAutomations(Path.Combine(Dir, "automations.json"), tick: false);
        var automation = new Automation { Name = "Digest", Prompt = "summarize", Schedule = new AutomationSchedule.Cron("0 3 * * *", "UTC"), ProjectPath = Project() };
        host.PutAutomation(automation);
        var before = host.Sessions.Select(s => s.Id).ToHashSet();
        Assert.True(host.RunAutomation(automation.Id, null));
        await WaitUntil("its chat", () => host.Sessions.Any(s => !before.Contains(s.Id)));
        var vm = host.Sessions.First(s => !before.Contains(s.Id));
        await WaitUntil("the run to end and let its memory go", () => host.AutomationChatIds.Count == 0 && !vm.Loaded);
        Assert.False(host.HoldsTranscript(vm.Id));
        Assert.False(host.HoldsEngine(vm.Id));
        host.Hydrate(vm);
        Assert.Contains(vm.Entries, e => e is MessageEntryVM { IsAssistant: true }); // and it reads back when opened
    });

    [Fact]
    public void ATaskListThatRanDryInAChatNobodyIsLookingAtLetsItsMemoryGo() => Run(async host =>
    {
        var chat = Chat(host, select: false);
        host.QueueAdd(chat.Id, "Task A", "do a");
        host.StartQueue(chat.Id);
        await WaitUntil("the list done and its memory let go", () => !host.IsQueueRunning(chat.Id) && !chat.Loaded);
        Assert.False(host.HoldsTranscript(chat.Id));
        host.Hydrate(chat);
        Assert.Contains(chat.Entries, e => e is MessageEntryVM { IsAssistant: true });
    });

    [Fact]
    public void MemoryPressureLetsIdleChatsGoButNotTheOneOnScreen() => Run(async host =>
    {
        var background = Chat(host);
        await Ask(host, background, "hello");
        var onScreen = Chat(host);
        await Ask(host, onScreen, "hello");
        Assert.Equal(onScreen.Id, host.SelectedId);
        host.Log.Flush(wait: true);
        var file = host.Log.StoredPath(background.Id);
        var before = File.ReadAllBytes(file);

        // A chat clicked past (its timeline let go, its transcript kept) gives that up too.
        var clickedPast = Chat(host);
        await Ask(host, clickedPast, "hello");
        host.SelectedId = onScreen.Id;
        Assert.True(host.ReleaseTimeline(clickedPast));
        Assert.True(host.HoldsTranscript(clickedPast.Id));
        host.Log.Flush(wait: true);

        Assert.True(host.ReleaseIdleTimelines() >= 2);
        Assert.False(host.HoldsTranscript(clickedPast.Id));
        host.Log.Flush(wait: true);
        Assert.Equal(before, File.ReadAllBytes(file)); // nothing is re-encoded and rewritten while memory is tight
        Assert.False(background.Loaded);
        Assert.False(host.HoldsTranscript(background.Id));
        Assert.True(onScreen.Loaded); // the chat on screen stays
        Assert.NotEmpty(onScreen.Entries);
    });

    // MARK: Loading

    [Fact]
    public void ALongChatLoadsInTheBackgroundInOneChange()
    {
        Seed(("new", 3000, 0), ("long", 1000, 600));
        Launch(async host =>
        {
            var vm = host.Sessions.Single(s => s.Id == "long");
            Assert.False(vm.Loaded);
            Assert.True(host.Log.StoredSize("long") > AgentHost.BackgroundReadThreshold);
            var changes = 0;
            vm.Entries.CollectionChanged += (_, _) => changes++;
            host.HydrateAsync(vm);
            Assert.False(vm.Loaded); // the click doesn't wait for the file
            Assert.True(host.IsLoadingInBackground("long"));
            await WaitUntil("loaded", () => vm.Loaded);
            Assert.Equal(600, vm.Entries.Count);
            Assert.Equal(1, changes); // one change, not one per row
            Assert.Equal(600, host.Log.ItemsInMemory("long")?.Count);
            Assert.True(host.HoldsTranscript("long"));
        });
    }

    [Fact]
    public void ABackgroundLoadStepsAsideWhenTheChatWasLoadedMeanwhile()
    {
        Seed(("new", 3000, 0), ("long", 1000, 600));
        Launch(async host =>
        {
            var vm = host.Sessions.Single(s => s.Id == "long");
            host.HydrateAsync(vm);
            host.Hydrate(vm); // a message sent before the read finished
            Assert.True(vm.Loaded);
            vm.Note("after");
            await WaitUntil("the background read back", () => !host.IsLoadingInBackground("long"));
            await Task.Delay(100);
            Assert.Equal(601, vm.Entries.Count); // nothing replayed twice, nothing added lost
        });
    }

    [Fact]
    public void ASmallChatLoadsAtOnce()
    {
        Seed(("new", 3000, 0), ("small", 1000, 2));
        Launch(host =>
        {
            var vm = host.Sessions.Single(s => s.Id == "small");
            host.HydrateAsync(vm);
            Assert.True(vm.Loaded);
            Assert.Equal(2, vm.Entries.Count);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void LaunchReadsOnlyTheChatOnScreen()
    {
        Seed(("shown", 3000, 2), ("other", 1000, 2));
        Launch(host =>
        {
            Assert.Equal("shown", host.SelectedId);
            Assert.True(host.Sessions.Single(s => s.Id == "shown").Loaded);
            Assert.False(host.Sessions.Single(s => s.Id == "other").Loaded);
            Assert.Null(host.Log.ItemsInMemory("other")); // its rows aren't read until it is opened
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void AnAwaitedLoadReadsALongChatOffTheUiThread() => Run(async host =>
    {
        var vm = host.NewSession(null, select: false);
        string Output(int index) => string.Concat(Enumerable.Repeat($"line {index}: " + new string('x', 70) + "\n", 250));
        for (var index = 0; index < 40; index++)
        {
            host.Log.RecordItem(vm.Id, "user", $"do step {index}");
            host.Log.RecordItem(vm.Id, "tool", "ran it", toolName: "run_shell_command", argSummary: $"make {index}", output: Output(index));
            host.Log.RecordItem(vm.Id, "assistant", "done.");
        }
        host.Log.Flush(wait: true);
        host.Log.Release(vm.Id);
        vm.ReplaceEntries([]);
        vm.Loaded = false;
        Assert.True(host.Log.StoredSize(vm.Id) > AgentHost.BackgroundReadThreshold, "the kept output counts toward the size");

        await host.HydrateAwaitedAsync(vm);
        Assert.True(vm.Loaded);
        var tools = vm.Entries.OfType<ToolEntryVM>().ToList();
        Assert.Equal(40, tools.Count);
        Assert.Equal(Output(39), tools[^1].Output);
    });
}
