using System.Text.Json.Nodes;

namespace Vision.Core.Tests;

/// <summary>Vision for macOS 0.22/0.23: queue changes are gathered and written about half a second later, off the thread
/// that made them, and flushed on quit; finished tasks beyond the newest 200 move to task-queue.history.jsonl; a write that
/// fails says so. (testQueueChangesAreGatheredAndWrittenOffTheMainThread,
/// testFinishedTasksBeyondTheNewestTwoHundredMoveToTheHistoryFile.)</summary>
public sealed class TaskQueueWritesTests : IDisposable
{
    private readonly TempDirectory _dir = new("vision-queue-writes");
    private readonly ManualClock _clock = new();

    public void Dispose() => _dir.Dispose();

    private string QueueFile => _dir[TaskQueue.FileName];

    private static IReadOnlyList<string> TitlesOnDisk(string path)
    {
        if (!File.Exists(path)) return [];
        try
        {
            return JsonNode.Parse(File.ReadAllText(path))!["tasks"]!.AsArray().Select(t => (string)t!["title"]!).ToList();
        }
        catch (IOException)
        {
            return []; // being replaced this moment
        }
    }

    private static async Task WaitUntil(string what, Func<bool> condition, double seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"timed out waiting for: {what}");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task QueueChangesAreGatheredAndWrittenOffTheCallingThread()
    {
        var q = new TaskQueue(QueueFile, _clock) { WriteDelay = TimeSpan.FromMilliseconds(400) };
        q.Add("one");
        q.Add("two");
        q.Add("three");
        Assert.False(File.Exists(QueueFile)); // not written at once, on this thread
        await WaitUntil("the gathered write", () => TitlesOnDisk(QueueFile).Count == 3);
        Assert.Equal(["one", "two", "three"], TitlesOnDisk(QueueFile));
        q.Add("four");
        q.Flush();
        Assert.Equal(["one", "two", "three", "four"], TitlesOnDisk(QueueFile));
    }

    [Fact]
    public void TheDefaultGatherIsHalfASecond()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(500), new TaskQueue().WriteDelay);
        Assert.Equal(200, TaskQueue.FinishedTasksKept);
        Assert.Equal(_dir["task-queue.history.jsonl"], new TaskQueue(QueueFile).HistoryPath);
        Assert.Null(new TaskQueue().HistoryPath);
    }

    [Fact]
    public void AQueueOpenedOnTheSameFileReadsWhatAnotherGathered()
    {
        var first = new TaskQueue(QueueFile, _clock) { WriteDelay = TimeSpan.FromHours(1) };
        first.Add("waiting to be written");
        // A relaunched host (or an upgrade's look at the file) in this process sees it, not the file from before.
        Assert.Equal(["waiting to be written"], new TaskQueue(QueueFile, _clock).Tasks.Select(t => t.Title));
    }

    [Fact]
    public void FinishedTasksBeyondTheNewestTwoHundredMoveToTheHistoryFile()
    {
        var q = new TaskQueue(QueueFile, _clock) { WriteDelay = TimeSpan.FromHours(1) };
        var changes = 0;
        q.Changed += () => Interlocked.Increment(ref changes);
        for (var i = 0; i < TaskQueue.FinishedTasksKept + 5; i++)
        {
            var task = q.Add($"task {i}", chatId: i % 2 == 0 ? "chat-a" : "chat-b");
            q.Start(task.Id);
            _clock.AdvanceSeconds(1);
            q.Finish(task.Id, QueueTaskStatus.Complete);
        }
        q.Add("still waiting", chatId: "chat-a");
        Assert.Equal(TaskQueue.FinishedTasksKept + 6, q.Count); // nothing moves until the queue is written
        var before = changes;
        q.Flush();

        Assert.Equal(TaskQueue.FinishedTasksKept + 1, q.Count);
        Assert.Equal("task 5", q.Tasks[0].Title);
        Assert.Equal("still waiting", q.Tasks[^1].Title);
        Assert.True(changes > before); // the list on screen hears that they went
        var lines = File.ReadAllLines(q.HistoryPath!);
        Assert.Equal(5, lines.Length);
        Assert.Equal("task 0", (string)JsonNode.Parse(lines[0])!["title"]!);
        Assert.Equal("complete", (string)JsonNode.Parse(lines[0])!["status"]!);
        Assert.Equal(TaskQueue.FinishedTasksKept + 1, TitlesOnDisk(QueueFile).Count);

        // The next write moves only what is new past the limit, appended.
        var more = q.Add("one more", chatId: "chat-b");
        q.Start(more.Id);
        _clock.AdvanceSeconds(1);
        q.Finish(more.Id, QueueTaskStatus.Skipped);
        q.Flush();
        Assert.Equal(6, File.ReadAllLines(q.HistoryPath!).Length);
        Assert.Equal("task 5", (string)JsonNode.Parse(File.ReadAllLines(q.HistoryPath!)[5])!["title"]!);
    }

    [Fact]
    public void QueuedBlockedAndFailedTasksNeverMove()
    {
        var q = new TaskQueue(QueueFile, _clock) { WriteDelay = TimeSpan.FromHours(1) };
        for (var i = 0; i < TaskQueue.FinishedTasksKept + 3; i++)
        {
            var task = q.Add($"t{i}");
            q.Start(task.Id);
            _clock.AdvanceSeconds(1);
            q.Finish(task.Id, i % 2 == 0 ? QueueTaskStatus.Blocked : QueueTaskStatus.Failed, "why");
        }
        q.Flush();
        Assert.Equal(TaskQueue.FinishedTasksKept + 3, q.Count);
        Assert.False(File.Exists(q.HistoryPath!));
    }

    [Fact]
    public void AWriteThatFailsSaysSoAndALaterOneThatLandsSaysThat()
    {
        // A file where the folder should be: nothing can be written.
        var blocker = _dir.Write("blocked", "not a folder");
        var q = new TaskQueue(Path.Combine(blocker, TaskQueue.FileName), _clock) { WriteDelay = TimeSpan.FromHours(1) };
        var failures = new List<(string What, string Reason)>();
        var recovered = new List<string>();
        q.WriteFailed += (what, reason) => failures.Add((what, reason));
        q.WriteRecovered += recovered.Add;
        q.Add("kept in memory");
        q.Flush();
        var failure = Assert.Single(failures);
        Assert.Equal(TaskQueue.QueueWhat, failure.What);
        Assert.False(string.IsNullOrWhiteSpace(failure.Reason));
        Assert.Single(q.Tasks); // the queue keeps working

        File.Delete(blocker);
        q.Add("now it lands");
        q.Flush();
        Assert.Equal([TaskQueue.QueueWhat], recovered);
        Assert.Equal(["kept in memory", "now it lands"], TitlesOnDisk(Path.Combine(blocker, TaskQueue.FileName)));
    }

    [Fact]
    public void AWriteThatFailedIsTriedAgainByTheFlushOnQuit()
    {
        // The disk was full for the last change, and has room again by the time the app quits: nothing else changed, and the
        // flush on quit still writes the queue.
        var blocker = _dir.Write("blocked", "not a folder");
        var file = Path.Combine(blocker, TaskQueue.FileName);
        var q = new TaskQueue(file, _clock) { WriteDelay = TimeSpan.FromHours(1) };
        var recovered = new List<string>();
        q.WriteRecovered += recovered.Add;
        q.Add("the last change");
        q.Flush();
        Assert.Empty(recovered);

        File.Delete(blocker);
        q.Flush();
        Assert.Equal(["the last change"], TitlesOnDisk(file));
        Assert.Equal([TaskQueue.QueueWhat], recovered);
        // Once it has landed, a flush with nothing waiting writes nothing.
        File.Delete(file);
        q.Flush();
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void AHistoryThatCantBeWrittenSaysSo()
    {
        var q = new TaskQueue(QueueFile, _clock) { WriteDelay = TimeSpan.FromHours(1) };
        Directory.CreateDirectory(q.HistoryPath!); // a folder where the history file should be
        var failures = new List<string>();
        q.WriteFailed += (what, _) => failures.Add(what);
        for (var i = 0; i < TaskQueue.FinishedTasksKept + 1; i++)
        {
            var task = q.Add($"t{i}");
            q.Start(task.Id);
            _clock.AdvanceSeconds(1);
            q.Finish(task.Id, QueueTaskStatus.Complete);
        }
        q.Flush();
        Assert.Equal([TaskQueue.HistoryWhat], failures);
        // Nothing is lost: the oldest stays in the queue until the history has it, and the queue itself is still written.
        Assert.Equal(TaskQueue.FinishedTasksKept + 1, q.Count);
        Assert.Equal(TaskQueue.FinishedTasksKept + 1, TitlesOnDisk(QueueFile).Count);
    }
}
