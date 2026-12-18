namespace Vision.Core.Tests;

/// <summary>A streaming reply's Markdown is parsed at most every 300 ms, and blocks compare by content so the ones already on
/// screen are kept (ported from the Mac's ChatResponsivenessTests "Streaming markdown").</summary>
public sealed class MarkdownStreamingTests
{
    [Fact]
    public void AStreamingReplyParsesAtMostEveryInterval()
    {
        var pacer = new MarkdownParsePacer();
        var now = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(TimeSpan.Zero, pacer.Delay(now)); // nothing parsed yet: at once
        pacer.LastParsedAt = now;
        Assert.Equal((MarkdownParsePacer.Interval - TimeSpan.FromMilliseconds(100)).TotalMilliseconds,
            pacer.Delay(now.AddMilliseconds(100)).TotalMilliseconds, 3);
        Assert.Equal(TimeSpan.Zero, pacer.Delay(now.AddSeconds(1)));
        pacer.Pending = true;
        var generation = pacer.Generation;
        pacer.Cancel();
        Assert.False(pacer.Pending);
        Assert.NotEqual(generation, pacer.Generation); // a parse still in flight is dropped
        Assert.Equal(TimeSpan.FromMilliseconds(300), MarkdownParsePacer.Interval);
    }

    [Fact]
    public void MarkdownBlocksCompareByContent()
    {
        // The transcript keeps a reply's blocks that are equal: a re-parse of the same text must be.
        const string text = "# Title\n\nSome *text*\n\n- a\n- b\n\n```cs\nvar x = 1;\n```\n\n---";
        Assert.Equal(Markdown.Parse(text), Markdown.Parse(text));
        Assert.NotEqual(Markdown.Parse("one"), Markdown.Parse("two"));
    }

    [Fact]
    public void TablesCompareByContent()
    {
        const string table = "| a | b |\n|---|---|\n| 1 | 2 |\n| 3 | 4 |";
        var first = Assert.IsType<MarkdownBlock.Table>(Assert.Single(Markdown.Parse(table)));
        var second = Assert.IsType<MarkdownBlock.Table>(Assert.Single(Markdown.Parse(table)));
        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        Assert.True(first.Equals((MarkdownBlock)second));
        Assert.NotEqual(first, Assert.IsType<MarkdownBlock.Table>(Assert.Single(Markdown.Parse(table + "\n| 5 | 6 |"))));
        Assert.NotEqual(first, Assert.IsType<MarkdownBlock.Table>(Assert.Single(Markdown.Parse(table.Replace("| 3 |", "| 9 |")))));
    }

    [Fact]
    public void MoreOfAStreamingReplyLeavesTheBlocksAboveItsLastOneAsTheyWere()
    {
        // What the presenter relies on: a chunk that grows the last paragraph changes only the last block.
        var before = Markdown.Parse("intro\n\n```cs\nx\n```\n\nmore");
        var after = Markdown.Parse("intro\n\n```cs\nx\n```\n\nmore words");
        Assert.Equal(before.Count, after.Count);
        Assert.Equal(before.Take(before.Count - 1), after.Take(after.Count - 1));
        Assert.NotEqual(before[^1], after[^1]);
    }
}
