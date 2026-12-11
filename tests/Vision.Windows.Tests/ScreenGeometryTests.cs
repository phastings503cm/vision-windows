using Vision.Windows;
using Xunit;

namespace Vision.Windows.Tests;

/// <summary>A screenshot's pixels are not the screen's: the picture is downscaled and a window or area has an offset. `mouse`
/// takes `coordinates: "picture"` or `"normalized"` and converts itself, and says what it did. The same rules as Vision for
/// macOS's ScreenGeometryTests.</summary>
public class ScreenGeometryTests
{
    private static CaptureGeometry Screen => new()
    {
        Label = "main display", X = 0, Y = 0, Width = 1920, Height = 1080, PixelWidth = 1600, PixelHeight = 900,
    };

    [Fact]
    public void APicturePixelMapsThroughTheScale()
    {
        // 1600 px of picture over 1920 px of screen: 1.2 screen px per picture px.
        var point = CaptureGeometry.Target(800, 450, CaptureGeometry.Space.Picture, Screen, out var error)!.Value;
        Assert.Null(error);
        Assert.Equal(960, point.X);
        Assert.Equal(540, point.Y);
    }

    [Fact]
    public void AnAreaOrWindowOffsetsTheMappingToo()
    {
        var area = Screen.Over(300, 200, 800, 450) with { Label = "region 300,200,800,450", PixelWidth = 800, PixelHeight = 450 };
        var point = CaptureGeometry.Target(10, 20, CaptureGeometry.Space.Picture, area, out _)!.Value;
        Assert.Equal(310, point.X);
        Assert.Equal(220, point.Y);
    }

    [Fact]
    public void NormalizedIsZeroToOneThousand()
    {
        var point = CaptureGeometry.Target(500, 500, CaptureGeometry.Space.Normalized, Screen, out _)!.Value;
        Assert.Equal(960, point.X);
        Assert.Equal(540, point.Y);
    }

    [Fact]
    public void ScreenPointsPassThroughUntouched()
    {
        var point = CaptureGeometry.Target(42, 99, CaptureGeometry.Space.Screen, null, out var error)!.Value;
        Assert.Null(error);
        Assert.Equal((42, 99), point);
    }

    [Fact]
    public void APicturePositionWithNoCaptureSaysSo()
    {
        Assert.Null(CaptureGeometry.Target(10, 10, CaptureGeometry.Space.Picture, null, out var error));
        Assert.Contains("Take a screenshot first", error);
        Assert.Contains("coordinates: \"screen\"", error);
    }

    [Fact]
    public void APlaceOffThePictureIsRefused()
    {
        Assert.Null(CaptureGeometry.Target(2000, 100, CaptureGeometry.Space.Picture, Screen, out var error));
        Assert.Contains("off the last screenshot", error);
        Assert.Contains("0–1600", error);

        Assert.Null(CaptureGeometry.Target(1001, 0, CaptureGeometry.Space.Normalized, Screen, out var normalError));
        Assert.Contains("0–1000", normalError);
    }

    [Fact]
    public void TheSpacesAreParsedTheWayModelsWriteThem()
    {
        Assert.Equal(CaptureGeometry.Space.Screen, CaptureGeometry.ParseSpace(null));
        Assert.Equal(CaptureGeometry.Space.Screen, CaptureGeometry.ParseSpace("screen"));
        Assert.Equal(CaptureGeometry.Space.Screen, CaptureGeometry.ParseSpace("Points"));
        Assert.Equal(CaptureGeometry.Space.Picture, CaptureGeometry.ParseSpace("picture"));
        Assert.Equal(CaptureGeometry.Space.Picture, CaptureGeometry.ParseSpace("pixels"));
        Assert.Equal(CaptureGeometry.Space.Picture, CaptureGeometry.ParseSpace("IMAGE"));
        Assert.Equal(CaptureGeometry.Space.Normalized, CaptureGeometry.ParseSpace("normalized"));
        Assert.Equal(CaptureGeometry.Space.Normalized, CaptureGeometry.ParseSpace("0-1000"));
        Assert.Null(CaptureGeometry.ParseSpace("furman"));
    }

    [Fact]
    public void TheMappingLineNamesTheRegionAndHowToClickInIt()
    {
        var mapping = Screen.Mapping;
        Assert.Contains("1600×900 px", mapping);
        Assert.Contains("0–1920", mapping);
        Assert.Contains("coordinates: \"picture\"", mapping);
        Assert.Contains("normalized", mapping);
    }

    [Fact]
    public void ANumberReadsWithoutAFractionWhenItIsWhole()
    {
        Assert.Equal("1.2", CaptureGeometry.Number(1.2, 2));
        Assert.Equal("2", CaptureGeometry.Number(2.0, 2));
        Assert.Equal("1920", CaptureGeometry.Number(1920));
    }
}
