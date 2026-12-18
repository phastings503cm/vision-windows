namespace Vision.Core.Tests;

/// <summary>Ported from StatusReplyTests.swift (ToolRunSummary): a run of tool calls said as a sentence, and the working line's
/// elapsed time.</summary>
public sealed class ToolRunSummaryTests
{
    [Fact]
    public void CallsAreSaidInTheOrderTheyFirstHappened()
    {
        (string, string, bool)[] calls =
        [
            ("run_shell_command", "swift build", true), ("edit", "a.swift", true), ("edit", "b.swift", true),
            ("run_shell_command", "swift test", true),
        ];
        Assert.Equal("Ran 2 commands, edited 2 files", ToolRunSummary.Sentence(calls));
    }

    [Fact]
    public void FileWorkCountsFilesAndFailuresAreCounted()
    {
        (string, string, bool)[] calls = [("read_file", "a.swift", true), ("read_file", "a.swift", true), ("grep", "TODO", false)];
        Assert.Equal("Read a file, searched the code, 1 failed", ToolRunSummary.Sentence(calls));
    }

    [Fact]
    public void ManyKindsEndInAndMore()
    {
        var calls = new[] { "read_file", "edit", "run_shell_command", "web_fetch", "browser_click" }.Select(n => (n, "x", true)).ToList();
        Assert.Equal("Read a file, edited a file, ran a command, 2 more", ToolRunSummary.Sentence(calls));
        Assert.Equal("", ToolRunSummary.Sentence([]));
    }

    [Fact]
    public void EveryKindHasItsOwnWords()
    {
        string Said(string name, int times) => ToolRunSummary.Sentence(Enumerable.Range(0, times).Select(i => (name, $"p{i}", true)).ToList());
        Assert.Equal("Wrote 3 files", Said("write_file", 3));
        Assert.Equal("Listed a folder", Said("list_directory", 1));
        Assert.Equal("Fetched 2 pages", Said("web_fetch", 2));
        Assert.Equal("Updated the to-do list", Said("todo_write", 4));
        Assert.Equal("Started 2 subagents", Said("delegate", 2));
        Assert.Equal("Used the browser 3 times", Said("browser_navigate", 3));
        Assert.Equal("Used the screen", Said("focus_app", 1));
        Assert.Equal("Managed processes 2 times", Said("inspect_process", 2));
        Assert.Equal("Used 2 skills", Said("use_skill", 2));
        Assert.Equal("Searched 2 times", Said("glob", 2));
        // A tool it has no words for is named ("used view image").
        Assert.Equal("Used view image", Said("view_image", 1));
        Assert.Equal("Used vault search 2 times", Said("vault_search", 2));
        // Reads with no preview to tell their files apart count the calls.
        Assert.Equal("Read 2 files", ToolRunSummary.Sentence([("read_file", "", true), ("read_file", "", true)]));
    }

    [Theory]
    [InlineData(0, "0s")]
    [InlineData(42, "42s")]
    [InlineData(185, "3m 05s")]
    [InlineData(3_599, "59m 59s")]
    [InlineData(3_720, "1h 02m")]
    public void ElapsedTimeReadsLikeTheWorkingLine(int seconds, string said) => Assert.Equal(said, ToolRunSummary.Elapsed(seconds));
}
