using System.Windows;
using System.Windows.Controls;
using Vision.App.Model;
using Vision.App.Views.Chat;

namespace Vision.App.Tests;

/// <summary>The chat holds still while the agent works (Vision for macOS 0.23.1): the working line's words change but the line
/// stays, and the thinking preview is three lines tall from its first word.</summary>
public sealed class SteadyTranscriptTests
{
    [Fact]
    public void WhatTheAppIsDoingAndARetryWinOverWriting() => UiThread.Run(() =>
    {
        var chat = new SessionVM("c", "Chat", null) { Running = true };
        var footer = new ThinkingFooter { Session = chat };
        chat.AppendDelta("Half a reply");
        chat.Activity = "Compacting the conversation…";
        Assert.Equal("Compacting the conversation…", footer.Headline);
        chat.Activity = null;
        Assert.Equal("Writing…", footer.Headline);
        chat.Retry = new RetryState(0, "timed out", DateTimeOffset.Now.AddSeconds(5));
        Assert.StartsWith("Model unavailable (timed out)", footer.Headline);
        chat.Retry = null;
        chat.Stopping = true;
        Assert.Equal("Stopping…", footer.Headline);
        Assert.True(footer.IsVisible);
        footer.Session = null;
        return Task.CompletedTask;
    });

    [Fact]
    public void TheThinkingPreviewKeepsThreeLinesFromItsFirstWord() => UiThread.Run(() =>
    {
        var text = new TextBlock { Text = "Reading", FontSize = 11.5, TextWrapping = TextWrapping.Wrap };
        var box = new ThinkingTailBox { Child = text };
        var below = new Border { Height = 20 };
        var window = new Window
        {
            Content = new StackPanel { Children = { box, below } },
            Width = 300,
            Height = 300,
            ShowActivated = false,
            WindowStyle = WindowStyle.None,
            Left = -10_000,
            Top = 0,
        };
        window.Show();
        try
        {
            window.UpdateLayout();
            var line = text.ActualHeight;
            var reserved = box.ActualHeight;
            Assert.True(line > 5, $"one line is {line:F1} px");
            Assert.True(reserved >= 3 * line - 1 && reserved < 4 * line, $"three lines ({line:F1} px each) take {reserved:F1} px");
            // A few words sit at its top.
            Assert.Equal(0, text.TranslatePoint(new Point(0, 0), box).Y, 1);
            var rowBelow = below.TranslatePoint(new Point(0, 0), window).Y;

            // A second line, then many: what is under it doesn't move.
            text.Text = "Reading the build output and the failing test to see which assertion";
            window.UpdateLayout();
            Assert.Equal(reserved, box.ActualHeight, 1);
            Assert.Equal(rowBelow, below.TranslatePoint(new Point(0, 0), window).Y, 1);
            text.Text = string.Join(" ", Enumerable.Repeat("the build passes but the export test fails on the empty file case", 12));
            window.UpdateLayout();
            Assert.Equal(reserved, box.ActualHeight, 1);
            Assert.Equal(rowBelow, below.TranslatePoint(new Point(0, 0), window).Y, 1);
            // More than fits: its newest lines at the bottom, the first ones cut off above.
            var top = text.TranslatePoint(new Point(0, 0), box).Y;
            Assert.True(top < 0, $"the text starts {top:F1} px into the box");
            Assert.Equal(box.ActualHeight, top + text.ActualHeight, 1);
        }
        finally
        {
            window.Close();
        }
        return Task.CompletedTask;
    });
}
