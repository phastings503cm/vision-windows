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
        // The same picture kept with another chat (its hash folder comes from the content) is the same picture.
        Assert.True(AttachedLines.Covers(AttachedPath.Image(Kept),
                                         new KeptAttachment("shot.png", true, 9, @"C:\v\attachments\chat-2\images\0123456789abcdef\shot.png")));
        // A picture not kept with a chat is only ever its own path.
        Assert.False(AttachedLines.Covers(AttachedPath.Image(@"C:\a\shot.png"), new KeptAttachment("shot.png", true, 1, @"C:\b\shot.png")));
        // A file is its own path.
        Assert.True(AttachedLines.Covers(AttachedPath.File(@"C:\n\Plan.md"), new KeptAttachment("plan.md", false, 1, @"c:\n\plan.md")));
    }

    [Fact]
    public void APictureKeptWithAnotherChatComesBackOnceAsThisChatsCopy()
    {
        // Chat A's prompt, recalled with Ctrl+Up and sent in chat B: B keeps its own copy, in a folder of the same hash.
        var inB = @"C:\Users\pat\AppData\Roaming\Vision\attachments\chat-2\images\0123456789abcdef\shot.png";
        var sent = $"Look\n\nAttached image: {Kept}\n\n@C:\\src\\";
        var copy = new KeptAttachment("shot.png", true, 9, inB);
        // Its line names B's copy now (still there when chat A is deleted), once — and again the same the next time.
        var back = AttachedLines.RecallText(sent, [copy]);
        Assert.Equal($"Look\n\nAttached image: {inB}\n\n@C:\\src\\", back);
        Assert.Equal(back, AttachedLines.RecallText(back, [copy]));
        // B's copy gone too: the line stays as it was sent, and nothing is added.
        Assert.Equal(sent, AttachedLines.RecallText(sent, [copy], stillKept: _ => false));
    }

    [Fact]
    public void APictureThatWentWithItsChatIsntWrittenOut()
    {
        var shot = new KeptAttachment("shot.png", true, 10, Kept);
        var log = new KeptAttachment("build log.txt", false, 4, @"C:\logs\build log.txt");
        var asked = new List<string>();
        var back = AttachedLines.RecallText("Fix this", [shot, log], path =>
        {
            asked.Add(path);
            return false;
        });
        // Files aren't looked up (one on a share is read when it is sent); the deleted chat's picture isn't written.
        Assert.Equal("Fix this\n\nAttached file: C:\\logs\\build log.txt", back);
        Assert.Equal([Kept], asked);
        Assert.True(AttachedLines.StillKept(@"\\server\profiles\pat\Vision\attachments\c\images\0123456789abcdef\a.png"));
        Assert.False(AttachedLines.StillKept(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "a.png")));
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
        // A line between two blank lines leaves one (the linked paths below it stay their own block).
        Assert.Equal("Look\n\n@C:\\src\\", AttachedLines.Removing(AttachedPath.Image(@"C:\a.png"), "Look\n\nAttached image: C:\\a.png\n\n@C:\\src\\"));
        Assert.Equal("rest", AttachedLines.Removing(AttachedPath.Image(@"C:\a.png"), "Attached image: C:\\a.png\n\nrest"));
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
            // Each with why: the note says so, rather than "not found" for a file that is there.
            Assert.Equal([new SkippedLine(AttachedPath.Image(gone), AttachedProblem.NotFound),
                          new SkippedLine(AttachedPath.Image(notPicture), AttachedProblem.Unreadable),
                          new SkippedLine(AttachedPath.File(big), AttachedProblem.TooLarge)], loaded.Skipped);
            Assert.Equal($"Picture not found, so its line went as plain text: `{gone}`\n" +
                         $"File too large to attach (over 1 KB), so its line went as plain text: `{big}`\n" +
                         $"Picture couldn't be read, so its line went as plain text: `{notPicture}`",
                         AttachedLines.SkippedNote(loaded.Skipped, 1024));
            Assert.Equal($"Pictures and files not found, so their lines went as plain text: `{gone}`, `{notes}`",
                         AttachedLines.SkippedNote([new(AttachedPath.Image(gone), AttachedProblem.NotFound),
                                                    new(AttachedPath.File(notes), AttachedProblem.NotFound)], 1024));
            Assert.Equal($"Files too large to attach (over 25 MB), so their lines went as plain text: `{big}`, `{notes}`",
                         AttachedLines.SkippedNote([new(AttachedPath.File(big), AttachedProblem.TooLarge),
                                                    new(AttachedPath.File(notes), AttachedProblem.TooLarge)], 25L * 1024 * 1024));

            // The composer's card takes the same look, without reading the file whole.
            Assert.Equal(new AttachedLines.Probed(png.Length, null), AttachedLines.Probe(AttachedPath.Image(picture), 1024));
            Assert.Equal(new AttachedLines.Probed(2048, AttachedProblem.TooLarge), AttachedLines.Probe(AttachedPath.File(big), 1024));
            Assert.Equal(AttachedProblem.Unreadable, AttachedLines.Probe(AttachedPath.Image(notPicture), 1024).Problem);
            Assert.Equal(AttachedProblem.NotFound, AttachedLines.Probe(AttachedPath.File(gone), 1024).Problem);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void WhatTheLinesAddToThePrompt()
    {
        byte[] kept = [0x89, 0x50, 0x4E, 0x47, 1];
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 2];
        byte[] cut = [0x89, 0x50, 0x4E, 0x47, 3];
        byte[] chip = [0x89, 0x50, 0x4E, 0x47, 4];
        byte[] md = "# Plan"u8.ToArray();
        var keptLine = AttachedPath.Image(Kept);
        var loaded = new AttachedLines.Loaded(
        [
            (keptLine, kept),
            (AttachedPath.Image(@"C:\Users\pat\Desktop\photo 1.jpg"), jpeg),
            (AttachedPath.Image(@"C:\shots\cut.png"), cut),
            (AttachedPath.File(@"C:\n\plan.md"), md),
            // The same picture by a second path, and one that is also a chip: each goes once.
            (AttachedPath.Image(@"C:\v\attachments\chat-2\images\0123456789abcdef\shot.png"), kept),
            (AttachedPath.Image(@"C:\Desktop\again.png"), chip),
        ], [new SkippedLine(AttachedPath.File(@"C:\gone.md"), AttachedProblem.NotFound)]);
        var converted = new List<byte[]>();
        byte[]? ToPng(byte[] data)
        {
            converted.Add(data);
            return data == cut ? null : data == jpeg ? [0x89, 0x50, 0x4E, 0x47, 9] : data;
        }
        var chips = new List<MessageAttachment> { new(AttachmentKind.Image, "pasted-image-1.png", chip) };

        var outgoing = AttachedLines.Attach(chips, loaded, ToPng);
        Assert.Equal([("pasted-image-1.png", AttachmentKind.Image), ("shot.png", AttachmentKind.Image), ("photo 1.png", AttachmentKind.Image),
                      ("plan.md", AttachmentKind.File)], outgoing.Attachments.Select(a => (a.Name, a.Kind)));
        // A kept picture goes as it is (kept under the same hash again), never re-encoded; any other goes as PNG.
        Assert.Same(kept, outgoing.Attachments[1].Data);
        Assert.DoesNotContain(kept, converted);
        Assert.Equal([0x89, 0x50, 0x4E, 0x47, 9], outgoing.Attachments[2].Data);
        // A file keeps its path, so the prompt recalled again names it again.
        Assert.Equal(@"C:\n\plan.md", outgoing.Attachments[3].Source);
        Assert.Null(outgoing.Attachments[1].Source);
        // A picture that won't decode is skipped with what Load skipped, so the chat's note names it.
        Assert.Equal([new SkippedLine(AttachedPath.File(@"C:\gone.md"), AttachedProblem.NotFound),
                      new SkippedLine(AttachedPath.Image(@"C:\shots\cut.png"), AttachedProblem.Unreadable)], outgoing.Skipped);
        // No lines: the chips alone.
        Assert.Equal(chips, AttachedLines.Attach(chips, null, ToPng).Attachments);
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
