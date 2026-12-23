using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vision.App.Model;
using Vision.App.Views.Chat;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>Pictures a prompt names by "Attached image:" lines go as pictures again (Vision for macOS
/// ComposerMediaHostTests.testAPictureNamedByPathGoesAsAPictureAgain): a kept PNG as it is, anything else as a PNG, and what
/// isn't there, is too large or isn't a picture listed with the reason, so the chat can say why its line went as text.</summary>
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

        var loaded = ReferencedPictures.Load([LinkedPath.Image(kept), LinkedPath.Image(gone), LinkedPath.Image(notPicture)]);
        var picture = Assert.Single(loaded.Attachments);
        Assert.Equal(AttachmentKind.Image, picture.Kind);
        Assert.Equal("pasted-image-1.png", picture.Name);
        Assert.Equal(png, picture.Data); // as it is, so it is kept at the very same path again
        Assert.Equal([new NamedSkipped(LinkedPath.Image(gone), NamedProblem.NotFound), new NamedSkipped(LinkedPath.Image(notPicture), NamedProblem.Unreadable)],
            loaded.Skipped);
    }

    [Fact]
    public void AJpegGoesAsPng()
    {
        var path = Path.Combine(_dir, "photo.jpg");
        File.WriteAllBytes(path, Jpeg(Picture(20, 10)));
        var picture = Assert.Single(ReferencedPictures.Load([LinkedPath.Image(path)]).Attachments);
        Assert.Equal("photo.png", picture.Name);
        Assert.Equal("png", ReferencedPictures.PictureType(picture.Data));
    }

    [Fact]
    public void AFileTooLargeIsSaidToBeTooLarge()
    {
        var path = Path.Combine(_dir, "huge.png");
        using (var file = File.Create(path))
        {
            file.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
            file.SetLength(26L * 1024 * 1024);
        }
        var loaded = ReferencedPictures.Load([LinkedPath.Image(path)]);
        Assert.Empty(loaded.Attachments);
        Assert.Equal([$"Picture too large to attach (over 25 MB), so its line went as plain text: `{path}`"], NamedAttachments.SkippedNotes(loaded.Skipped));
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

    /// <summary>A kept document a line names goes as the file it was; a text file next to it stays a line.</summary>
    [Fact]
    public void AKeptDocumentGoesAsAFileAgain()
    {
        var kept = Path.Combine(_dir, "files", "0123456789abcdef", "report.pdf");
        Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
        File.WriteAllBytes(kept, "%PDF-1.7 not much of one"u8.ToArray());
        var notes = Path.Combine(_dir, "files", "fedcba9876543210", "notes.md");
        var named = NamedAttachments.In($"Again\n\n{PromptPaths.Mention(kept)}\n{PromptPaths.Mention(notes)}");
        var loaded = ReferencedPictures.Load(named);
        var document = Assert.Single(loaded.Attachments);
        Assert.Equal((AttachmentKind.File, "report.pdf"), (document.Kind, document.Name));
        Assert.Empty(loaded.Skipped);
        // Also waiting in the box as a chip, it goes once.
        Assert.Single(ReferencedPictures.Merge([document], ReferencedPictures.Load(named).Attachments));
    }

    /// <summary>The composer's card says why a named picture can't go, too.</summary>
    [Fact]
    public void ACardSaysWhyItsPictureCantGo() => UiThread.Run(async () =>
    {
        var words = Path.Combine(_dir, "words.png");
        File.WriteAllText(words, "words");
        var huge = Path.Combine(_dir, "huge.png");
        using (var file = File.Create(huge)) file.SetLength(26L * 1024 * 1024);
        var fine = Path.Combine(_dir, "fine.png");
        File.WriteAllBytes(fine, ImageTools.ToPng(Picture(4, 3))!);
        async Task<LinkCard> Loaded(string path)
        {
            var card = new LinkCard(LinkedPath.Image(path), isReferenced: true);
            await card.LoadAsync();
            return card;
        }
        Assert.Equal(NamedProblem.NotFound, (await Loaded(Path.Combine(_dir, "gone.png"))).Problem);
        Assert.Equal(NamedProblem.Unreadable, (await Loaded(words)).Problem);
        Assert.Equal(NamedProblem.TooLarge, (await Loaded(huge)).Problem);
        var shown = await Loaded(fine);
        Assert.Null(shown.Problem);
        Assert.NotNull(shown.Thumbnail);
    });
}
