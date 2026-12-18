namespace Vision.Core.Tests;

/// <summary>Where a chat's title came from and when the model last looked at it, kept with the chat — and a chat file from
/// before they were kept still reads.</summary>
public sealed class ConversationLogTitleTests : IDisposable
{
    private readonly TempDirectory _dir = new("vision-log-title");

    public void Dispose() => _dir.Dispose();

    private ConversationLog NewLog() => new(_dir.Path);

    [Fact]
    public void TheTitlesSourceAndLastLookSurviveAReload()
    {
        var log = NewLog();
        log.Upsert("s1", null, "New chat", "workspaceWrite");
        log.SetTitleSource("s1", "auto");
        Assert.Equal("auto", NewLog().Row("s1")!.TitleSource);
        Assert.Null(NewLog().Row("s1")!.TitleCheckedAt);

        var before = DateTimeOffset.Now;
        log.SetTitle("s1", "Parser Refactor Plan", "auto");
        var looked = new DateTimeOffset(2026, 12, 16, 9, 30, 0, TimeSpan.FromHours(-6));
        log.SetTitleCheckedAt("s1", looked);

        var stored = NewLog().Row("s1")!;
        Assert.Equal("Parser Refactor Plan", stored.Title);
        Assert.Equal("auto", stored.TitleSource);
        Assert.Equal(looked, stored.TitleCheckedAt);
        Assert.True(stored.UpdatedAt >= before.AddSeconds(-1)); // a rename is activity

        log.SetTitle("s1", "My Own Name", "user");
        Assert.Equal("user", NewLog().Row("s1")!.TitleSource);
        Assert.Equal("My Own Name", NewLog().Row("s1")!.Title);
    }

    [Fact]
    public void AChatFileFromBeforeTitleSourcesStillReads()
    {
        _dir.Write("old.json",
            """{"session":{"id":"old","title":"Q3 Parser Work","updatedAt":"2026-11-01T10:00:00+00:00"},"items":[{"seq":0,"kind":"user","text":"look at the parser","isError":false,"at":"2026-11-01T10:00:00+00:00"}]}""");
        var row = Assert.Single(NewLog().List());
        Assert.Equal("Q3 Parser Work", row.Title);
        Assert.Null(row.TitleSource);
        Assert.Null(row.TitleCheckedAt);
        Assert.Equal("look at the parser", NewLog().LoadItems("old").Single().Text);
    }

    [Fact]
    public void NothingIsWrittenForAChatThatNeverHadThem()
    {
        var log = NewLog();
        log.Upsert("s1", null, "Typed", null);
        log.Flush(wait: true);
        var text = File.ReadAllText(_dir["s1.json"]);
        Assert.DoesNotContain("titleSource", text, StringComparison.Ordinal);
        Assert.DoesNotContain("titleCheckedAt", text, StringComparison.Ordinal);

        log.SetTitleSource("s1", "user");
        log.Flush(wait: true);
        Assert.Contains("\"titleSource\":\"user\"", File.ReadAllText(_dir["s1.json"]), StringComparison.Ordinal);
        // An unknown chat is left alone.
        log.SetTitleSource("nope", "user");
        log.SetTitle("nope", "x", "auto");
        log.SetTitleCheckedAt("nope", DateTimeOffset.Now);
        log.Flush(wait: true);
        Assert.False(File.Exists(_dir["nope.json"]));
    }
}
