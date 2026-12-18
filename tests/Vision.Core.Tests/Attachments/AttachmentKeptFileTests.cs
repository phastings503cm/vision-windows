using System.Text;

namespace Vision.Core.Tests;

/// <summary>Files sent in a chat are kept as they were, once by content, so a recalled prompt can name each one by its path
/// (Vision for macOS keeps every attachment in its AttachmentStore).</summary>
[Collection(nameof(OcrEngineCollection))]
public sealed class AttachmentKeptFileTests : IDisposable
{
    private readonly TempDirectory _dir = new("vision-kept");

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void ASentFileIsKeptOnceByContent()
    {
        var store = AttachmentStore.ForChat("chat-1", _dir.Path);
        var notes = new MessageAttachment(AttachmentKind.File, "notes.md", Encoding.UTF8.GetBytes("# Notes\n- one\n"));
        var first = AttachmentPrep.Prepare([notes], 262_144, store).Badges.Single();
        var second = AttachmentPrep.Prepare([notes], 262_144, store).Badges.Single();
        Assert.Matches("^files/[0-9a-f]{16}/notes\\.md$", first.Kept);
        Assert.Equal(first.Kept, second.Kept);
        Assert.Single(Directory.GetDirectories(Path.Combine(store.Directory, AttachmentStore.FilesFolder)));
        var path = store.KeptPath(first.Kept!);
        Assert.NotNull(path);
        Assert.Equal(notes.Data, File.ReadAllBytes(path!));
        Assert.Equal(path, store.KeptPathUnchecked(first.Kept!));
        // A picture's badge keeps its picture, not a file.
        var picture = AttachmentPrep.Prepare([new MessageAttachment(AttachmentKind.Image, "shot.png", TestImages.Png(2, 2))], 262_144, store).Badges.Single();
        Assert.Null(picture.Kept);
        Assert.NotNull(picture.Preview);
        Assert.Equal(store.ImagePath(picture.Preview!), store.ImagePathUnchecked(picture.Preview!));
        // Deleting the chat deletes them.
        store.RemoveAll();
        Assert.Null(store.KeptPath(first.Kept!));
    }

    [Fact]
    public void KeptPathStaysInsideTheFilesFolder()
    {
        var store = AttachmentStore.ForChat("chat-2", _dir.Path);
        var kept = store.SaveFile(new MessageAttachment(AttachmentKind.File, "../../escape.txt", [1, 2, 3]));
        Assert.Matches("^files/[0-9a-f]{16}/escape\\.txt$", kept);
        var preview = store.SaveImage(new MessageAttachment(AttachmentKind.Image, "a.png", TestImages.Png(2, 2)));
        File.WriteAllBytes(Path.Combine(_dir.Path, "outside.txt"), [1]);
        Assert.Null(store.KeptPath("../outside.txt"));
        Assert.Null(store.KeptPath(preview));
        Assert.Null(store.KeptPathUnchecked("../../outside.txt"));
        Assert.Null(store.ImagePathUnchecked(kept));
    }

    [Fact]
    public void APasteIsNotKeptAsAFile()
    {
        var store = AttachmentStore.ForChat("chat-3", _dir.Path);
        var badge = AttachmentPrep.Prepare([PastedText.Attachment(string.Join("\n", Enumerable.Range(1, 500).Select(i => $"line {i}")))], 262_144, store)
            .Badges.Single();
        Assert.Null(badge.Kept);
        Assert.False(Directory.Exists(Path.Combine(store.Directory, AttachmentStore.FilesFolder)));
        // Without a store nothing is kept.
        Assert.Null(AttachmentPrep.Prepare([new MessageAttachment(AttachmentKind.File, "a.txt", [65])], 262_144, null).Badges.Single().Kept);
    }
}
