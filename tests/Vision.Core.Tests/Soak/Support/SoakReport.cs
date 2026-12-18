using System.Globalization;
using System.IO;
using System.Text;

namespace Vision.Core.Tests.Soak;

// MARK: - The soak's report
//
// Every line the soak prints starts with "SOAK " (so `Select-String '^SOAK'` gives the report) and goes to soak-live.log in
// VISION_SOAK_OUT as well, line by line: the test runner shows a test's output only when it has finished, and a soak runs
// for a quarter of an hour. The lines keep Vision for macOS's formats and keys (SoakTests.swift), so a Windows report and a Mac
// report can be read side by side; Windows-only numbers come at the end of a line or on lines of their own.

/// <summary>soak-live.log: one file per test process, created (emptied) when the first line is written.</summary>
public sealed class SoakLiveLog : IDisposable
{
    private static readonly Lazy<SoakLiveLog> SharedLog = new(() => new SoakLiveLog(System.IO.Path.Combine(SoakKnobs.OutputFolder, "soak-live.log")));

    private readonly Lock _lock = new();
    private readonly StreamWriter? _writer;

    /// <summary>The log in VISION_SOAK_OUT (or the temp folder).</summary>
    public static SoakLiveLog Shared => SharedLog.Value;

    public SoakLiveLog(string path)
    {
        Path = path;
        try
        {
            if (System.IO.Path.GetDirectoryName(path) is { Length: > 0 } folder) Directory.CreateDirectory(folder);
            // Shared for reading, so it can be followed while it grows (Get-Content -Wait).
            var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // No live log; the test's own output still has every line.
            _writer = null;
        }
    }

    public string Path { get; }

    public void Append(string line)
    {
        if (_writer is null) return;
        lock (_lock)
        {
            try
            {
                _writer.Write(line + "\n");
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException)
            {
                // A full disk (the line is still in the test's output), or the log was closed.
            }
        }
    }

    /// <summary>Close the file (the shared log stays open for the life of the process).</summary>
    public void Dispose()
    {
        lock (_lock) _writer?.Dispose();
    }
}

/// <summary>One 5-second sample of the concurrent soak, under the Mac's names (see <see cref="ProcessProbe"/> for what each
/// means on Windows).</summary>
public sealed record SoakSample(double T, double Mb, int Fds, int Threads, int Kids, int Zombies, double LagMax, int Turns, int Running,
                                int Entries, double DiskMB, double LogMB, double Cpu, double CpuPct, int Ptys, int LiveProcs, int Procs,
                                double LogWrittenMB, double WorkingSetMB = 0, double ManagedMB = 0, int Gdi = 0, int User = 0);

/// <summary>One transcript row as the slow-turn report sees it. <paramref name="Kind"/>: "user", "assistant", "notice",
/// "error", "tool" or "other"; a tool's <paramref name="Name"/> is the tool and its <paramref name="Text"/> the preview.</summary>
public sealed record SoakEntry(string Kind, string Name, string Text);

/// <summary>Everything the concurrent soak's summary reports.</summary>
public sealed record SoakRunReport
{
    public string Tag { get; init; } = "";
    public required IReadOnlyList<SoakSample> Samples { get; init; }
    public double MemoryAfterStop { get; init; }
    public int FdsAfterStop { get; init; }
    public int KidsAfterStop { get; init; }
    public int ZombiesAfterStop { get; init; }
    /// <summary>Console hosts (ptys) left after Stop All, above the count at the start.</summary>
    public int PtysAfterStop { get; init; }
    public int PtysAtStart { get; init; }
    public required LagSummary Lag { get; init; }
    public IReadOnlyList<int> TurnsPerSession { get; init; } = [];
    public int TurnsStopped { get; init; }
    public int RefusedSends { get; init; }
    public IReadOnlyList<double> TurnSeconds { get; init; } = [];
    public double LongestNoProgress { get; init; }
    public double LongestUnexplained { get; init; }
    public IReadOnlyList<string> StuckEvents { get; init; } = [];
    public double WindDownSeconds { get; init; }
    public double FlushSeconds { get; init; }
    public int GatesAnswered { get; init; }
    public SoakQuietSpell? Quiet { get; init; }
    public double Minutes { get; init; }
    public double ReopenSeconds { get; init; }
    public int LongestChatEntries { get; init; }
    public int LongestChatRows { get; init; }
    public double LoadSeconds { get; init; }
    public int Replayed { get; init; }
    public required SoakServerStats Server { get; init; }
    public IReadOnlyDictionary<string, int> Errors { get; init; } = new Dictionary<string, int>();
}

/// <summary>The PTY soak's 10 s with every chat idle.</summary>
public sealed record SoakQuietSpell(double CpuPct, int Ptys, int Live, int Exited, int Kids);

/// <summary>Everything the long-history soak's summary reports.</summary>
public sealed record SoakLongReport
{
    public int Turns { get; init; }
    public int Entries { get; init; }
    public IReadOnlyList<double> PerTurn { get; init; } = [];
    public double MemoryAtStart { get; init; }
    public double MemoryAtEnd { get; init; }
    public int LastRequestBytes { get; init; }
    public int LargestRequestBytes { get; init; }
    public long ChatFileBytes { get; init; }
    /// <summary>The chat's file with the tool output and sealed runs kept beside it.</summary>
    public long StoredBytes { get; init; }
    public double FlushSeconds { get; init; }
    public double LogInitSeconds { get; init; }
    public double LoadItemsSeconds { get; init; }
    public double ReplayEntriesSeconds { get; init; }
    public double ReplayMessagesSeconds { get; init; }
    public int Messages { get; init; }
    public double HydrateSeconds { get; init; }
    public int HydratedEntries { get; init; }
    public required LagSummary Lag { get; init; }
}

/// <summary>The report's lines (see the file comment).</summary>
public static class SoakReport
{
    public const string Prefix = "SOAK ";

    public const string CsvHeader =
        "t,mb,fds,threads,children,zombies,lagMaxMs,turns,running,entries,diskMB,logMB,cpuS,cpuPct,ptys,liveProcs,procs,logWrittenMB,"
        + "workingSetMB,managedMB,gdi,user";

    private static string F(FormattableString text) => FormattableString.Invariant(text);

    /// <summary>A Double as Swift prints it ("12.0", "150.0", "0.5"), so the start lines match the Mac's.</summary>
    public static string SwiftDouble(double value)
    {
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        return text.Contains('.') || text.Contains('E') || text.Contains("Infinity") || text.Contains("NaN") ? text : text + ".0";
    }

    /// <summary>Strings as Swift prints an array of them: ["a", "b \"c\"", "it\'s"].</summary>
    public static string SwiftList(IEnumerable<string> items) => "[" + string.Join(", ", items.Select(Quoted)) + "]";

    /// <summary>Integers as Swift prints an array of them: [25, 31].</summary>
    public static string SwiftList(IEnumerable<int> items) =>
        "[" + string.Join(", ", items.Select(i => i.ToString(CultureInfo.InvariantCulture))) + "]";

    /// <summary>A string as Swift's debugDescription writes it: quotes, backslashes, apostrophes and control characters escaped
    /// (\0 \t \n \r, the rest as \u{1B}).</summary>
    private static string Quoted(string text)
    {
        var output = new StringBuilder("\"");
        foreach (var c in text)
        {
            output.Append(c switch
            {
                '"' => "\\\"",
                '\'' => "\\'",
                '\\' => "\\\\",
                '\0' => "\\0",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                < ' ' or '\u007f' => "\\u{" + ((int)c).ToString("X2", CultureInfo.InvariantCulture) + "}",
                _ => c.ToString(),
            });
        }
        return output.Append('"').ToString();
    }

    /// <summary>The first <paramref name="length"/> characters (never half a surrogate pair).</summary>
    public static string Truncate(string? text, int length)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= length) return text ?? "";
        var end = length;
        if (char.IsHighSurrogate(text[end - 1])) end--;
        return text[..end];
    }

    /// <summary>How an error is counted: its first 110 characters, on one line.</summary>
    public static string ErrorKey(string text) => Truncate(text, 110).Replace("\n", " ", StringComparison.Ordinal);

    /// <summary>The Mac's percentile: sorted[min(n - 1, Int(n * p))], 0 for none.</summary>
    public static double Percentile(IReadOnlyList<double> sorted, double p) =>
        sorted.Count == 0 ? 0 : sorted[Math.Min(sorted.Count - 1, (int)(sorted.Count * p))];

    /// <summary>Least-squares slope of y over x; 0 for fewer than two points or a vertical spread of none.</summary>
    public static double Slope(IReadOnlyList<(double X, double Y)> points)
    {
        if (points.Count < 2) return 0;
        var n = (double)points.Count;
        var mx = points.Sum(p => p.X) / n;
        var my = points.Sum(p => p.Y) / n;
        var numerator = points.Sum(p => (p.X - mx) * (p.Y - my));
        var denominator = points.Sum(p => (p.X - mx) * (p.X - mx));
        return denominator == 0 ? 0 : numerator / denominator;
    }

    /// <summary>A 5-second sample's line (the Mac's, then the Windows-only numbers).</summary>
    public static string SampleLine(string tag, SoakSample s, SoakServerStats server) =>
        F($"{tag}sample t={s.T:F0}s mem={s.Mb:F1}MB fds={s.Fds} threads={s.Threads} children={s.Kids} zombies={s.Zombies} mainLagMax={s.LagMax:F0}ms turns={s.Turns} running={s.Running} entries={s.Entries} diskWrittenMB={s.DiskMB:F0} logWrittenMB={s.LogWrittenMB:F0} logMB={s.LogMB:F1} cpuS={s.Cpu:F0} cpu={s.CpuPct:F0}% ptys={s.Ptys} procs={s.LiveProcs}/{s.Procs} streams={server.ActiveStreams} conns={server.ActiveConnections} reqKB={server.LastRequestBytes / 1024}")
        + F($" ws={s.WorkingSetMB:F1}MB managed={s.ManagedMB:F1}MB gdi={s.Gdi} user={s.User}");

    /// <summary>"stuck chat=3 idle=125s activity=- retry=- gates=0 tool=- entries=41 at=300s".</summary>
    public static string StuckLine(int chat, double idle, string? activity, int? retryAttempt, string? retryReason, int gates, string? tool,
                                   int entries, double at) =>
        F($"stuck chat={chat} idle={(int)idle}s activity={activity ?? "-"} retry={(retryAttempt is { } attempt ? $"{attempt} {retryReason}" : "-")} gates={gates} tool={tool ?? "-"} entries={entries} at={(int)at}s");

    /// <summary>The summary after "---- summary ----" (the heading included).</summary>
    public static List<string> SummaryLines(SoakRunReport r)
    {
        var samples = r.Samples;
        var first = samples.Count > 0 ? samples[0] : null;
        var last = samples.Count > 0 ? samples[^1] : null;
        var warm = samples.Where(s => s.T >= 120).ToList();
        var memSlope = Slope(warm.Select(s => (s.T / 3600, s.Mb)).ToList());
        var memSlopeAll = Slope(samples.Select(s => (s.T / 3600, s.Mb)).ToList());
        var fdSlope = Slope(warm.Select(s => (s.T / 3600, (double)s.Fds)).ToList());
        var threadSlope = Slope(warm.Select(s => (s.T / 3600, (double)s.Threads)).ToList());
        var turnSeconds = r.TurnSeconds.Order().ToList();
        var cpuWarm = warm.Select(s => s.CpuPct).Order().ToList();
        var lag = r.Lag;
        var st = r.Server;
        var lines = new List<string>
        {
            $"---- {r.Tag}summary ----",
            F($"memory start={first?.Mb ?? 0:F1}MB end={last?.Mb ?? 0:F1}MB peak={Max(samples, s => s.Mb):F1}MB afterStop={r.MemoryAfterStop:F1}MB slope(after 2min)={memSlope:F1}MB/h slope(all)={memSlopeAll:F1}MB/h"),
            F($"fds start={first?.Fds ?? 0} end={last?.Fds ?? 0} peak={(int)Max(samples, s => s.Fds)} afterStop={r.FdsAfterStop} slope={fdSlope:F1}/h  threads start={first?.Threads ?? 0} end={last?.Threads ?? 0} peak={(int)Max(samples, s => s.Threads)} slope={threadSlope:F1}/h"),
            F($"children peak={(int)Max(samples, s => s.Kids)} zombiesPeak={(int)Max(samples, s => s.Zombies)} afterStop={r.KidsAfterStop} zombiesAfterStop={r.ZombiesAfterStop}"),
            F($"windows workingSet start={first?.WorkingSetMB ?? 0:F1}MB end={last?.WorkingSetMB ?? 0:F1}MB peak={Max(samples, s => s.WorkingSetMB):F1}MB managed start={first?.ManagedMB ?? 0:F1}MB end={last?.ManagedMB ?? 0:F1}MB peak={Max(samples, s => s.ManagedMB):F1}MB gdi start={first?.Gdi ?? 0} end={last?.Gdi ?? 0} peak={(int)Max(samples, s => s.Gdi)} user start={first?.User ?? 0} end={last?.User ?? 0} peak={(int)Max(samples, s => s.User)}"),
            F($"mainLag pings={lag.Count} p50={lag.P50:F1}ms p99={lag.P99:F1}ms p99.9={lag.P999:F1}ms max={lag.Max:F0}ms >100ms={lag.Over100} >250ms={lag.Over250} >1s={lag.Over1000} >2s={lag.Over2000}"),
            F($"turns total={turnSeconds.Count} perSession=[{string.Join(",", r.TurnsPerSession)}] stopped={r.TurnsStopped} refusedSends={r.RefusedSends} turnSeconds p50={Percentile(turnSeconds, 0.5):F1} p95={Percentile(turnSeconds, 0.95):F1} max={(turnSeconds.Count > 0 ? turnSeconds[^1] : 0):F1}"),
            F($"longestNoProgress={r.LongestNoProgress:F0}s longestUnexplained={r.LongestUnexplained:F0}s stuckEvents={r.StuckEvents.Count} windDown={r.WindDownSeconds:F1}s logFlush={r.FlushSeconds:F2}s gatesAnswered={r.GatesAnswered}"),
            F($"cpu% p50={(cpuWarm.Count > 0 ? cpuWarm[cpuWarm.Count / 2] : 0):F0} max={(cpuWarm.Count > 0 ? cpuWarm[^1] : 0):F0} (samples after 2 min)  ptys peak={(int)Max(samples, s => s.Ptys) - r.PtysAtStart} end={(last?.Ptys ?? 0) - r.PtysAtStart} afterStop={r.PtysAfterStop} (above start)  processes live peak={(int)Max(samples, s => s.LiveProcs)} listed peak={(int)Max(samples, s => s.Procs)}"),
        };
        if (r.Quiet is { } quiet)
            lines.Add(F($"pty quiet spell (chats idle, 10 s): cpu={quiet.CpuPct:F1}% ptysHeld={quiet.Ptys} liveProcesses={quiet.Live} exitedListed={quiet.Exited} children={quiet.Kids}"));
        var diskMB = last?.DiskMB ?? 0;
        var cpu = last?.Cpu ?? 0;
        lines.Add(F($"disk written={diskMB:F0}MB ({diskMB / Math.Max(1, r.Minutes):F1} MB/min) of which chat logs wrote={last?.LogWrittenMB ?? 0:F0}MB logFolder={last?.LogMB ?? 0:F1}MB cpu={cpu:F0}s ({100 * cpu / Math.Max(1, last?.T ?? 1):F0}% of one core avg)"));
        lines.Add(F($"reopen ConversationLog(all chats)={r.ReopenSeconds:F2}s longestChat entries={r.LongestChatEntries} rows={r.LongestChatRows} load+replay={r.LoadSeconds:F3}s replayed={r.Replayed}"));
        lines.Add(F($"server chatRequests={st.ChatRequests} toolCalls={st.ToolCallsSent} answers={st.AnswersSent} side={st.SideRequests} ")
                  + F($"429={st.Injected429} 500={st.Injected500} drops={st.InjectedDrops} stalls={st.InjectedStalls} ")
                  + F($"bigText={st.BigTexts} bigTool={st.BigToolOutputs} maxConcurrentStreams={st.MaxActiveStreams} ")
                  + F($"maxConns={st.MaxActiveConnections} connsAccepted={st.ConnectionsAccepted} ")
                  + F($"largestRequestKB={st.LargestRequestBytes / 1024} outMB={st.BytesOut >> 20} clientGone={st.ClientGoneMidStream} clientGoneSide={st.ClientGoneSide} ")
                  + F($"processStarts={st.ProcessStarts} leftRunning={st.ProcessLeftRunning} processReads={st.ProcessReads} processStops={st.ProcessStops}"));
        foreach (var (message, count) in r.Errors.OrderByDescending(e => e.Value).ThenBy(e => e.Key, StringComparer.Ordinal))
            lines.Add(F($"error x{count}: {message}"));
        lines.AddRange(r.StuckEvents);
        return lines;
    }

    private static double Max(IReadOnlyList<SoakSample> samples, Func<SoakSample, double> value) => samples.Count == 0 ? 0 : samples.Max(value);

    /// <summary>Every sample, for plotting: the Mac's columns, then the Windows-only ones.</summary>
    public static string Csv(IEnumerable<SoakSample> samples)
    {
        static string N(double value) => value.ToString("R", CultureInfo.InvariantCulture);
        static string I(int value) => value.ToString(CultureInfo.InvariantCulture);
        var output = new StringBuilder(CsvHeader);
        foreach (var s in samples)
        {
            output.Append('\n').Append(string.Join(",",
                N(s.T), N(s.Mb), I(s.Fds), I(s.Threads), I(s.Kids), I(s.Zombies), N(s.LagMax), I(s.Turns), I(s.Running), I(s.Entries),
                N(s.DiskMB), N(s.LogMB), N(s.Cpu), N(s.CpuPct), I(s.Ptys), I(s.LiveProcs), I(s.Procs), N(s.LogWrittenMB), N(s.WorkingSetMB),
                N(s.ManagedMB), I(s.Gdi), I(s.User)));
        }
        return output.ToString();
    }

    /// <summary>The long-history soak's progress line, every 25 turns.</summary>
    public static string LongProgressLine(int turns, int entries, IReadOnlyList<double> slice, double lagMax, double memoryMB, int requestBytes,
                                          double logMB) =>
        F($"long turns={turns} entries={entries} avgTurn={(slice.Count == 0 ? 0 : slice.Average()):F3}s maxTurn={(slice.Count == 0 ? 0 : slice.Max()):F3}s mainLagMax={lagMax:F0}ms mem={memoryMB:F1}MB reqKB={requestBytes / 1024} logMB={logMB:F1}");

    /// <summary>The long-history summary after "---- long summary ----" (the heading included).</summary>
    public static List<string> LongSummaryLines(SoakLongReport r)
    {
        var firstTen = r.PerTurn.Count == 0 ? 0 : r.PerTurn.Take(10).Sum() / Math.Min(10, r.PerTurn.Count);
        var lastTen = r.PerTurn.Count == 0 ? 0 : r.PerTurn.TakeLast(10).Sum() / Math.Min(10, r.PerTurn.Count);
        return
        [
            "---- long summary ----",
            F($"long turns={r.Turns} entries={r.Entries} firstTenAvg={firstTen:F3}s lastTenAvg={lastTen:F3}s growth={lastTen / Math.Max(0.0001, firstTen):F1}x mem {r.MemoryAtStart:F1}→{r.MemoryAtEnd:F1}MB"),
            F($"long lastRequestKB={r.LastRequestBytes / 1024} largestRequestKB={r.LargestRequestBytes / 1024} chatFileKB={r.ChatFileBytes / 1024} flush={r.FlushSeconds:F3}s withOutputKB={r.StoredBytes / 1024}"),
            F($"long reopen logInit={r.LogInitSeconds:F3}s loadItems={r.LoadItemsSeconds:F3}s replayEntries={r.ReplayEntriesSeconds:F3}s replayMessages={r.ReplayMessagesSeconds:F3}s (messages={r.Messages}) hydrate(main)={r.HydrateSeconds:F3}s hydratedEntries={r.HydratedEntries}"),
            F($"long mainLag p99={r.Lag.P99:F1}ms max={r.Lag.Max:F0}ms >250ms={r.Lag.Over250} >1s={r.Lag.Over1000}"),
        ];
    }
}

/// <summary>Whether a chat is making progress, sample by sample: a chat whose signature (what changes while it works) stays the
/// same while it runs is idle; past <see cref="StuckAfter"/> it is stuck, reported once. A stretch where nothing on screen says
/// why it is quiet (no "model quiet" note, no retry countdown, no tool running, no slot wait, no question for the user) is
/// tracked apart as unexplained.</summary>
public sealed class SoakProgress(DateTime start)
{
    /// <summary>A chat idle this long is stuck.</summary>
    public static readonly TimeSpan StuckAfter = TimeSpan.FromSeconds(120);

    public string LastSignature { get; private set; } = "";
    public DateTime LastProgress { get; private set; } = start;
    public bool StuckReported { get; private set; }
    public double LongestNoProgress { get; private set; }
    /// <summary>The longest stretch without a change in which nothing on screen said why either.</summary>
    public double LongestUnexplained { get; private set; }

    /// <summary>One sample: the idle seconds when the chat has just become stuck (reported once per stuck spell), else null.</summary>
    public double? Observe(string signature, bool running, bool explained, DateTime now)
    {
        if (signature != LastSignature || !running)
        {
            LastSignature = signature;
            LastProgress = now;
            StuckReported = false;
            return null;
        }
        var idle = (now - LastProgress).TotalSeconds;
        LongestNoProgress = Math.Max(LongestNoProgress, idle);
        if (!explained) LongestUnexplained = Math.Max(LongestUnexplained, idle);
        if (idle <= StuckAfter.TotalSeconds || StuckReported) return null;
        StuckReported = true;
        return idle;
    }
}

/// <summary>One turn as its driver watches it, polled every 100 ms: the silent gaps over 20 s (a stall, a slow tool, a wait)
/// and the retries. A turn over 30 s reports them, with its tool calls and its notes (<see cref="SlowTurnLine"/>).</summary>
public sealed class SoakTurnWatch(string signature, int entriesBefore, DateTime start)
{
    /// <summary>A gap without a change at least this long is reported.</summary>
    public const double GapSeconds = 20;

    /// <summary>A turn at least this long is reported.</summary>
    public const double SlowSeconds = 30;

    private string _lastSeen = signature;
    private DateTime _lastChange = start;

    public int EntriesBefore { get; } = entriesBefore;
    public List<int> Gaps { get; } = [];
    public SortedSet<string> RetryReasons { get; } = new(StringComparer.Ordinal);

    /// <summary>One poll: the chat's signature now, and the reason of the retry it is waiting on (null when none).</summary>
    public void Observe(string signature, string? retryReason, DateTime now)
    {
        if (signature != _lastSeen)
        {
            var gap = (now - _lastChange).TotalSeconds;
            if (gap > GapSeconds) Gaps.Add((int)gap);
            _lastSeen = signature;
            _lastChange = now;
        }
        if (retryReason is not null) RetryReasons.Add(SoakReport.Truncate(retryReason, 80));
    }

    /// <summary>The turn's rows: those after the ones it started with (none when compaction took rows away meanwhile).</summary>
    public IReadOnlyList<T> TurnRows<T>(IReadOnlyList<T> all) => all.Count <= EntriesBefore ? [] : all.Skip(EntriesBefore).ToList();

    /// <summary>"slowTurn chat=… took=…s stopped=yes|no retries=[…] gaps=[…] tools=[…] notes=[…]" for a turn over 30 s, else null.</summary>
    public string? SlowTurnLine(int chat, double took, bool stopped, IReadOnlyList<SoakEntry> turnRows)
    {
        if (took <= SlowSeconds) return null;
        var notes = turnRows.Where(e => e.Kind is "notice" or "error").Select(e => SoakReport.Truncate(e.Text, 90));
        var tools = turnRows.Where(e => e.Kind == "tool").Select(e => $"{e.Name}({SoakReport.Truncate(e.Text, 40)})");
        return FormattableString.Invariant(
            $"slowTurn chat={chat} took={took:F0}s stopped={(stopped ? "yes" : "no")} retries={SoakReport.SwiftList(RetryReasons)} gaps={SoakReport.SwiftList(Gaps)} tools={SoakReport.SwiftList(tools)} notes={SoakReport.SwiftList(notes)}");
    }
}
