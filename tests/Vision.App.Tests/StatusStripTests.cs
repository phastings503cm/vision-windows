using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Vision.App.Infrastructure;

namespace Vision.App.Tests;

/// <summary>The bars above the composer share one look, and spinners sit in a fixed 14 px square (Vision for macOS 0.23
/// StatusStripStyle and StatusSpinner).</summary>
public sealed class StatusStripTests
{
    [Fact]
    public void EveryBarGetsTheSameCornerHairlinePaddingAndFontSize() => UiThread.Run(() =>
    {
        var plain = new Border();
        StatusStrip.SetLook(plain, StatusStrip.Surface);
        var tinted = new Border();
        StatusStrip.Apply(tinted, "SystemFillColorCautionBackgroundBrush");
        foreach (var bar in new[] { plain, tinted })
        {
            Assert.Equal(new CornerRadius(8), bar.CornerRadius);
            Assert.Equal(new Thickness(10, 6, 10, 6), bar.Padding);
            Assert.Equal(new Thickness(1), bar.BorderThickness);
            Assert.Equal(12, TextElement.GetFontSize(bar));
        }
        return Task.CompletedTask;
    });

    [Fact]
    public void ASpinnerSitsInTheSquareAFinishedRowsMarkTakes() => UiThread.Run(() =>
    {
        var spinner = new Spinner { Width = 12, Height = 12 };
        var slot = StatusStrip.Slot(spinner);
        Assert.Equal(StatusStrip.SlotSize, slot.Width);
        Assert.Equal(StatusStrip.SlotSize, slot.Height);
        Assert.Equal(14, StatusStrip.SlotSize);
        Assert.Same(spinner, Assert.Single(slot.Children.Cast<UIElement>()));
        Assert.Equal(HorizontalAlignment.Center, spinner.HorizontalAlignment);
        return Task.CompletedTask;
    });
}
