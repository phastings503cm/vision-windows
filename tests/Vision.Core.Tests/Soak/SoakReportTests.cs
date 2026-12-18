using System.Globalization;
using Vision.Core.Tests.Soak;

namespace Vision.Core.Tests;

/// <summary>The soak's report: Vision for macOS's line formats and keys (SoakTests.swift) with the Windows-only numbers after
/// them, invariant numbers whatever the culture, the Mac's percentile and slope, the stuck-chat rule and the slow-turn line,
/// the live log and the knobs.</summary>
public sealed class SoakReportTests
{
    private static SoakSample Sample(double t, double mb, double cpuPct = 0) =>
        new(t, mb, Fds: 100, Threads: 40, Kids: 1, Zombies: 0, LagMax: 10, Turns: 5, Running: 2, Entries: 50, DiskMB: 10, LogMB: 2,
            Cpu: t / 10, CpuPct: cpuPct, Ptys: 3, LiveProcs: 1, Procs: 4, LogWrittenMB: 5, WorkingSetMB: mb / 2, ManagedMB: mb / 4,
            Gdi: 7, User: 9);

    [Fact]
    public void ASampleLineIsTheMacsWithTheWindowsNumbersAfterIt()
    {
        var sample = new SoakSample(65.2, 512.34, 1234, 88, 3, 0, 41.6, 57, 18, 2048, 120.4, 33.26, 75.4, 140.6, 4, 3, 9, 80.6,
                                    WorkingSetMB: 400.04, ManagedMB: 150.44, Gdi: 12, User: 30);
        var stats = new SoakServerStats { ActiveStreams = 18, ActiveConnections = 20, LastRequestBytes = 40_960 };

        Assert.Equal(
            "pty sample t=65s mem=512.3MB fds=1234 threads=88 children=3 zombies=0 mainLagMax=42ms turns=57 running=18 entries=2048 "
            + "diskWrittenMB=120 logWrittenMB=81 logMB=33.3 cpuS=75 cpu=141% ptys=4 procs=3/9 streams=18 conns=20 reqKB=40 "
            + "ws=400.0MB managed=150.4MB gdi=12 user=30",
            SoakReport.SampleLine("pty ", sample, stats));
    }

    [Fact]
    public void NumbersAreWrittenTheSameWayInEveryCulture()
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            var line = SoakReport.SampleLine("", Sample(5.5, 1.24), new SoakServerStats());
            Assert.Contains("mem=1.2MB", line);
            Assert.DoesNotContain(",", line);
            var csv = SoakReport.Csv([Sample(5.5, 1.24)]).Split('\n');
            Assert.Equal(SoakReport.CsvHeader, csv[0]);
            Assert.Equal(SoakReport.CsvHeader.Split(',').Length, csv[1].Split(',').Length);
            Assert.Equal("5.5,1.24,100,40,1,0,10,5,2,50,10,2,0.55,0,3,1,4,5,0.62,0.31,7,9", csv[1]);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public void TheCsvKeepsTheMacsColumnsFirst() =>
        Assert.StartsWith("t,mb,fds,threads,children,zombies,lagMaxMs,turns,running,entries,diskMB,logMB,cpuS,cpuPct,ptys,liveProcs,procs,logWrittenMB,",
                          SoakReport.CsvHeader);

    [Fact]
    public void TheSummaryReadsLikeTheMacs()
    {
        var report = new SoakRunReport
        {
            Samples = [Sample(60, 100, cpuPct: 50), Sample(130, 110, cpuPct: 80), Sample(190, 120, cpuPct: 60)],
            MemoryAfterStop = 95,
            FdsAfterStop = 90,
            KidsAfterStop = 1,
            PtysAtStart = 1,
            PtysAfterStop = 0,
            Lag = LagMonitor.Summarize([5, 15, 120]),
            TurnsPerSession = [2, 2],
            TurnsStopped = 1,
            TurnSeconds = [5, 1, 3, 10],
            LongestNoProgress = 31.4,
            LongestUnexplained = 12.2,
            WindDownSeconds = 1.24,
            FlushSeconds = 0.031,
            GatesAnswered = 17,
            Minutes = 3,
            ReopenSeconds = 0.42,
            LongestChatEntries = 300,
            LongestChatRows = 290,
            LoadSeconds = 0.0123,
            Replayed = 300,
            Server = new SoakServerStats { ChatRequests = 40, ToolCallsSent = 20, AnswersSent = 18, Injected429 = 1, BytesOut = 3L << 20 },
            Errors = new Dictionary<string, int> { ["b"] = 1, ["a"] = 3, ["c"] = 1 },
            StuckEvents = ["stuck chat=1 idle=125s activity=- retry=- gates=0 tool=- entries=4 at=300s"],
        };
        var lines = SoakReport.SummaryLines(report);

        Assert.Equal("---- summary ----", lines[0]);
        Assert.Equal("memory start=100.0MB end=120.0MB peak=120.0MB afterStop=95.0MB slope(after 2min)=600.0MB/h slope(all)=552.8MB/h", lines[1]);
        Assert.Equal("fds start=100 end=100 peak=100 afterStop=90 slope=0.0/h  threads start=40 end=40 peak=40 slope=0.0/h", lines[2]);
        Assert.Equal("children peak=1 zombiesPeak=0 afterStop=1 zombiesAfterStop=0", lines[3]);
        Assert.StartsWith("windows workingSet start=50.0MB end=60.0MB peak=60.0MB managed start=25.0MB", lines[4]);
        Assert.Equal("mainLag pings=3 p50=15.0ms p99=120.0ms p99.9=120.0ms max=120ms >100ms=1 >250ms=0 >1s=0 >2s=0", lines[5]);
        Assert.Equal("turns total=4 perSession=[2,2] stopped=1 refusedSends=0 turnSeconds p50=5.0 p95=10.0 max=10.0", lines[6]);
        Assert.Equal("longestNoProgress=31s longestUnexplained=12s stuckEvents=1 windDown=1.2s logFlush=0.03s gatesAnswered=17", lines[7]);
        Assert.Equal("cpu% p50=80 max=80 (samples after 2 min)  ptys peak=2 end=2 afterStop=0 (above start)  processes live peak=1 listed peak=4", lines[8]);
        // No quiet spell outside the PTY soak.
        Assert.DoesNotContain(lines, l => l.StartsWith("pty quiet spell", StringComparison.Ordinal));
        Assert.Equal("disk written=10MB (3.3 MB/min) of which chat logs wrote=5MB logFolder=2.0MB cpu=19s (10% of one core avg)", lines[9]);
        Assert.Equal("reopen ConversationLog(all chats)=0.42s longestChat entries=300 rows=290 load+replay=0.012s replayed=300", lines[10]);
        Assert.StartsWith("server chatRequests=40 toolCalls=20 answers=18 side=0 429=1 500=0 drops=0 stalls=0 ", lines[11]);
        Assert.Contains(" outMB=3 ", lines[11]);
        Assert.Equal(["error x3: a", "error x1: b", "error x1: c", report.StuckEvents[0]], lines.Skip(12));
    }

    [Fact]
    public void ThePtySummaryHasItsQuietSpell()
    {
        var lines = SoakReport.SummaryLines(new SoakRunReport
        {
            Tag = "pty ",
            Samples = [],
            Lag = LagMonitor.Summarize([]),
            Server = new SoakServerStats(),
            Quiet = new SoakQuietSpell(3.14, 2, 4, 37, 9),
        });
        Assert.Equal("---- pty summary ----", lines[0]);
        Assert.Contains("pty quiet spell (chats idle, 10 s): cpu=3.1% ptysHeld=2 liveProcesses=4 exitedListed=37 children=9", lines);
    }

    [Fact]
    public void TheLongSummaryShowsHowATurnsCostGrew()
    {
        var lines = SoakReport.LongSummaryLines(new SoakLongReport
        {
            Turns = 20,
            Entries = 80,
            PerTurn = [.. Enumerable.Repeat(0.1, 10), .. Enumerable.Repeat(0.5, 10)],
            MemoryAtStart = 100,
            MemoryAtEnd = 150,
            LastRequestBytes = 300 * 1024,
            LargestRequestBytes = 310 * 1024,
            ChatFileBytes = 90 * 1024,
            StoredBytes = 400 * 1024,
            FlushSeconds = 0.002,
            LogInitSeconds = 0.01,
            LoadItemsSeconds = 0.02,
            ReplayEntriesSeconds = 0.03,
            ReplayMessagesSeconds = 0.004,
            Messages = 40,
            HydrateSeconds = 0.05,
            HydratedEntries = 80,
            Lag = LagMonitor.Summarize([10, 300, 1200]),
        });
        Assert.Equal(
        [
            "---- long summary ----",
            "long turns=20 entries=80 firstTenAvg=0.100s lastTenAvg=0.500s growth=5.0x mem 100.0→150.0MB",
            "long lastRequestKB=300 largestRequestKB=310 chatFileKB=90 flush=0.002s withOutputKB=400",
            "long reopen logInit=0.010s loadItems=0.020s replayEntries=0.030s replayMessages=0.004s (messages=40) hydrate(main)=0.050s hydratedEntries=80",
            "long mainLag p99=1200.0ms max=1200ms >250ms=2 >1s=1",
        ], lines);
        Assert.Equal("long turns=25 entries=100 avgTurn=0.200s maxTurn=0.300s mainLagMax=12ms mem=64.5MB reqKB=2 logMB=1.5",
                     SoakReport.LongProgressLine(25, 100, [0.1, 0.2, 0.3], 12.4, 64.5, 2048, 1.5));
    }

    [Fact]
    public void ListsAndDoublesArePrintedAsSwiftPrintsThem()
    {
        Assert.Equal("12.0", SoakReport.SwiftDouble(12));
        Assert.Equal("150.0", SoakReport.SwiftDouble(150));
        Assert.Equal("0.5", SoakReport.SwiftDouble(0.5));
        Assert.Equal("[]", SoakReport.SwiftList(Array.Empty<string>()));
        Assert.Equal("[25, 31]", SoakReport.SwiftList([25, 31]));
        Assert.Equal("""["a", "say \"hi\"\nnow"]""", SoakReport.SwiftList(["a", "say \"hi\"\nnow"]));
        // What Swift 6 prints for ["it's", "a\tb\0c", "\u{1b}[0m\u{7f}é—x"].
        Assert.Equal("""["it\'s", "a\tb\0c", "\u{1B}[0m\u{7F}é—x"]""", SoakReport.SwiftList(["it's", "a\tb\0c", "\u001b[0m\u007fé—x"]));
    }

    [Fact]
    public void ErrorsAreCountedByTheirFirstHundredAndTenCharactersOnOneLine()
    {
        var text = "line one\nline two " + new string('x', 200);
        var key = SoakReport.ErrorKey(text);
        Assert.Equal(110, key.Length);
        Assert.StartsWith("line one line two x", key);
        Assert.Equal("short", SoakReport.ErrorKey("short"));
        // Never half of a surrogate pair.
        Assert.Equal("ab", SoakReport.Truncate("ab😀c", 3));
    }

    [Fact]
    public void PercentilesAndSlopesAreTheMacs()
    {
        var sorted = Enumerable.Range(1, 1000).Select(i => (double)i).ToList();
        Assert.Equal(501, SoakReport.Percentile(sorted, 0.5));
        Assert.Equal(951, SoakReport.Percentile(sorted, 0.95));
        Assert.Equal(1000, SoakReport.Percentile(sorted, 0.999));
        Assert.Equal(0, SoakReport.Percentile([], 0.5));

        Assert.Equal(2, SoakReport.Slope([(0, 1), (1, 3), (2, 5), (3, 7)]), 9);
        Assert.Equal(0, SoakReport.Slope([(1, 5)]));
        Assert.Equal(0, SoakReport.Slope([(1, 5), (1, 9)]));
    }

    [Fact]
    public void AChatThatStaysTheSameWhileRunningIsStuckAfterTwoMinutesOnce()
    {
        var t0 = new DateTime(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);
        var progress = new SoakProgress(t0);
        Assert.Null(progress.Observe("3|10|-1||0", running: true, explained: false, t0));
        Assert.Null(progress.Observe("3|10|-1||0", running: true, explained: true, t0.AddSeconds(60)));
        Assert.Null(progress.Observe("3|10|-1||0", running: true, explained: false, t0.AddSeconds(100)));
        Assert.Equal(125, progress.Observe("3|10|-1||0", running: true, explained: true, t0.AddSeconds(125)));
        // Reported once.
        Assert.Null(progress.Observe("3|10|-1||0", running: true, explained: true, t0.AddSeconds(130)));
        Assert.Equal(130, progress.LongestNoProgress);
        // Only the stretches nothing explained count as unexplained.
        Assert.Equal(100, progress.LongestUnexplained);

        // A change, or the chat going idle, is progress.
        Assert.Null(progress.Observe("4|10|-1||0", running: true, explained: false, t0.AddSeconds(135)));
        Assert.False(progress.StuckReported);
        Assert.Null(progress.Observe("4|10|-1||0", running: false, explained: false, t0.AddSeconds(400)));
        Assert.Equal(t0.AddSeconds(400), progress.LastProgress);
    }

    [Fact]
    public void ASlowTurnReportsItsSilentGapsToolsRetriesAndNotes()
    {
        var t0 = new DateTime(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);
        var watch = new SoakTurnWatch("a", entriesBefore: 2, t0);
        watch.Observe("a", null, t0.AddSeconds(5));
        watch.Observe("b", null, t0.AddSeconds(26));    // 26 s without a change
        watch.Observe("c", null, t0.AddSeconds(30));    // 4 s: not worth saying
        var reason = "HTTP 429: Rate limit reached, please retry " + new string('.', 100);
        watch.Observe("c", reason, t0.AddSeconds(55));
        watch.Observe("c", "HTTP 500: upstream exploded", t0.AddSeconds(56));
        watch.Observe("d", null, t0.AddSeconds(80));    // 50 s

        Assert.Equal([26, 50], watch.Gaps);
        Assert.Equal(["HTTP 429: Rate limit reached, please retry " + new string('.', 37), "HTTP 500: upstream exploded"], watch.RetryReasons);

        var all = new List<SoakEntry>
        {
            new("user", "", "earlier"),
            new("assistant", "", "earlier answer"),
            new("user", "", "Turn 3 of chat 1"),
            new("tool", "run_shell_command", "echo soak-3 && ls -la && echo and a long tail after it"),
            new("notice", "", "Retrying in 1s"),
            new("error", "", "boom\nsecond line"),
        };
        var rows = watch.TurnRows(all);
        Assert.Equal(4, rows.Count);
        Assert.Equal(
            "slowTurn chat=1 took=81s stopped=no retries=[\"HTTP 429: Rate limit reached, please retry .....................................\", \"HTTP 500: upstream exploded\"] "
            + "gaps=[26, 50] tools=[\"run_shell_command(echo soak-3 && ls -la && echo and a long)\"] notes=[\"Retrying in 1s\", \"boom\\nsecond line\"]",
            watch.SlowTurnLine(1, 81.4, stopped: false, rows));
        Assert.Null(watch.SlowTurnLine(1, 30, stopped: true, rows));
        // Compaction took rows away during the turn: no rows of its own to show.
        Assert.Empty(watch.TurnRows(all.Take(1).ToList()));
    }

    [Fact]
    public void TheLiveLogIsEmptiedOnOpenAndReadableWhileItGrows()
    {
        using var folder = new TempDirectory("vision-soak-log");
        var path = Path.Combine(folder.Path, "out", "soak-live.log");
        File.WriteAllText(Path.Combine(folder.Path, "stale.txt"), "");
        using var first = new SoakLiveLog(path);
        first.Append("SOAK one");
        first.Append("SOAK two");
        using (var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)))
            Assert.Equal("SOAK one\nSOAK two\n", reader.ReadToEnd());

        // A new run starts a new file (the first writer still open, as in a test process that opened it).
        using (var second = new SoakLiveLog(path))
        {
            second.Append("SOAK three");
            using var again = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            Assert.Equal("SOAK three\n", again.ReadToEnd());
        }
        // Closed, a log takes no more lines (and doesn't fail for them).
        first.Dispose();
        first.Append("SOAK four");
    }

    [Fact]
    public void KnobsAreInvariantNumbersWithFallbacks()
    {
        Assert.Equal(12.5, SoakKnobs.Parse("12.5", 1));
        Assert.Equal(3, SoakKnobs.Parse(" 3 ", 1));
        Assert.Equal(7, SoakKnobs.Parse("1,5", 7));
        Assert.Equal(4, SoakKnobs.Parse("abc", 4));
        Assert.Equal(9, SoakKnobs.Parse(null, 9));
        Assert.Equal(9, SoakKnobs.Parse("NaN", 9));
        // The gate: skipped unless VISION_SOAK=1.
        Assert.Equal(SoakKnobs.Enabled, new SoakFactAttribute().Skip is null);
    }
}
