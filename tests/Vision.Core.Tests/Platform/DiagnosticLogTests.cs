namespace Vision.Core.Tests;

/// <summary>The diagnostic log (Vision for macOS's unified log, Log.swift, as a file): lines land with their category and
/// level, a flush writes everything handed over, nothing is written while it is closed, and only the newest files are kept.
/// The log is process-wide, so these run on their own.</summary>
[Collection(SerialStaticState.Name)]
public sealed class DiagnosticLogTests : IDisposable
{
    private readonly TempDirectory _dir = new("vision-logs");

    public void Dispose()
    {
        DiagnosticLog.Close();
        _dir.Dispose();
    }

    private string[] Lines() => Directory.GetFiles(_dir.Path, "vision-*.log").SelectMany(File.ReadAllLines).ToArray();

    [Fact]
    public void LinesLandWithTheirCategoryAndLevel()
    {
        DiagnosticLog.Open(_dir.Path);
        var marker = Guid.NewGuid().ToString("N");
        DiagnosticLog.Error(DiagnosticCategory.Persistence, $"couldn't save the task queue: disk full {marker}");
        DiagnosticLog.Notice(DiagnosticCategory.Lifecycle, $"woke after a short sleep {marker}");
        DiagnosticLog.Fault(DiagnosticCategory.Lifecycle, $"main-thread-hang\nsecond line {marker}");
        Assert.True(DiagnosticLog.Flush(TimeSpan.FromSeconds(5)));

        var mine = Lines().Where(l => l.Contains(marker, StringComparison.Ordinal)).ToList();
        Assert.Equal(3, mine.Count);
        Assert.Contains(mine, l => l.Contains("[persistence] error: couldn't save the task queue: disk full", StringComparison.Ordinal));
        Assert.Contains(mine, l => l.Contains("[lifecycle] notice: woke after a short sleep", StringComparison.Ordinal));
        Assert.Contains(mine, l => l.Contains("[lifecycle] fault: main-thread-hang second line", StringComparison.Ordinal)); // one line, always
        Assert.Single(Directory.GetFiles(_dir.Path, $"vision-{DateTimeOffset.Now:yyyyMMdd}*.log"));
    }

    [Fact]
    public void NothingIsWrittenWhileTheLogIsClosed()
    {
        DiagnosticLog.Close();
        DiagnosticLog.Error(DiagnosticCategory.Session, "nowhere to go");
        Assert.True(DiagnosticLog.Flush());
        Assert.Null(DiagnosticLog.Directory);
        Assert.Empty(Directory.GetFiles(_dir.Path));
    }

    [Fact]
    public void ClosingWritesWhatWaited()
    {
        DiagnosticLog.Open(_dir.Path);
        var marker = Guid.NewGuid().ToString("N");
        for (var i = 0; i < 500; i++) DiagnosticLog.Info(DiagnosticCategory.Network, $"line {i} {marker}");
        DiagnosticLog.Close(TimeSpan.FromSeconds(5));
        Assert.Equal(500, Lines().Count(l => l.Contains(marker, StringComparison.Ordinal)));
    }

    [Fact]
    public void TheFormatIsOneDatedLine()
    {
        var at = new DateTimeOffset(2026, 12, 17, 9, 41, 7, 123, TimeSpan.FromHours(-6));
        Assert.Equal("2026-12-17T09:41:07.123-06:00 [session] info: chat c1: turn failed: the server said no",
            DiagnosticLog.Format(at, DiagnosticCategory.Session, DiagnosticLevel.Info, "chat c1: turn failed: the server said no"));
    }

    [Fact]
    public void OnlyTheNewestFourteenFilesAreKept()
    {
        var start = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        for (var day = 0; day < 16; day++)
        {
            var path = _dir.Write($"vision-202612{day + 1:00}.log", "x\n");
            File.SetLastWriteTimeUtc(path, start.AddDays(day));
        }
        var crash = _dir.Write("crash-20261201-120000-ui.txt", "kept");
        Assert.Equal(2, DiagnosticLog.Prune(_dir.Path));
        var kept = Directory.GetFiles(_dir.Path, "vision-*.log").Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(DiagnosticLog.FilesKept, kept.Count);
        Assert.Equal("vision-20261203.log", kept[0]); // the two oldest went
        Assert.True(File.Exists(crash)); // crash reports aren't the log's to trim
    }

    [Fact]
    public void AFullDayGoesOnInANumberedFile()
    {
        var now = new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(_dir["vision-20261217.log"], DiagnosticLog.CurrentFile(_dir.Path, now));
        using (var full = File.Create(_dir["vision-20261217.log"])) full.SetLength(DiagnosticLog.MaxFileBytes);
        Assert.Equal(_dir["vision-20261217-2.log"], DiagnosticLog.CurrentFile(_dir.Path, now));
    }
}
