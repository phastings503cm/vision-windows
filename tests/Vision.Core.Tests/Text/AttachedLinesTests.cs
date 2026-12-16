namespace Vision.Core.Tests;

/// <summary>Vision for macOS 0.22: a recalled prompt writes the pictures and files it carried as "Attached image:" /
/// "Attached file:" lines, which the composer shows as cards and sends as attachments again.</summary>
public sealed class AttachedLinesTests
{
    private const string Kept = @"C:\Users\pat\AppData\Roaming\Vision\attachments\chat-1\images\0123456789abcdef\shot.png";

    [Fact]
    public void APictureAndAFileAreLines()
    {
        Assert.Equal("Attached image: " + Kept, AttachedPath.Image(Kept).Line);
        Assert.Equal(AttachedPath.Image(@"C:\My Shots\a b.png"), AttachedLines.Parse(@"Attached image: C:\My Shots\a b.png "));
        Assert.Equal(AttachedPath.File(@"\\server\share\plan.pdf"), AttachedLines.Parse(@"Attached file: \\server\share\plan.pdf"));
        Assert.Null(AttachedLines.Parse(@"Attached image: shots\a.png"));
        Assert.Null(AttachedLines.Parse(@"attached image: C:\a.png"));
        Assert.Null(AttachedLines.Parse(@"Attached folder: C:\code\"));
        // A path is the same file in any case.
        Assert.Equal(AttachedPath.Image(@"C:\A.PNG"), AttachedPath.Image(@"c:\a.png"));
        Assert.NotEqual(AttachedPath.Image(@"C:\a.png"), AttachedPath.File(@"C:\a.png"));
        Assert.Equal("shot.png", AttachedPath.Image(Kept).Name);
    }

    [Fact]
    public void ThePicturesAndFilesATextNames()
    {
        var text = "Attached image: C:\\a\\one.png\nlook at both\r\nAttached file: C:\\n\\plan.md\nAttached image: c:\\A\\ONE.png\n" +
                   "Attached image: C:\\b\\two words.png";
        Assert.Equal([AttachedPath.Image(@"C:\a\one.png"), AttachedPath.File(@"C:\n\plan.md"), AttachedPath.Image(@"C:\b\two words.png")],
                     AttachedLines.Referenced(text));
        Assert.Empty(AttachedLines.Referenced("nothing here"));
        Assert.False(AttachedLines.MayName("plain words"));
    }

    [Fact]
    public void ARecalledPromptWritesOutWhatItCarried()
    {
        var shot = new KeptAttachment("shot.png", true, 10, Kept);
        var log = new KeptAttachment("build log.txt", false, 4, @"C:\logs\build log.txt");
        var lost = new KeptAttachment("gone.png", true, 3, null);
        var back = AttachedLines.RecallText("Fix this", [shot, log, lost]);
        Assert.Equal($"Fix this\n\nAttached image: {Kept}\nAttached file: C:\\logs\\build log.txt", back);
        // A prompt that was sent with its lines comes back the same.
        Assert.Equal(back, AttachedLines.RecallText(back, [shot, log]));
        // Nothing kept: the words as they were.
        Assert.Equal("Just words ", AttachedLines.RecallText("Just words ", [lost]));
        Assert.Equal("Just words", AttachedLines.RecallText("Just words", null));
        // Only pictures and files: just the lines.
        Assert.Equal("Attached file: C:\\logs\\build log.txt", AttachedLines.RecallText("", [log]));
        // A new line goes straight under the lines already there.
        Assert.Equal($"x\n\nAttached file: C:\\logs\\build log.txt\nAttached image: {Kept}",
                     AttachedLines.RecallText("x\n\nAttached file: C:\\logs\\build log.txt", [shot]));
    }

    [Fact]
    public void LinkedPathsStayTheLastBlock()
    {
        var sent = PromptPaths.Compose("Compare", [@"C:\src\app\"]);
        var back = AttachedLines.RecallText(sent, [new KeptAttachment("shot.png", true, 1, Kept)]);
        Assert.Equal($"Compare\n\nAttached image: {Kept}\n\n@C:\\src\\app\\", back);
        var parts = PromptPaths.Split(back);
        Assert.Equal([@"C:\src\app\"], parts.Linked.Select(l => l.Path));
        Assert.Equal($"Compare\n\nAttached image: {Kept}", parts.Typed);
    }

    [Fact]
    public void APictureTypedByPathComesBackOnce()
    {
        // "Attached image: C:\Users\pat\Desktop\shot 1.jpg" typed into a prompt went as a picture, re-encoded and kept.
        var typed = "Look\n\nAttached image: C:\\Users\\pat\\Desktop\\shot 1.jpg";
        var copy = new KeptAttachment("shot 1.png", true, 9, @"C:\v\attachments\c\images\fedcba9876543210\shot 1.png");
        Assert.True(AttachedLines.Covers(AttachedPath.Image(@"C:\Users\pat\Desktop\shot 1.jpg"), copy));
        Assert.Equal(typed, AttachedLines.RecallText(typed, [copy]));
        // The same name, kept as it was.
        Assert.True(AttachedLines.Covers(AttachedPath.Image(@"D:\p\shot 1.png"), copy));
        // A different picture that only shares the name with a kept picture's line stays its own.
        var other = new KeptAttachment("shot.png", true, 9, @"C:\v\attachments\c\images\1111111111111111\shot.png");
        Assert.False(AttachedLines.Covers(AttachedPath.Image(Kept), other));
        Assert.Equal($"x\n\nAttached image: {Kept}\nAttached image: {other.Path}",
                     AttachedLines.RecallText($"x\n\nAttached image: {Kept}", [other]));
        // A picture not kept with a chat is only ever its own path.
        Assert.False(AttachedLines.Covers(AttachedPath.Image(@"C:\a\shot.png"), new KeptAttachment("shot.png", true, 1, @"C:\b\shot.png")));
        // A file is its own path.
        Assert.True(AttachedLines.Covers(AttachedPath.File(@"C:\n\Plan.md"), new KeptAttachment("plan.md", false, 1, @"c:\n\plan.md")));
    }

    [Fact]
    public void KeptPicturesAreKnownByWhereTheyAre()
    {
        Assert.True(AttachedLines.IsKeptPicture(Kept));
        Assert.True(AttachedLines.IsKeptPicture("/Users/pat/Library/Vision/attachments/c/images/0123456789abcdef/a.png"));
        Assert.False(AttachedLines.IsKeptPicture(@"C:\Users\pat\Desktop\a.png"));
        Assert.False(AttachedLines.IsKeptPicture(@"C:\x\images\0123456789abcdeg\a.png"));
    }

    [Fact]
    public void TakingALineOutOfThePrompt()
    {
        var text = "Look\n\nAttached image: C:\\a.png\nAttached file: C:\\b c.md";
        Assert.Equal("Look\n\nAttached image: C:\\a.png", AttachedLines.Removing(AttachedPath.File(@"C:\b c.md"), text));
        Assert.Equal("Look\n\nAttached file: C:\\b c.md", AttachedLines.Removing(AttachedPath.Image(@"C:\a.png"), text));
        // The last line goes with the blank line above it.
        Assert.Equal("Look", AttachedLines.Removing(AttachedPath.Image(@"C:\a.png"), "Look\n\nAttached image: C:\\a.png"));
        // In the middle, the rest stays as it was.
        Assert.Equal("one\r\ntwo", AttachedLines.Removing(AttachedPath.Image(@"C:\a.png"), "one\r\nAttached image: C:\\a.png\r\ntwo"));
        Assert.Equal("rest", AttachedLines.Removing(AttachedPath.Image(@"C:\a.png"), "Attached image: C:\\a.png\nrest"));
        // A line it doesn't name: nothing changes.
        Assert.Equal(text, AttachedLines.Removing(AttachedPath.Image(@"C:\z.png"), text));
    }

    [Fact]
    public void TheBubbleLeavesTheTrailingLinesToTheCards()
    {
        Assert.Equal("Look", AttachedLines.WithoutTrailingLines($"Look\n\nAttached image: {Kept}\nAttached file: C:\\b.md\n"));
        Assert.Equal("Attached image: C:\\a.png\nbetween", AttachedLines.WithoutTrailingLines("Attached image: C:\\a.png\nbetween"));
        Assert.Equal("", AttachedLines.WithoutTrailingLines("Attached image: C:\\a.png"));
        Assert.Equal("plain", AttachedLines.WithoutTrailingLines("plain"));
    }

    [Fact]
    public void WhatASentMessageKept()
    {
        AttachmentBadge[] badges =
        [
            new AttachmentBadge("shot.png", "Image", image: true) { Preview = "images/0123456789abcdef/shot.png" },
            new AttachmentBadge("old.png", "Image", image: true),
            new AttachmentBadge("plan.pdf", "PDF") { Path = @"C:\n\plan.pdf" },
            new AttachmentBadge("pasted-text-1.txt", "Pasted text · 500 lines"),
        ];
        var kept = AttachedLines.Kept(badges, preview => @"C:\store\" + preview.Replace('/', '\\'), [10, 20, 30, 40]);
        Assert.Equal([new KeptAttachment("shot.png", true, 10, @"C:\store\images\0123456789abcdef\shot.png"),
                      new KeptAttachment("plan.pdf", false, 30, @"C:\n\plan.pdf")], kept);
        // A picture whose copy is gone isn't written out.
        Assert.Single(AttachedLines.Kept(badges, _ => null));
    }

    [Fact]
    public void AFileAttachedFromDiskKeepsItsPathOnTheBadge()
    {
        var file = new MessageAttachment(AttachmentKind.File, "plan.pdf", [1]) { Source = @"C:\n\plan.pdf" };
        Assert.Equal(@"C:\n\plan.pdf", AttachmentBadge.Of(file).Path);
        Assert.Null(AttachmentBadge.Of(new MessageAttachment(AttachmentKind.Image, "a.png", [1]) { Source = @"C:\a.png" }).Path);
    }

    [Fact]
    public void SendingAgainReadsWhatTheLinesName()
    {
        var folder = Path.Combine(Path.GetTempPath(), "vision-attached-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0];
            var picture = Path.Combine(folder, "shot.png");
            File.WriteAllBytes(picture, png);
            var notPicture = Path.Combine(folder, "notes.png");
            File.WriteAllText(notPicture, "words, not a picture");
            var notes = Path.Combine(folder, "notes.md");
            File.WriteAllText(notes, "# Plan");
            var big = Path.Combine(folder, "big.log");
            File.WriteAllBytes(big, new byte[2048]);
            var gone = Path.Combine(folder, "gone.png");

            var loaded = AttachedLines.Load([AttachedPath.Image(picture), AttachedPath.Image(gone), AttachedPath.Image(notPicture),
                                             AttachedPath.File(notes), AttachedPath.File(big), AttachedPath.Image(picture)], maxBytes: 1024);
            Assert.Equal([AttachedPath.Image(picture), AttachedPath.File(notes)], loaded.Found.Select(f => f.Link));
            Assert.Equal(png, loaded.Found[0].Data);
            Assert.Equal([AttachedPath.Image(gone), AttachedPath.Image(notPicture), AttachedPath.File(big)], loaded.Missing);
            Assert.Equal($"Pictures and files not found, so their lines went as plain text: `{gone}`, `{notPicture}`, `{big}`",
                         AttachedLines.MissingNote(loaded.Missing));
            Assert.Equal($"Picture not found, so its line went as plain text: `{gone}`", AttachedLines.MissingNote([AttachedPath.Image(gone)]));
            Assert.Equal($"Files not found, so their lines went as plain text: `{big}`, `{notes}`",
                         AttachedLines.MissingNote([AttachedPath.File(big), AttachedPath.File(notes)]));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void AFileCardSaysItsType()
    {
        Assert.Equal("PDF", AttachmentFormat.TypeLabel("report.pdf"));
        Assert.Equal("DMG", AttachmentFormat.TypeLabel(@"C:\Downloads\Vision 0.22.dmg"));
        Assert.Equal("FILE", AttachmentFormat.TypeLabel("Makefile"));
        Assert.Equal("FILE", AttachmentFormat.TypeLabel(".gitignore"));
        Assert.Equal("FILE", AttachmentFormat.TypeLabel("notes.markdown"));
        Assert.Equal("FILE", AttachmentFormat.TypeLabel(@"C:\a.b\readme"));
    }

    [Fact]
    public void PicturesAreKnownByTheirHeader()
    {
        Assert.True(AttachedLines.IsPicture([0xFF, 0xD8, 0xFF, 0xE0]));
        Assert.True(AttachedLines.IsPicture("GIF89a"u8));
        Assert.True(AttachedLines.IsPicture("RIFF\0\0\0\0WEBP"u8));
        Assert.False(AttachedLines.IsPicture("RIFF\0\0\0\0WAVE"u8));
        Assert.False(AttachedLines.IsPicture("hello"u8));
        Assert.False(AttachedLines.IsPicture([]));
    }

    [Fact]
    public void APromptRecordKeepsWhatItCarried()
    {
        var record = new PromptRecord
        {
            ChatId = "c", Text = "Fix the header",
            AttachmentFiles = [new KeptAttachment("shot.png", true, 9, Kept), new KeptAttachment("a.md", false, 4, null)],
        };
        var json = PromptTimelineStore.Encode("c", [record]);
        Assert.Contains("\"attachmentFiles\":[{\"bytes\":9,\"kind\":\"image\",\"name\":\"shot.png\",\"path\":", json);
        var back = Assert.Single(PromptTimelineStore.Decode(json)!);
        Assert.Equal(record.AttachmentFiles, back.AttachmentFiles);
        // A record without any reads as before.
        Assert.Null(Assert.Single(PromptTimelineStore.Decode(PromptTimelineStore.Encode("c", [new PromptRecord { Text = "x" }]))!).AttachmentFiles);
    }
}
