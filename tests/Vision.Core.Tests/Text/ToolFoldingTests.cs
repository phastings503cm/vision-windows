namespace Vision.Core.Tests;

/// <summary>A run of finished tool calls between two messages folds into one line, "Used 9 tools · Read ×4 · …" (Vision for
/// macOS 0.22).</summary>
public sealed class ToolFoldingTests
{
    private static bool[] Rows(string pattern) => pattern.Select(c => c == 't').ToArray();

    [Fact]
    public void ThreeOrMoreFoldableRowsInARowFold()
    {
        // m = a message (or anything else that ends a run), t = a finished call that worked.
        Assert.Equal([(1, 3)], ToolFolding.Runs(Rows("mtttm")));
        Assert.Equal([(0, 5)], ToolFolding.Runs(Rows("ttttt")));
        Assert.Equal([(0, 3), (4, 4)], ToolFolding.Runs(Rows("tttmtttt")));
    }

    [Fact]
    public void TwoStayAsTheyAreAndAnythingElseBreaksTheRun()
    {
        Assert.Empty(ToolFolding.Runs(Rows("ttm")));
        Assert.Empty(ToolFolding.Runs(Rows("ttmttmt")));
        Assert.Empty(ToolFolding.Runs([]));
        // A running or failed call in the middle (not foldable) splits the run.
        Assert.Equal([(3, 3)], ToolFolding.Runs(Rows("ttmtttm")));
    }

    [Fact]
    public void TheSummaryCountsEachToolCommonestFirst()
    {
        Assert.Equal("Used 6 tools · Read ×3 · Search ×2 · Run",
            ToolFolding.Summary(["Search", "Read", "Read", "Run", "Read", "Search"]));
        Assert.Equal("Used 1 tool · Read", ToolFolding.Summary(["Read"]));
        Assert.Equal("Used 9 tools · Read ×4 · Edit ×3 · Run ×2",
            ToolFolding.Summary(["Read", "Edit", "Run", "Read", "Edit", "Read", "Run", "Edit", "Read"]));
    }

    [Fact]
    public void TiesKeepTheOrderTheyFirstRan()
    {
        Assert.Equal("Used 4 tools · Edit ×2 · Read ×2", ToolFolding.Summary(["Edit", "Read", "Read", "Edit"]));
        Assert.Equal("Used 3 tools · Run · Fetch · List", ToolFolding.Summary(["Run", "Fetch", "List"]));
    }
}
