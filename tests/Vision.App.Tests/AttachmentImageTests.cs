using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vision.App.Model;

namespace Vision.App.Tests;

/// <summary>Attached pictures are made into PNGs every model server takes (the limits Vision for macOS uses).</summary>
public sealed class AttachmentImageTests
{
    private static BitmapSource Noise(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        new Random(7).NextBytes(pixels); // noise: PNG can't squeeze it, so the byte limit bites
        for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static (int Width, int Height) Size(byte[] png)
    {
        var frame = BitmapDecoder.Create(new MemoryStream(png), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        return (frame.PixelWidth, frame.PixelHeight);
    }

    [Fact]
    public void AWidePictureIsScaledToTwoThousandPixels()
    {
        var png = ImageTools.ToAttachmentPng(Noise(3000, 1000), maxBytes: int.MaxValue)!;
        Assert.Equal((2048, 683), Size(png));
    }

    [Fact]
    public void AHeavyPictureIsScaledUntilItFitsTheByteLimit()
    {
        var png = ImageTools.ToAttachmentPng(Noise(1600, 1600), maxBytes: 2_000_000)!;
        Assert.True(png.Length <= 2_000_000, $"{png.Length} bytes");
        Assert.True(Size(png).Width < 1600);
    }

    [Fact]
    public void ASmallPictureKeepsItsSize() => Assert.Equal((300, 200), Size(ImageTools.ToAttachmentPng(Noise(300, 200))!));

    // MARK: Thumbnails and Copy Image

    [Fact]
    public void AThumbnailIsDecodedSmallAndFrozen()
    {
        var png = ImageTools.ToPng(Noise(1200, 600))!;
        var thumbnail = ImageThumbnails.Decode(png, 300)!;
        Assert.True(thumbnail.IsFrozen);
        Assert.Equal((300, 150), (thumbnail.PixelWidth, thumbnail.PixelHeight));
    }

    [Fact]
    public async Task ASmallPicturesThumbnailIsNotEnlargedAndJunkHasNone()
    {
        var thumbnail = (await ImageThumbnails.DecodeAsync(ImageTools.ToPng(Noise(40, 20))!, ImageThumbnails.ChipEdge))!;
        Assert.Equal((40, 20), (thumbnail.PixelWidth, thumbnail.PixelHeight));
        Assert.Null(ImageThumbnails.Decode([1, 2, 3], 100));
    }

    [Fact]
    public async Task ASavedPicturesThumbnailIsReadFromDisk()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vision-thumb-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(path, ImageTools.ToPng(Noise(800, 800))!);
        try
        {
            var first = (await ImageThumbnails.LoadAsync(path, 200))!;
            Assert.Equal(200, first.PixelWidth);
            // Scrolling back to it doesn't decode it again.
            Assert.Same(first, await ImageThumbnails.LoadAsync(path, 200));
            Assert.Null(await ImageThumbnails.LoadAsync(path + ".missing", 200));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void CopyImageOffersTheBitmapAPngAndTheFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vision-copy-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(path, ImageTools.ToPng(Noise(10, 10))!);
        try
        {
            var data = Infrastructure.ImageClipboard.Data(Noise(10, 10), path);
            Assert.True(data.ContainsImage());
            Assert.True(data.GetDataPresent("PNG", autoConvert: false));
            Assert.Equal([path], data.GetFileDropList().Cast<string>());
            // A picture with no file behind it (a tool's screenshot) is just the picture.
            Assert.False(Infrastructure.ImageClipboard.Data(Noise(10, 10)).ContainsFileDropList());
        }
        finally
        {
            File.Delete(path);
        }
    }
}
