using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;
using Vision.Core.Tests.Soak;

namespace Vision.App.Tests;

// MARK: - One very long chat
//
// One chat grown to VISION_SOAK_TURNS turns through the send path, with no faults and no pacing and a context window big enough
// that nothing is compacted away (the worst case: the whole history goes with every request): how the cost of a turn grows
// with the chat's length, how big its requests and its file get, and what reopening it costs — reading the log at launch,
// loading the chat's rows, replaying them into a timeline and a model transcript, and a second host hydrating it on the UI
// thread (what sending into a chat that isn't loaded yet does).

public sealed partial class SoakTests
{
    [SoakFact]
    public void SoakLongHistory() =>
        UiThread.Run(async () =>
        {
            try
            {
                await LongHistoryAsync();
            }
            finally
            {
                await CleanUpAsync();
            }
        }, Budget(TimeSpan.FromMinutes(90)));

    private async Task LongHistoryAsync()
    {
        var turns = SoakKnobs.Turns;
        var server = _server = new SoakModelServer(SoakFaults.None, SoakScript.Mixed, tokensPerSecond: 0, contextWindow: 2_000_000,
                                                   shell: AgentShell.Default.Kind);
        server.Start();
        var host = MakeHost(2_000_000);
        var dispatcher = Dispatcher.CurrentDispatcher;
        using var lag = new LagMonitor(action => dispatcher.BeginInvoke(DispatcherPriority.Input, action));
        lag.Start();
        using var stopGates = new CancellationTokenSource();
        var gates = AnswerGatesAsync(host, () => { }, stopGates.Token);
        var ws = Workspace("long");
        host.AdoptProject(ws);
        var vm = host.NewSession(ws);
        Say($"long start turns={turns}");

        var perTurn = new List<double>();
        var memoryAtStart = await Task.Run(ProcessProbe.MemoryMB);
        for (var i = 0; i < turns; i++)
        {
            var clock = Stopwatch.StartNew();
            host.Send($"Long chat turn {i}: look around and report.", vm.Id);
            // The send was taken: the turn is running when Send returns (a refusal leaves a note instead).
            Assert.True(vm.Running, $"turn {i} was not sent: {(vm.Entries.Count > 0 && vm.Entries[^1] is MessageEntryVM m ? m.Text : "")}");
            await Pause(5);
            while (vm.Running) await Pause(5);
            perTurn.Add(clock.Elapsed.TotalSeconds);
            await Settle();
            if ((i + 1) % 25 == 0)
            {
                var (memory, logBytes) = await Task.Run(() => (ProcessProbe.MemoryMB(), ProcessProbe.FolderBytes(LogDir)));
                Say(SoakReport.LongProgressLine(i + 1, vm.Entries.Count, perTurn.TakeLast(25).ToList(), lag.TakeWindowMax(), memory,
                                                server.Stats.LastRequestBytes, logBytes / 1_048_576.0));
            }
        }
        var entries = vm.Entries.Count;
        var flushClock = Stopwatch.StartNew();
        host.Log.Flush(wait: true);
        var flush = flushClock.Elapsed.TotalSeconds;
        var chatFile = new FileInfo(host.Log.StoredPath(vm.Id));
        var chatFileBytes = chatFile.Exists ? chatFile.Length : 0;
        var storedBytes = host.Log.StoredSize(vm.Id);

        // Reopen: what launching the app again and clicking the chat costs.
        var clockInit = Stopwatch.StartNew();
        var reopened = new ConversationLog(LogDir);
        var logInit = clockInit.Elapsed.TotalSeconds;
        var clockLoad = Stopwatch.StartNew();
        var rows = reopened.LoadItems(vm.Id);
        var loadItems = clockLoad.Elapsed.TotalSeconds;
        var clockReplay = Stopwatch.StartNew();
        var replayed = host.ReplayEntries(rows, vm.Id);
        var replayEntries = clockReplay.Elapsed.TotalSeconds;
        var clockMessages = Stopwatch.StartNew();
        var messages = AgentHost.ReplayMessages(replayed);
        var replayMessages = clockMessages.Elapsed.TotalSeconds;
        // The whole host path: a second host over the same folder, hydrating the chat on the UI thread. A newer, empty chat is
        // the one a relaunch opens, so the long one is still unread when it is hydrated here.
        host.NewSession(ws, select: false);
        host.StopAll();
        host.Log.Flush(wait: true);
        var second = MakeHost(2_000_000);
        var again = second.Session(vm.Id);
        if (again is { Loaded: true }) Say("long note: the chat was already loaded when the second host opened; hydrate(main) is only the rest");
        var clockHydrate = Stopwatch.StartNew();
        if (again is not null) second.Hydrate(again);
        var hydrate = clockHydrate.Elapsed.TotalSeconds;

        stopGates.Cancel();
        await gates;
        lag.Stop();
        var stats = server.Stats;
        foreach (var line in SoakReport.LongSummaryLines(new SoakLongReport
        {
            Turns = turns,
            Entries = entries,
            PerTurn = perTurn,
            MemoryAtStart = memoryAtStart,
            MemoryAtEnd = await Task.Run(ProcessProbe.MemoryMB),
            LastRequestBytes = stats.LastRequestBytes,
            LargestRequestBytes = stats.LargestRequestBytes,
            ChatFileBytes = chatFileBytes,
            StoredBytes = storedBytes,
            FlushSeconds = flush,
            LogInitSeconds = logInit,
            LoadItemsSeconds = loadItems,
            ReplayEntriesSeconds = replayEntries,
            ReplayMessagesSeconds = replayMessages,
            Messages = messages.Count,
            HydrateSeconds = hydrate,
            HydratedEntries = again?.Entries.Count ?? -1,
            Lag = lag.Summary(),
        }))
        {
            Say(line);
        }
        second.StopAll();
        await HoldAsync("long ");
    }
}
