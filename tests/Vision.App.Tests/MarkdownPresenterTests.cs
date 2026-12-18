using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Vision.App.Views.Chat;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>A streaming reply is parsed off the UI thread at most every 300 ms, and the blocks already on screen are kept (a
/// code block above the growing paragraph is the same control afterwards).</summary>
public sealed class MarkdownPresenterTests
{
    private static MarkdownPresenter Host(string markdown)
    {
        var presenter = new MarkdownPresenter { Markdown = markdown, FontSize = 14 };
        var window = new Window
        {
            Content = new StackPanel { Children = { presenter } },
            Width = 800,
            Height = 600,
            ShowActivated = false,
            WindowStyle = WindowStyle.None,
            Left = -10_000,
        };
        window.Show();
        window.UpdateLayout();
        return presenter;
    }

    private static async Task Settle(MarkdownPresenter presenter, string expected)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!presenter.ShownBlocks.SequenceEqual(Markdown.Parse(expected)))
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("the streamed text never reached the document");
            await Task.Delay(20);
        }
    }

    [Fact]
    public void ACodeBlockAboveTheStreamingParagraphIsKept() => UiThread.Run(async () =>
    {
        const string first = "intro\n\n```cs\nx\n```\n\nmore";
        var presenter = Host(first);
        var blocks = presenter.Document.Blocks.ToList();
        Assert.Equal(3, blocks.Count);
        var code = Assert.IsType<BlockUIContainer>(blocks[1]);

        presenter.Markdown = first + " words";
        // Not on the token: once the pacer lets it (at most every 300 ms), off the UI thread.
        await Settle(presenter, first + " words");
        var after = presenter.Document.Blocks.ToList();
        Assert.Equal(3, after.Count);
        Assert.Same(blocks[0], after[0]);
        Assert.Same(code, after[1]);
        Assert.NotSame(blocks[2], after[2]);
        Assert.Equal("more words", new TextRange(after[2].ContentStart, after[2].ContentEnd).Text);
        // The last block sits flush with the bottom; the one above it keeps its own margin.
        Assert.Equal(0, after[2].Margin.Bottom);
        Assert.Equal(10, after[1].Margin.Bottom);
    });

    [Fact]
    public void AStreamingReplyIsParsedAFewTimesASecondNotPerChunk() => UiThread.Run(async () =>
    {
        var presenter = Host("Hello");
        await Task.Delay(50);
        Assert.True(presenter.IsLoaded);
        var text = "Hello";
        var changes = 0;
        // Every document the presenter showed meanwhile (each parse that landed is a new list of blocks).
        var shown = new HashSet<object>(ReferenceEqualityComparer.Instance) { presenter.ShownBlocks };
        var started = DateTime.UtcNow;
        while (DateTime.UtcNow - started < TimeSpan.FromMilliseconds(250))
        {
            text += " word";
            presenter.Markdown = text;
            changes++;
            // Not on the chunk: more of the same reply is parsed later, off the UI thread.
            Assert.False(presenter.ShownBlocks.SequenceEqual(Markdown.Parse(text)), "parsed on the UI thread, on the chunk");
            shown.Add(presenter.ShownBlocks);
            await Task.Delay(5);
            shown.Add(presenter.ShownBlocks);
        }
        Assert.True(changes > 10);
        // Within one interval (300 ms) at most one parse lands, however many chunks came.
        Assert.True(shown.Count <= 2, $"{shown.Count - 1} parses landed for {changes} chunks in 250 ms");
        await Settle(presenter, text);
        Assert.Equal(text, new TextRange(presenter.Document.ContentStart, presenter.Document.ContentEnd).Text.TrimEnd('\r', '\n'));
    });

    [Fact]
    public void AnotherMessageInTheSameControlIsShownAtOnce() => UiThread.Run(() =>
    {
        var presenter = Host("First reply");
        presenter.Markdown = "Something else entirely";
        // Not more of the same reply: rendered now, not after the pacer.
        Assert.Equal(Markdown.Parse("Something else entirely"), presenter.ShownBlocks);
        return Task.CompletedTask;
    });
}
