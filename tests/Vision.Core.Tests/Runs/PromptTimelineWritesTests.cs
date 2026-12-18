using System.Text.Json.Nodes;

namespace Vision.Core.Tests;

/// <summary>Vision for macOS 0.22/0.23's prompt ledger rules, on Windows' per-chat Prompts timelines: changes are gathered
/// (1.5 s, longer for a big timeline, up to 20 s) and written off the saving thread, the newest snapshot winning; an
/// unreadable file is moved aside with a name of its own and never written over; a write that fails says so.
/// (testLedgerChangesAreGatheredAndTheNewestWins, testABigLedgerGathersChangesLonger, testAnUnreadableLedgerIsSetAside,
/// testALedgerThatCantBeWrittenSaysSo.)</summary>
public sealed class PromptTimelineWritesTests : IDisposable
{
    private readonly TempDirectory _dir = new("vision-prompt-writes");
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);

    public void Dispose() => _dir.Dispose();

    private static PromptRecord Record(int n, string text = "") => new()
    {
        ChatId = "chat-1", Text = text.Length > 0 ? text : $"prompt {n}", At = Now.AddSeconds(n), Outcome = PromptOutcome.Running,
    };

    [Fact]
    public void ChangesAreGatheredAndTheNewestWins()
    {
        var store = new PromptTimelineStore(_dir["prompt-timeline"]) { WriteDelay = TimeSpan.FromHours(1) };
        var records = new List<PromptRecord>();
        for (var n = 0; n < 30; n++)
        {
            records.Add(Record(n));
            store.Save("chat-1", records);
        }
        records[^1].Outcome = PromptOutcome.Completed;
        records[^1].FinishedAt = records[^1].At.AddSeconds(4);
        store.Save("chat-1", records);
        Assert.False(File.Exists(store.FilePath("chat-1"))); // nothing written yet: it waits
        // What waits is what reads back, and it is a snapshot: a later change to the records isn't in it.
        Assert.Equal(30, store.Load("chat-1")!.Count);
        records[0].Text = "changed afterwards";
        Assert.Equal("prompt 0", store.Load("chat-1")![0].Text);

        store.Flush("chat-1");
        var reloaded = new PromptTimelineStore(_dir["prompt-timeline"]).Load("chat-1")!;
        Assert.Equal(30, reloaded.Count);
        Assert.Equal(4, reloaded[^1].DurationSeconds);
    }

    [Fact]
    public async Task AGatheredWriteLandsByItself()
    {
        var store = new PromptTimelineStore(_dir["prompt-timeline"]) { WriteDelay = TimeSpan.FromMilliseconds(50) };
        store.Save("chat-1", [Record(1)]);
        store.Save("chat-1", [Record(1), Record(2)]);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!File.Exists(store.FilePath("chat-1")))
        {
            Assert.True(DateTime.UtcNow < deadline, "the gathered write never landed");
            await Task.Delay(10);
        }
        await Task.Delay(100);
        Assert.Equal(2, JsonNode.Parse(File.ReadAllText(store.FilePath("chat-1")))!["prompts"]!.AsArray().Count);
    }

    [Fact]
    public void ABigTimelineGathersLonger()
    {
        var folder = _dir["prompt-timeline"];
        var store = new PromptTimelineStore(folder) { WriteDelay = TimeSpan.FromSeconds(1.5) };
        Assert.Equal(TimeSpan.FromSeconds(1.5), store.CurrentGatherDelay("chat-1"));
        var records = Enumerable.Range(0, PromptTimeline.MaxRecordsPerChat).Select(n => Record(n, $"prompt {n}: " + new string('w', 2_000))).ToList();
        store.Save("chat-1", records);
        store.Flush("chat-1");
        var size = new FileInfo(store.FilePath("chat-1")).Length;
        Assert.True(size > 600_000, $"{size} bytes");
        var delay = store.CurrentGatherDelay("chat-1");
        Assert.True(delay > TimeSpan.FromSeconds(5), $"a timeline of {size} bytes waits {delay} between writes");
        Assert.True(delay <= PromptTimelineStore.MaxGatherDelay);
        // Read back at the next launch, it starts out gathering longer too.
        Assert.True(new PromptTimelineStore(folder) { WriteDelay = TimeSpan.FromSeconds(1.5) }.CurrentGatherDelay("chat-1") > TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.Zero, new PromptTimelineStore(folder) { WriteDelay = TimeSpan.Zero }.CurrentGatherDelay("chat-1"));
    }

    [Fact]
    public void TwoUnreadableFilesInOneSecondAreBothKept()
    {
        var store = new PromptTimelineStore(_dir.Path);
        File.WriteAllText(store.FilePath("c"), "{ not json");
        Assert.Null(store.Load("c"));
        File.WriteAllText(store.FilePath("c"), "{ not json either");
        Assert.Null(store.Load("c"));
        var aside = Directory.GetFiles(_dir.Path, "c.unreadable-*.json");
        Assert.True(aside.Length == 2, string.Join(", ", aside.Select(Path.GetFileName)));
        Assert.Equal(["{ not json", "{ not json either"], aside.Select(File.ReadAllText).Order(StringComparer.Ordinal));
        Assert.Empty(store.ChatIds());
    }

    [WindowsFact]
    public void AFileThatCantBeMovedAsideIsNeverWrittenOver()
    {
        var store = new PromptTimelineStore(_dir.Path) { WriteDelay = TimeSpan.Zero };
        File.WriteAllText(store.FilePath("c"), "{ not json");
        using (new FileStream(store.FilePath("c"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Null(store.Load("c")); // held by another program: it can't be moved
        }
        store.Save("c", [Record(1)]);
        store.Flush("c");
        Assert.Equal("{ not json", File.ReadAllText(store.FilePath("c")));
        Assert.Empty(Directory.GetFiles(_dir.Path, "c.unreadable-*.json"));
    }

    [Fact]
    public void AWriteThatFailsSaysSo()
    {
        // A file where the folder should be: nothing can be written.
        var blocker = _dir.Write("prompt-timeline", "not a folder");
        var store = new PromptTimelineStore(blocker) { WriteDelay = TimeSpan.FromHours(1) };
        var failures = new List<string>();
        var recovered = 0;
        store.WriteFailed += failures.Add;
        store.WriteRecovered += () => recovered++;
        store.Save("chat-1", [Record(1)]);
        store.FlushAll();
        Assert.False(string.IsNullOrWhiteSpace(Assert.Single(failures)));
        Assert.Equal("the prompt history", PromptTimelineStore.What);

        File.Delete(blocker);
        store.Save("chat-1", [Record(1), Record(2)]);
        store.FlushAll();
        Assert.Equal(1, recovered);
        Assert.Equal(2, store.Load("chat-1")!.Count);
    }

    [Fact]
    public void AWriteThatFailedStaysWaitingForTheFlushOnQuit()
    {
        // The last change couldn't be written; nothing changes after it, and the disk is fine again when the app quits.
        var blocker = _dir.Write("prompt-timeline", "not a folder");
        var store = new PromptTimelineStore(blocker) { WriteDelay = TimeSpan.FromHours(1) };
        store.Save("chat-1", [Record(1), Record(2)]);
        store.FlushAll();
        Assert.Equal(2, store.Load("chat-1")!.Count); // what reads back is the change, not what is on disk
        Assert.Contains("chat-1", store.ChatIds());

        // A chat deleted meanwhile isn't brought back by it.
        store.Save("chat-2", [Record(3)]);
        store.FlushAll();
        store.Delete("chat-2");

        File.Delete(blocker);
        store.FlushAll();
        Assert.Equal(2, JsonNode.Parse(File.ReadAllText(store.FilePath("chat-1")))!["prompts"]!.AsArray().Count);
        Assert.False(File.Exists(store.FilePath("chat-2")));
        Assert.Null(store.Load("chat-2"));
    }

    [Fact]
    public void ADeletedChatsWaitingChangesNeverLand()
    {
        var store = new PromptTimelineStore(_dir.Path) { WriteDelay = TimeSpan.FromHours(1) };
        store.Save("chat-1", [Record(1)]);
        store.Delete("chat-1");
        store.FlushAll();
        Assert.False(File.Exists(store.FilePath("chat-1")));
        Assert.Null(store.Load("chat-1"));
    }
}
