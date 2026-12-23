using System.Globalization;
using Vision.App.Views.Chat;

namespace Vision.App.Tests;

/// <summary>Ported from GatePreviewTests.swift (Vision for macOS 0.24): a permission card shows a few short lines of a long
/// command, so it never grows past the window and pushes its own buttons out of sight.</summary>
public sealed class GatePreviewTests
{
    [Fact]
    public void ShortDetailIsShownWhole()
    {
        var preview = new GatePreview("Run command: ls -la");
        Assert.Equal("Run command: ls -la", preview.Shown);
        Assert.False(preview.IsCut);
        Assert.Equal("Run command: ls -la", preview.Full);
    }

    [Fact]
    public void LongScriptIsCutToAFewLines()
    {
        var script = string.Join("\n", Enumerable.Range(1, 400).Select(n => $"echo line {n}"));
        var preview = new GatePreview("Run command: " + script);
        Assert.True(preview.IsCut);
        Assert.Equal(GatePreview.MaxLines, preview.Shown.Split('\n').Length);
        Assert.Equal(400, preview.TotalLines);
        Assert.Equal($"Show all {400.ToString("N0", CultureInfo.CurrentCulture)} lines", preview.MoreLabel);
    }

    [Fact]
    public void WindowsLineEndingsCountAsLines()
    {
        var preview = new GatePreview(string.Join("\r\n", Enumerable.Range(1, 10).Select(n => $"Write-Output {n}")));
        Assert.Equal(10, preview.TotalLines);
        Assert.DoesNotContain('\r', preview.Shown);
        Assert.Equal(GatePreview.MaxLines, preview.Shown.Split('\n').Length);
    }

    [Fact]
    public void OneVeryLongLineIsCut()
    {
        var line = new string('x', 5_000);
        var preview = new GatePreview(line);
        Assert.True(preview.IsCut);
        Assert.Equal(GatePreview.MaxLineLength + 1, preview.Shown.Length);
        Assert.EndsWith("…", preview.Shown);
        Assert.Equal("Show all", preview.MoreLabel);
    }

    [Fact]
    public void ExpandedTextHasACeiling()
    {
        var huge = new string('y', GatePreview.MaxFullLength + 10_000);
        var preview = new GatePreview(huge);
        Assert.True(preview.Full.Length < GatePreview.MaxFullLength + 100);
        Assert.Contains("more characters not shown", preview.Full);
    }
}
