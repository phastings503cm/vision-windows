using Vision.App.Model;
using Vision.App.Views.Chat;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>The quiet line under a finished turn (Vision for macOS 0.23 TurnFooter): "4 files changed › · Review · 12 prompts ›".</summary>
public sealed class TurnFooterTests
{
    private static SessionVM Chat(int prompts, params string[] files)
    {
        var chat = new SessionVM("c", "Chat", @"C:\repo");
        for (var i = 0; i < prompts; i++) chat.PromptHistory.Add(new PromptRecord { ChatId = "c", Text = $"prompt {i}" });
        chat.RecordFileChanges(files.Select(f => new FileChange(@"C:\repo\" + f, FileChangeKind.Modified)));
        return chat;
    }

    [Fact]
    public void ItSaysHowManyFilesChangedAndIsHiddenWhileATurnRuns() => UiThread.Run(() =>
    {
        var chat = Chat(1, "a.cs");
        var footer = new TurnFooter { Session = chat };
        Assert.True(footer.IsVisible);
        Assert.Equal("1 file changed", footer.FilesLabel);
        Assert.False(footer.HasPrompts); // one prompt isn't worth a link
        Assert.True(footer.ShowsReview);

        chat.Running = true;
        Assert.False(footer.IsVisible); // the bottom of the transcript doesn't shift as files change mid-turn
        chat.RecordFileChanges([new FileChange(@"C:\repo\b.cs", FileChangeKind.Created)]);
        chat.Running = false;
        Assert.True(footer.IsVisible);
        Assert.Equal("2 files changed", footer.FilesLabel);
        Assert.Equal(["b.cs", "a.cs"], footer.Files.Select(f => f.Name)); // relative to the project, newest first
        return Task.CompletedTask;
    });

    [Fact]
    public void PromptsAloneAreALineToo() => UiThread.Run(() =>
    {
        var chat = Chat(3);
        var footer = new TurnFooter { Session = chat };
        Assert.True(footer.IsVisible);
        Assert.False(footer.HasFiles);
        Assert.Equal("3 prompts", footer.PromptsLabel);
        Assert.False(footer.ShowsPromptsSeparator);
        Assert.False(footer.ShowsReview);

        var quiet = new TurnFooter { Session = Chat(1) };
        Assert.False(quiet.IsVisible); // nothing to say

        chat.PromptHistory.Add(new PromptRecord { ChatId = "c", Text = "one more" });
        chat.NotifyPromptsChanged();
        Assert.Equal("4 prompts", footer.PromptsLabel);
        return Task.CompletedTask;
    });

    [Fact]
    public void TheChipsAreClosedUntilAskedForAndReviewStepsAsideForThePanel() => UiThread.Run(() =>
    {
        var footer = new TurnFooter { Session = Chat(2, "a.cs", "b.cs") };
        Assert.False(footer.ShowsChips);
        Assert.Equal("Show the files this chat's tools touched", footer.FilesToolTip);
        footer.FilesOpen = true;
        Assert.True(footer.ShowsChips);
        Assert.Equal("Hide the files", footer.FilesToolTip);
        Assert.True(footer.ShowsPromptsSeparator);

        footer.ReviewOffered = false; // the Changed Files panel is open
        Assert.False(footer.ShowsReview);

        // Another chat starts with its chips closed.
        footer.Session = Chat(2, "c.cs");
        Assert.False(footer.FilesOpen);
        Assert.Equal("1 file changed", TurnFooter.FilesChanged(1));
        Assert.Equal("4 files changed", TurnFooter.FilesChanged(4));
        return Task.CompletedTask;
    });
}
