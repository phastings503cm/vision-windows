using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>Pictures a prompt names by "Attached image:" lines go as pictures again (Vision for macOS
/// ComposerMediaHostTests.testAPictureNamedByPathGoesAsAPictureAgain): a kept PNG as it is, anything else as a PNG, and what
/// isn't there — or isn't a picture — listed so the chat can say its line went as text.</summary>
public sealed class ReferencedPicturesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-pictures-{Guid.NewGuid():N}");

    public ReferencedPicturesTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static BitmapSource Picture(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        new Random(3).NextBytes(pixels);
        for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static byte[] Jpeg(BitmapSource source)
    {
        var encoder = new JpegBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    [Fact]
    public void APictureNamedByPathGoesAsAPictureAgain()
    {
        var kept = Path.Combine(_dir, "images", "0123456789abcdef", "pasted-image-1.png");
        Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
        var png = ImageTools.ToPng(Picture(4, 3))!;
        File.WriteAllBytes(kept, png);
        var notPicture = Path.Combine(_dir, "notes.txt");
        File.WriteAllText(notPicture, "words");
        var gone = Path.Combine(_dir, "gone.png");

        var loaded = ReferencedPictures.Load([kept, gone, notPicture]);
        var picture = Assert.Single(loaded.Attachments);
        Assert.Equal(AttachmentKind.Image, picture.Kind);
        Assert.Equal("pasted-image-1.png", picture.Name);
        Assert.Equal(png, picture.Data); // as it is, so it is kept at the very same path again
        Assert.Equal([gone, notPicture], loaded.Missing);
    }

    [Fact]
    public void AJpegGoesAsPng()
    {
        var path = Path.Combine(_dir, "photo.jpg");
        File.WriteAllBytes(path, Jpeg(Picture(20, 10)));
        var picture = Assert.Single(ReferencedPictures.Load([path]).Attachments);
        Assert.Equal("photo.png", picture.Name);
        Assert.Equal("png", ReferencedPictures.PictureType(picture.Data));
    }

    [Fact]
    public void AFileTooLargeIsMissing()
    {
        var path = Path.Combine(_dir, "huge.png");
        using (var file = File.Create(path))
        {
            file.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
            file.SetLength(26L * 1024 * 1024);
        }
        var loaded = ReferencedPictures.Load([path]);
        Assert.Empty(loaded.Attachments);
        Assert.Equal([path], loaded.Missing);
    }

    [Fact]
    public void APictureNamedTwiceGoesOnce()
    {
        var shot = new MessageAttachment(AttachmentKind.Image, "shot.png", [1, 2, 3]);
        var same = new MessageAttachment(AttachmentKind.Image, "copy of shot.png", [1, 2, 3]);
        var other = new MessageAttachment(AttachmentKind.Image, "other.png", [4, 5]);
        var file = new MessageAttachment(AttachmentKind.File, "notes.md", [9]);
        var merged = ReferencedPictures.Merge([file, shot], [same, other, other]);
        Assert.Equal(["notes.md", "shot.png", "other.png"], merged.Select(a => a.Name));
    }

    [Fact]
    public void ThePictureTypeComesFromTheFirstBytes()
    {
        Assert.Equal("png", ReferencedPictures.PictureType([0x89, 0x50, 0x4E, 0x47, 0x0D]));
        Assert.Equal("jpeg", ReferencedPictures.PictureType([0xFF, 0xD8, 0xFF, 0xE0]));
        Assert.Equal("gif", ReferencedPictures.PictureType("GIF89a"u8));
        Assert.Equal("bmp", ReferencedPictures.PictureType("BM\0\0"u8));
        Assert.Equal("tiff", ReferencedPictures.PictureType([0x49, 0x49, 0x2A, 0x00]));
        Assert.Equal("webp", ReferencedPictures.PictureType("RIFF\0\0\0\0WEBPVP8 "u8));
        Assert.Null(ReferencedPictures.PictureType("RIFF\0\0\0\0WAVEfmt "u8));
        Assert.Null(ReferencedPictures.PictureType("words"u8));
    }

    [Fact]
    public void TheChatSaysWhichLinesWentAsText()
    {
        Assert.Null(ReferencedPictures.MissingNote([]));
        Assert.Equal(@"Picture not found, so its line went as plain text: `C:\a.png`", ReferencedPictures.MissingNote([@"C:\a.png"]));
        Assert.Equal(@"Pictures not found, so their lines went as plain text: `C:\a.png`, `D:\b.png`",
            ReferencedPictures.MissingNote([@"C:\a.png", @"D:\b.png"]));
    }
}
