using Vision.App.Model;
using Vision.App.Views.Chat;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>The working line under the transcript (Vision for macOS 0.23 ThinkingRow): one steady row while no reply streams,
/// naming the call running and counting its time.</summary>
public sealed class ThinkingFooterTests
{
    [Fact]
    public void TheLineNamesTheCallRunningAndStaysWhileItRuns() => UiThread.Run(() =>
    {
        var chat = new SessionVM("c", "Chat", null) { Running = true };
        var footer = new ThinkingFooter { Session = chat };
        Assert.True(footer.IsVisible);
        Assert.StartsWith("Working…", footer.Headline);

        chat.StartTool("t1", "run_shell_command", "dotnet test");
        Assert.True(footer.IsVisible); // one steady row: it doesn't go away while a call runs
        Assert.Equal("Run dotnet test", footer.Headline);

        chat.FinishTool("t1", true, "Passed", "ok");
        Assert.True(footer.IsVisible);
        Assert.StartsWith("Working…", footer.Headline);
        footer.Session = null;
        return Task.CompletedTask;
    });

    [Fact]
    public void ACallRunningFiveSecondsOrMoreCountsItsTime() => UiThread.Run(() =>
    {
        var chat = new SessionVM("c", "Chat", null) { Running = true };
        var footer = new ThinkingFooter { Session = chat };
        chat.StartTool("t1", "run_shell_command", "dotnet test", DateTimeOffset.Now.AddSeconds(-6));
        Assert.StartsWith("Run dotnet test · ", footer.Headline);
        var now = DateTimeOffset.Now;
        Assert.Equal("Run swift test · 2m 10s", ThinkingFooter.ToolLine(new ToolEntryVM("run_shell_command", "swift test", at: now.AddSeconds(-130)), now));
        Assert.Equal("Run swift test", ThinkingFooter.ToolLine(new ToolEntryVM("run_shell_command", "swift test", at: now.AddSeconds(-4)), now));
        // A skill reads as the skill; a long command is cut in the middle, so its end and the time still show.
        Assert.Equal("Using the pdf skill", ThinkingFooter.ToolLine(new ToolEntryVM("use_skill", "pdf", at: now), now));
        var long_ = ThinkingFooter.ToolLine(new ToolEntryVM("run_shell_command", new string('a', 300) + " --tail", at: now.AddSeconds(-9)), now);
        Assert.EndsWith("--tail · 9s", long_);
        Assert.Contains("…", long_);
        footer.Session = null;
        return Task.CompletedTask;
    });

    [Fact]
    public void TheLineHidesWhileAReplyStreamsAndWhenTheTurnEnds() => UiThread.Run(() =>
    {
        var chat = new SessionVM("c", "Chat", null) { Running = true };
        var footer = new ThinkingFooter { Session = chat };
        chat.AppendDelta("Looking at the build…");
        Assert.NotNull(chat.StreamingId);
        Assert.False(footer.IsVisible); // the reply streaming is what's happening
        chat.EndStreaming();
        Assert.True(footer.IsVisible);
        chat.Running = false;
        Assert.False(footer.IsVisible);
        footer.Session = null;
        return Task.CompletedTask;
    });

    [Fact]
    public void WhatTheAppIsDoingWinsOverTheCallAndARetryWraps() => UiThread.Run(() =>
    {
        var chat = new SessionVM("c", "Chat", null) { Running = true };
        var footer = new ThinkingFooter { Session = chat };
        chat.StartTool("m1", "mouse", "x=1 y=2");
        chat.ShowMachineWait("Waiting for the mouse…");
        Assert.Equal("Waiting for the mouse…", footer.Headline);
        Assert.False(footer.Wraps);
        chat.Retry = new RetryState(1, "timed out", DateTimeOffset.Now.AddSeconds(10));
        Assert.StartsWith("Model unavailable (timed out)", footer.Headline);
        Assert.True(footer.Wraps);
        chat.Retry = null;
        chat.Note("x", MessageRole.Notice);
        footer.Session = null;
        return Task.CompletedTask;
    });
}
