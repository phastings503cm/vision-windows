using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vision.App.Model;
using Vision.App.Views;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>The files behind a card of the work: a GIF that plays, a clip saved elsewhere, a clip on a tool's card read back from what
/// the call said, and the wording of a card. (Vision for macOS 0.26: ClipFile, ImageThumbnails.isAnimated, WorkShotsCard.)</summary>
public sealed class ClipFilesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-clip-files-{Guid.NewGuid():N}");

    public ClipFilesTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cleaned eventually.
        }
    }

    private string Gif(int frames)
    {
        var encoder = new GifBitmapEncoder();
        for (var i = 0; i < frames; i++)
        {
            var pixels = new byte[32 * 24 * 4];
            for (var p = 0; p < pixels.Length; p += 4)
            {
                pixels[p] = (byte)(i * 80);
                pixels[p + 1] = 40;
                pixels[p + 2] = (byte)(200 - i * 60);
                pixels[p + 3] = 255;
            }
            encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(32, 24, 96, 96, PixelFormats.Bgra32, null, pixels, 32 * 4)));
        }
        var path = Path.Combine(_dir, $"moving-{frames}.gif");
        using var stream = File.Create(path);
        encoder.Save(stream);
        return path;
    }

    [Fact]
    public void AGifWithSeveralPicturesPlays() => UiThread.Run(() =>
    {
        var moving = Gif(3);
        Assert.True(ClipFiles.IsAnimatedGif(moving));
        Assert.False(ClipFiles.IsAnimatedGif(Gif(1)));
        Assert.False(ClipFiles.IsAnimatedGif(Path.Combine(_dir, "gone.gif")));
        var read = GifPlayer.Read(moving);
        Assert.NotNull(read);
        Assert.Equal(3, read!.Value.Frames.Count);
        Assert.All(read.Value.Frames, f => Assert.Equal((32, 24), (f.PixelWidth, f.PixelHeight)));
        Assert.All(read.Value.Delays, d => Assert.Equal(TimeSpan.FromMilliseconds(100), d)); // no delay given: a tenth of a second
        Assert.NotNull(GifPlayer.Playing(read.Value.Frames, read.Value.Delays).Source);
        Assert.Null(GifPlayer.Read(Gif(1)));
        return Task.CompletedTask;
    });

    [Fact]
    public void SavingACopiesItWholeAndLeavesWhatWasThereWhenItFails()
    {
        var clip = Path.Combine(_dir, "demo.mp4");
        File.WriteAllBytes(clip, [1, 2, 3, 4]);
        var target = Path.Combine(_dir, "saved.mp4");
        File.WriteAllBytes(target, [9]);
        Assert.True(ClipFiles.Copy(clip, target));
        Assert.Equal([1, 2, 3, 4], File.ReadAllBytes(target));
        Assert.False(ClipFiles.Copy(Path.Combine(_dir, "gone.mp4"), target));
        Assert.Equal([1, 2, 3, 4], File.ReadAllBytes(target));
        Assert.Single(Directory.GetFiles(_dir, "*saved.mp4")); // nothing half-written left beside it
    }

    [Fact]
    public void AToolCardReadBackPlaysTheClipItKept() => UiThread.Run(() =>
    {
        var chat = new SessionVM("c", "Chat", null);
        var kept = Path.Combine(_dir, "takes", "0123456789abcdef-demo.mp4");
        chat.AddFinishedTool("t1", RecordVideo.ToolName, "demo.mp4", "Loaded demo.mp4",
            $"Loaded demo.mp4: 1 s, 320×200. The user can play it in the chat. {RecordVideo.KeptLine(kept)}\nBelow: 4 frames…", true, DateTimeOffset.Now);
        var card = Assert.IsType<ToolEntryVM>(chat.Entries[^1]);
        card.AttachKeptClip();
        var clip = Assert.Single(card.Clips);
        Assert.Equal("demo.mp4", clip.Name);
        Assert.Equal(kept, clip.Path);
        Assert.True(clip.IsClip);
        Assert.Equal("Click to play, right-click to save", clip.ClickHelp);
        Assert.Equal(ClipFiles.Gone, clip.MissingText);
        // A call that kept nothing has nothing to play; neither has any other tool.
        chat.AddFinishedTool("t2", RecordVideo.ToolName, "demo.mp4", "Loaded demo.mp4", "Loaded demo.mp4: 1 s, 320×200.", true, DateTimeOffset.Now);
        var other = Assert.IsType<ToolEntryVM>(chat.Entries[^1]);
        other.AttachKeptClip();
        Assert.Empty(other.Clips);
        // A call with a clip stands on its own, as one with pictures does: it isn't folded away into a line of calls.
        Assert.Equal(TranscriptFolding.Fold.Tool, Vision.App.Views.Chat.ToolRunFolder.FoldOf(card));
        Assert.Equal(TranscriptFolding.Fold.Folds, Vision.App.Views.Chat.ToolRunFolder.FoldOf(other));
        return Task.CompletedTask;
    });

    [Fact]
    public void ACardSaysWhatItHolds()
    {
        var clip = new WorkShots("make it jump", [new ShotPicture("demo.mp4", "clips/x-demo.mp4") { Kind = ShotPicture.ClipKind }]) { Subject = "Godot" };
        var card = new ShotsEntryVM(clip, _ => null);
        Assert.Equal("Video of Godot", card.Title);
        Assert.Equal("Click to play", card.Hint);
        Assert.Equal(Infrastructure.Icons.Video, card.Glyph);
        var mixed = new WorkShots("make it jump", [new ShotPicture("a.png", "images/a/a.png"), clip.Pictures[0]]);
        var both = new ShotsEntryVM(mixed, _ => null);
        Assert.Equal("Screenshot and video of the finished work", both.Title);
        Assert.Equal("Click to enlarge or play", both.Hint);
        Assert.Equal(Infrastructure.Icons.Camera, both.Glyph);
        // Kept with its subject, and read back so.
        var back = WorkShots.FromStored(clip.Goal, clip.Stored, clip.Subject);
        Assert.Equal(clip.Pictures, back!.Pictures);
        Assert.Equal("Godot", back.Subject);
    }
}
