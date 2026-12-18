namespace Vision.Core.Tests;

/// <summary>Ported from ChatMetaHostTests.swift: what the chat's log keeps of its metadata — rows without a time, when a chat
/// started, reply footers, file edits and messages sent into a running turn — and that one unreadable extra never hides a
/// chat.</summary>
public sealed class ChatMetaLogTests : IDisposable
{
    private readonly TempDirectory _dir = new("vision-meta-log");
    private readonly List<ConversationLog> _logs = [];

    public void Dispose()
    {
        foreach (var log in _logs) log.Flush(wait: true);
        _dir.Dispose();
    }

    private ConversationLog NewLog()
    {
        var log = new ConversationLog(_dir.Path);
        _logs.Add(log);
        return log;
    }

    /// <summary>The chat's file as on disk, once every log has written what it was gathering.</summary>
    private string Raw(string id)
    {
        foreach (var log in _logs) log.Flush(wait: true);
        return File.ReadAllText(Path.Combine(_dir.Path, id + ".json"));
    }

    [Fact]
    public void AnOlderLogWithoutTimesStillLoadsAndShowsNoTime()
    {
        File.WriteAllText(Path.Combine(_dir.Path, "old.json"),
            """{"session":{"id":"old","title":"Old","updatedAt":"2026-01-01T00:00:00Z"},"items":[{"seq":0,"kind":"user","text":"hi","isError":false}]}""");
        var log = NewLog();
        Assert.Null(log.Session("old")!.StartedAt); // no time to start from: none is made up
        var row = Assert.Single(log.LoadItems("old"));
        Assert.Equal("hi", row.Text);
        Assert.Null(TranscriptStamp.Known(row.At));

        // Written back, the row still has no time (not the placeholder date).
        log.Touch("old");
        Assert.DoesNotContain("\"at\"", Raw("old"));
        Assert.Null(TranscriptStamp.Known(Assert.Single(NewLog().LoadItems("old")).At));
    }

    [Fact]
    public void ARowWithExtrasThisBuildCannotReadStillLoadsTheChat()
    {
        // A later build's edit operation, a footer missing keys this build needs, a time and a flag it can't read.
        File.WriteAllText(Path.Combine(_dir.Path, "newer.json"), """
            {"session":{"id":"newer","title":"Newer","updatedAt":"2026-01-01T00:00:00Z"},"items":[
              {"seq":0,"kind":"user","text":"go","isError":false,"at":"2026-01-01T00:00:00Z","steered":"yes"},
              {"seq":1,"kind":"tool","text":"ok","toolName":"edit","isError":false,"at":901,
               "edits":[{"path":"/a","operation":"renamed"},{"path":"/b","operation":"modified","added":1,"removed":0}]},
              {"seq":2,"kind":"assistant","text":"done","isError":false,"at":"2026-01-01T00:00:02Z","stats":{"outputTokens":5}}]}
            """);
        var rows = NewLog().LoadItems("newer");
        Assert.Equal(["go", "ok", "done"], rows.Select(r => r.Text));
        Assert.False(rows[0].Steered);
        Assert.Null(TranscriptStamp.Known(rows[1].At));
        Assert.Equal([new FileEdit("/b", FileEditOperation.Modified, 1, 0)], rows[1].Edits!); // only the edit this build can't read drops
        Assert.Null(rows[2].Stats);
    }

    [Fact]
    public void ANewChatRecordsWhenItStarted()
    {
        var log = NewLog();
        log.Upsert("n", null, "New chat", null);
        var started = log.Session("n")!.StartedAt;
        Assert.NotNull(started);
        Assert.True(Math.Abs((DateTimeOffset.Now - started!.Value).TotalSeconds) < 5);
        Assert.Equal(started, NewLog().Session("n")!.StartedAt);
        // Upserting again (a rename, a new preset) keeps it.
        log.Upsert("n", null, "Renamed", null);
        Assert.Equal(started, log.Session("n")!.StartedAt);
    }

    [Fact]
    public void StartTimeComesFromTheFirstRowForFilesThatPredateIt()
    {
        File.WriteAllText(Path.Combine(_dir.Path, "s.json"),
            """{"session":{"id":"s","title":"T","updatedAt":"2026-03-02T00:00:00Z"},"items":[{"seq":0,"kind":"user","text":"hi","isError":false,"at":"2026-03-01T10:00:00Z"}]}""");
        Assert.Equal(DateTimeOffset.Parse("2026-03-01T10:00:00Z"), NewLog().Session("s")!.StartedAt);
    }

    [Fact]
    public void FootersAndEditsSurviveARelaunch()
    {
        var log = NewLog();
        log.Upsert("c", @"C:\repo", "Work", null);
        log.RecordItem("c", "user", "go");
        var edit = new FileEdit(@"C:\repo\a.cs", FileEditOperation.Modified, 3, 1);
        log.RecordItem("c", "tool", "Edited", "edit", "a.cs", "Edited", edits: [edit]);
        log.RecordItem("c", "assistant", "Done.");
        var stats = new GenerationStats(120, true, 40, 0.5, 9);
        log.UpdateLast("c", "assistant", r => r with { Stats = stats });
        Assert.Contains("\"operation\":\"modified\"", Raw("c"));

        var reopened = NewLog();
        var rows = reopened.LoadItems("c");
        Assert.Equal([edit], rows.Single(r => r.Kind == "tool").Edits!);
        Assert.Equal(stats, rows.Single(r => r.Kind == "assistant").Stats);
        Assert.NotNull(TranscriptStamp.Known(rows[0].At));
        Assert.Null(rows[0].Edits);
        Assert.DoesNotContain("\"edits\":[]", Raw("c"));

        // A turn with no answer of its own leaves the earlier turn's footer alone.
        reopened.RecordItem("c", "user", "again");
        reopened.UpdateLast("c", "assistant", r => r with { Stats = new GenerationStats(7, true, null, null, 1) });
        Assert.Equal(stats, NewLog().LoadItems("c").Single(r => r.Kind == "assistant").Stats);
    }

    [Fact]
    public void AMessageSentMidTurnIsMarkedAndTheFooterStillFindsItsAnswer()
    {
        var log = NewLog();
        log.Upsert("c", null, "Work", null);
        log.RecordItem("c", "user", "go");
        log.RecordItem("c", "tool", "Edited", "edit", "a.cs", "Edited");
        log.RecordItem("c", "user", "also b", steered: true);
        log.RecordItem("c", "assistant", "Both done.");
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(Raw("c"), "\"steered\"")); // only the mid-turn message is marked

        var rows = NewLog().LoadItems("c");
        Assert.Equal([false, false, true, false], rows.Select(r => r.Steered));
        // The mid-turn message is part of the turn: the footer goes on the answer after it.
        var stats = new GenerationStats(3, true, null, null, 1);
        log.UpdateLast("c", "assistant", r => r with { Stats = stats });
        Assert.Equal(stats, NewLog().LoadItems("c")[3].Stats);
    }

    [Fact]
    public void AnImportedChatStartsWithItsFirstRow()
    {
        var log = NewLog();
        var at = DateTimeOffset.Parse("2026-02-01T08:00:00Z");
        log.Import(new LogSession { Id = "imp", Title = "Imported", UpdatedAt = at.AddHours(1) },
            [new LogItemRow("", 0, "user", "hi", null, null, null, false, at)]);
        Assert.Equal(at, NewLog().Session("imp")!.StartedAt);
        log.SetStartedAt("imp", at.AddDays(-1));
        Assert.Equal(at.AddDays(-1), NewLog().Session("imp")!.StartedAt);
    }
}
