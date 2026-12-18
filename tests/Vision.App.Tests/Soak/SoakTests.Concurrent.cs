using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;
using Vision.Core.Tests.Soak;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

// MARK: - 20 chats at once
//
// One driver per chat sends a prompt, waits for the turn to end and sends the next; now and then it presses Stop part-way.
// Every 5 s a sample of the process (memory, handles, threads, children, consoles, CPU, what was written, UI lag) and of every
// chat (a chat whose timeline, text, retry, status and questions haven't changed for 2 minutes while it runs is stuck). Then
// Stop all, as quitting would, and see that everything lets go; then what reopening every chat costs. Only what must never
// happen fails the test: a stuck chat, a program outliving Stop, a UI freeze of 2 s or more, and (PTY variant) a console kept
// by a program that exited, CPU spent while idle, or a console outliving Stop all.

public sealed partial class SoakTests
{
    /// <summary>One chat's driver and what was seen of it.</summary>
    private sealed class SessionTrack(int index, SessionVM vm, DateTime started)
    {
        public int Index { get; } = index;
        public SessionVM Vm { get; } = vm;
        public int TurnsStarted { get; set; }
        public int TurnsDone { get; set; }
        public int TurnsStopped { get; set; }
        public int RefusedSends { get; set; }
        public List<double> TurnSeconds { get; } = [];
        public int ErrorsScanned { get; set; }
        public SoakProgress Progress { get; } = new(started);
    }

    [SoakFact]
    public void SoakConcurrentSessions() => RunConcurrentSoak(SoakScript.Mixed);

    /// <summary>The same chats driving process_start, process_read and process_stop instead: programs that exit on their own, a
    /// build-like loop, servers that are read and stopped (one ignores Ctrl+C), and a watcher left running in every fifth chat.
    /// After the chats go quiet, a program that exited must hold no console host, and the app must be near idle.</summary>
    [SoakFact]
    public void SoakPtySessions() => RunConcurrentSoak(SoakScript.Pty);

    private void RunConcurrentSoak(SoakScript script) =>
        UiThread.Run(async () =>
        {
            try
            {
                await ConcurrentSoakAsync(script);
            }
            finally
            {
                await CleanUpAsync();
            }
        }, Budget(TimeSpan.FromMinutes(SoakKnobs.Minutes + 6)));

    private async Task ConcurrentSoakAsync(SoakScript script)
    {
        var pty = script == SoakScript.Pty;
        var tag = pty ? "pty " : "";
        var minutes = SoakKnobs.Minutes;
        var sessionCount = SoakKnobs.Sessions;
        var shell = AgentShell.Default;
        var server = _server = new SoakModelServer(new SoakFaults { StallSeconds = SoakKnobs.StallSeconds }, script,
                                                   SoakKnobs.TokensPerSecond, contextWindow: 64_000, shell: shell.Kind);
        server.Start();
        var host = MakeHost(64_000);
        var dispatcher = Dispatcher.CurrentDispatcher;
        using var lag = new LagMonitor(action => dispatcher.BeginInvoke(DispatcherPriority.Input, action));
        lag.Start();
        var gatesAnswered = 0;
        using var stopGates = new CancellationTokenSource();
        var gates = AnswerGatesAsync(host, () => gatesAnswered++, stopGates.Token);

        var started = DateTime.UtcNow;
        var tracks = new List<SessionTrack>();
        for (var i = 0; i < sessionCount; i++)
        {
            var ws = Workspace($"s{i}");
            // The first chat's folder is the project open in the window.
            if (i == 0) host.AdoptProject(ws);
            tracks.Add(new SessionTrack(i, host.NewSession(ws, select: i == 0), started));
        }
        var errorCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        void ScanErrors(SessionTrack t)
        {
            var entries = t.Vm.Entries;
            if (t.ErrorsScanned > entries.Count) t.ErrorsScanned = 0;
            for (var i = t.ErrorsScanned; i < entries.Count; i++)
            {
                if (entries[i] is not MessageEntryVM { Role: MessageRole.Error } error) continue;
                var key = SoakReport.ErrorKey(error.Text);
                errorCounts[key] = errorCounts.GetValueOrDefault(key) + 1;
            }
            t.ErrorsScanned = entries.Count;
        }

        var end = started.AddMinutes(minutes);
        var start = await Task.Run(ProcessProbe.Take);
        var ptys0 = start.Consoles;
        var kids0 = start.Children;
        Say($"{tag}note: Windows — fds = handles, ptys = console hosts this process started (one per ConPTY), zombies always 0, "
            + "mem = private bytes, diskWrittenMB = every byte written through Windows I/O (files, pipes, consoles; not only the disk), "
            + "mainLag = an action posted to the UI thread at Input priority; the fake server runs in this process (its sockets, "
            + "buffers and pool threads count toward memory, handles and threads)");
        Say(FormattableString.Invariant(
            $"{tag}start script={script.ToString().ToLowerInvariant()} sessions={sessionCount} minutes={SoakReport.SwiftDouble(minutes)} tps={SoakReport.SwiftDouble(server.TokensPerSecond)} port={server.Port} cpus={Environment.ProcessorCount} ramGB={GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >> 30} shell={shell.DisplayName} childrenAtStart={kids0} consolesAtStart={ptys0}"));

        // One driver per chat: send a prompt, wait for the turn to end, send the next. Now and then Stop part-way.
        using var stopDrivers = new CancellationTokenSource();
        var cancel = stopDrivers.Token;
        async Task DriveAsync(SessionTrack t)
        {
            // Stagger the starts a little, like a person opening chats.
            await Pause(t.Index * 150, cancel);
            while (DateTime.UtcNow < end && !cancel.IsCancellationRequested)
            {
                if (t.Vm.Running)
                {
                    await Pause(200, cancel);
                    continue;
                }
                var prompt = $"Turn {t.TurnsStarted} of chat {t.Index}: check the workspace, run what is needed, and report.";
                host.Send(prompt, t.Vm.Id);
                // Send takes the message (the turn is running when it returns) or refuses it with a note.
                if (!t.Vm.Running)
                {
                    t.RefusedSends++;
                    await Pause(500, cancel);
                    continue;
                }
                t.TurnsStarted++;
                var turnStart = DateTime.UtcNow;
                double? stopAfter = Random.Shared.NextDouble() < 0.03 ? 0.5 + Random.Shared.NextDouble() * 3.5 : null;
                var stopped = false;
                var watch = new SoakTurnWatch(Signature(t.Vm), t.Vm.Entries.Count, turnStart);
                await Pause(50, cancel);
                while (t.Vm.Running && !cancel.IsCancellationRequested)
                {
                    var now = DateTime.UtcNow;
                    watch.Observe(Signature(t.Vm), t.Vm.Retry?.Reason, now);
                    if (stopAfter is { } stopAt && !stopped && (now - turnStart).TotalSeconds > stopAt)
                    {
                        host.StopSession(t.Vm.Id);
                        stopped = true;
                    }
                    await Pause(100, cancel);
                }
                if (stopped) t.TurnsStopped++;
                t.TurnsDone++;
                var took = (DateTime.UtcNow - turnStart).TotalSeconds;
                t.TurnSeconds.Add(took);
                if (watch.SlowTurnLine(t.Index, took, stopped, watch.TurnRows(t.Vm.Entries).Select(EntryOf).ToList()) is { } slow) Say(slow);
                ScanErrors(t);
                await Settle();
            }
        }
        var drivers = tracks.Select(DriveAsync).ToList();

        // Sampling, every 5 s on a schedule.
        var samples = new List<SoakSample>();
        var stuckEvents = new List<string>();
        var disk0 = start.IoBytesWritten;
        var logWritten0 = host.Log.BytesWritten;
        var cpu0 = start.CpuSeconds;
        var nextSample = started;
        var lastCpu = (T: 0.0, S: 0.0);
        while (DateTime.UtcNow < end.AddSeconds(1))
        {
            nextSample = nextSample.AddSeconds(5);
            var wait = nextSample - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) await Pause(wait.TotalMilliseconds);
            var now = DateTime.UtcNow;
            var nowOffset = DateTimeOffset.Now;
            foreach (var t in tracks)
            {
                var vm = t.Vm;
                if (t.Progress.Observe(Signature(vm), vm.Running, ExplainsSilence(vm, nowOffset), now) is not { } idle) continue;
                var stuck = SoakReport.StuckLine(t.Index, idle, vm.Activity, vm.Retry?.Attempt, vm.Retry?.Reason, vm.PendingGates.Count,
                                                 vm.RunningTool?.Name, vm.Entries.Count, (now - started).TotalSeconds);
                stuckEvents.Add(stuck);
                Say(stuck);
            }
            // The chats are read here, on the UI thread; the process off it, so the sample doesn't add to the lag it measures.
            var turns = tracks.Sum(t => t.TurnsDone);
            var running = tracks.Count(t => t.Vm.Running);
            var entries = tracks.Sum(t => t.Vm.Entries.Count);
            var lagMax = lag.TakeWindowMax();
            var (reading, logBytes, processes, live) = await Task.Run(() =>
            {
                var all = ProcessManager.Shared.All();
                return (ProcessProbe.Take(), ProcessProbe.FolderBytes(LogDir), all.Count, all.Count(p => p.IsRunning));
            });
            var elapsed = (now - started).TotalSeconds;
            var cpuNow = reading.CpuSeconds - cpu0;
            var cpuPct = 100 * (cpuNow - lastCpu.S) / Math.Max(0.001, elapsed - lastCpu.T);
            lastCpu = (elapsed, cpuNow);
            var sample = new SoakSample(elapsed, reading.MemoryMB, reading.Handles, reading.Threads, reading.Children, Zombies: 0, lagMax,
                turns, running, entries, (reading.IoBytesWritten - disk0) / 1_048_576.0, logBytes / 1_048_576.0, cpuNow, cpuPct,
                reading.Consoles, live, processes, (host.Log.BytesWritten - logWritten0) / 1_048_576.0, reading.WorkingSetMB,
                reading.ManagedMB, reading.GdiObjects, reading.UserObjects);
            samples.Add(sample);
            Say(SoakReport.SampleLine(tag, sample, server.Stats));
        }
        stopDrivers.Cancel();

        // PTY script: let every chat finish (Stop in a chat leaves its background programs running, as it does for the person),
        // then a quiet spell. What is left is the watchers left running on purpose and the exited programs still listed for
        // reading; neither may spin a core, and only the live ones may hold a console.
        SoakQuietSpell? quiet = null;
        if (pty)
        {
            foreach (var t in tracks.Where(t => t.Vm.Running)) host.StopSession(t.Vm.Id);
            await WaitForIdle(tracks, 60);
            await Pause(3000);
            var cpuA = await Task.Run(ProcessProbe.CpuSeconds);
            var clock = Stopwatch.StartNew();
            await Pause(10_000);
            var (cpuB, family, all, running) = await Task.Run(() =>
            {
                var listed = ProcessManager.Shared.All();
                return (ProcessProbe.CpuSeconds(), ProcessProbe.Children(), listed.Count, listed.Count(p => p.IsRunning));
            });
            quiet = new SoakQuietSpell(100 * (cpuB - cpuA) / clock.Elapsed.TotalSeconds, family.Consoles - ptys0, running, all - running,
                                       family.Total);
        }

        // Wind down: Stop all, as quitting would ("Stop all" also ends the programs the chats started), and see that it all lets go.
        var windClock = Stopwatch.StartNew();
        host.StopAll();
        await WaitForIdle(tracks, 60);
        var windDown = windClock.Elapsed.TotalSeconds;
        foreach (var t in tracks) ScanErrors(t);
        var flushClock = Stopwatch.StartNew();
        host.Log.Flush(wait: true);
        var flushSeconds = flushClock.Elapsed.TotalSeconds;
        await Pause(3000);
        var after = await Task.Run(ProcessProbe.Take);
        // The Mac measures 3 s after Stop all. A console host can take a moment longer to close after its program was ended:
        // it is given up to 10 s more (and the wait is reported), so only one that never goes fails the test.
        var lateClock = Stopwatch.StartNew();
        while ((after.Children > kids0 || after.Consoles > ptys0) && lateClock.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Pause(250);
            after = await Task.Run(ProcessProbe.Take);
        }
        if (lateClock.Elapsed > TimeSpan.FromSeconds(0.2))
            Say(FormattableString.Invariant($"{tag}note: child processes took {3 + lateClock.Elapsed.TotalSeconds:F1}s to go after Stop all"));
        var ptysAfter = after.Consoles - ptys0;

        // Relaunch cost: what reading every chat's file back takes (the log is opened at launch), and what opening the longest
        // chat costs (its rows read and replayed into a timeline).
        var reopenClock = Stopwatch.StartNew();
        var reopened = new ConversationLog(LogDir);
        var reopenSeconds = reopenClock.Elapsed.TotalSeconds;
        var longest = tracks.MaxBy(t => t.Vm.Entries.Count)!;
        var loadClock = Stopwatch.StartNew();
        var rows = reopened.LoadItems(longest.Vm.Id);
        var replayed = host.ReplayEntries(rows, longest.Vm.Id);
        var loadSeconds = loadClock.Elapsed.TotalSeconds;

        stopGates.Cancel();
        await gates;
        await Task.WhenAll(drivers);
        lag.Stop();
        var lagSummary = lag.Summary();
        foreach (var line in SoakReport.SummaryLines(new SoakRunReport
        {
            Tag = tag,
            Samples = samples,
            MemoryAfterStop = after.MemoryMB,
            FdsAfterStop = after.Handles,
            KidsAfterStop = after.Children,
            PtysAtStart = ptys0,
            PtysAfterStop = ptysAfter,
            Lag = lagSummary,
            TurnsPerSession = tracks.Select(t => t.TurnsDone).ToList(),
            TurnsStopped = tracks.Sum(t => t.TurnsStopped),
            RefusedSends = tracks.Sum(t => t.RefusedSends),
            TurnSeconds = tracks.SelectMany(t => t.TurnSeconds).ToList(),
            LongestNoProgress = tracks.Max(t => t.Progress.LongestNoProgress),
            LongestUnexplained = tracks.Max(t => t.Progress.LongestUnexplained),
            StuckEvents = stuckEvents,
            WindDownSeconds = windDown,
            FlushSeconds = flushSeconds,
            GatesAnswered = gatesAnswered,
            Quiet = quiet,
            Minutes = minutes,
            ReopenSeconds = reopenSeconds,
            LongestChatEntries = longest.Vm.Entries.Count,
            LongestChatRows = rows.Count,
            LoadSeconds = loadSeconds,
            Replayed = replayed.Count,
            Server = server.Stats,
            Errors = errorCounts,
        }))
        {
            Say(line);
        }

        // Every sample, for plotting.
        var csvPath = Path.Combine(SoakKnobs.OutputFolder, pty ? "vision-soak-pty-samples.csv" : "vision-soak-samples.csv");
        try
        {
            Directory.CreateDirectory(SoakKnobs.OutputFolder);
            await File.WriteAllTextAsync(csvPath, SoakReport.Csv(samples));
            Say($"{tag}csv {csvPath}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Say($"{tag}csv not written ({error.Message})");
        }

        await HoldAsync(tag);

        // Hard failures only for what must never happen; everything else is a number to read.
        Assert.True(stuckEvents.Count == 0, $"chats stopped making progress: {string.Join("; ", stuckEvents)}");
        // Measured against the start: the test host may have a console host of its own.
        Assert.True(after.Children - kids0 <= 0, $"child processes outlived Stop ({after.Children} now, {kids0} at the start)");
        Assert.True(lagSummary.Max < 2000, string.Create(CultureInfo.InvariantCulture, $"the UI thread froze for 2 s or more ({lagSummary.Max:F0} ms)"));
        if (quiet is { } spell)
        {
            Assert.True(server.Stats.ProcessStarts > 0, "the PTY script never started a process");
            // Each live program holds its console host; an exited one holds nothing. Slack of 2 for a program caught between
            // exiting and its console closing.
            Assert.True(spell.Ptys <= spell.Live + 2, $"exited background processes kept their console ({spell.Ptys} held, {spell.Live} live)");
            // Idle: a few watchers printing every 5 s. One reader spinning on a dead console alone is a whole core.
            Assert.True(spell.CpuPct < 50, string.Create(CultureInfo.InvariantCulture, $"a quiet app with exited background processes is using CPU ({spell.CpuPct:F1}%)"));
            Assert.True(ptysAfter <= 0, $"consoles outlived Stop all ({ptysAfter} above the start)");
        }
    }

    /// <summary>Wait until no chat is running, for at most <paramref name="seconds"/>.</summary>
    private static async Task WaitForIdle(IReadOnlyList<SessionTrack> tracks, double seconds)
    {
        var clock = Stopwatch.StartNew();
        while (tracks.Any(t => t.Vm.Running) && clock.Elapsed.TotalSeconds < seconds) await Pause(100);
        await Settle();
    }
}
