namespace Vision.Core.Tests;

/// <summary>The lines a prompt carries for what it links and the pictures it names (Vision for macOS ComposerLinksTests): one
/// block at the end, never a path twice, pictures as "Attached image:" lines, a recalled prompt writing out what it carried,
/// a draft kept with its chips, and a card's × taking its line out.</summary>
public sealed class PromptPathsComposerTests
{
    private const string Kept = @"C:\Users\pat\AppData\Roaming\Vision\attachments\c1\images\0123456789abcdef\shot.png";

    private static AttachmentBadge Picture(string name, string? preview = null) =>
        new(name, "Image", image: true) { Preview = preview };

    // MARK: One block at the end, each path once

    [Fact]
    public void FilesAndFoldersMakeOneBlockAtTheEnd()
    {
        var withFiles = PromptPaths.Compose("Compare these", [@"C:\a\one.cs", @"C:\b\two.cs"]);
        Assert.Equal("Compare these\n\n@C:\\a\\one.cs\n@C:\\b\\two.cs", withFiles);
        var sent = PromptPaths.Compose(withFiles, [@"C:\code\api\"]);
        Assert.Equal(withFiles + "\n@C:\\code\\api\\", sent);
        // A link the text already names isn't written twice.
        Assert.Equal(sent, PromptPaths.Compose(sent, [@"C:\a\one.cs"]));
        // Only links: the lines are the message.
        Assert.Equal(@"@C:\a", PromptPaths.Compose("  \n", [@"C:\a"]));
    }

    [Fact]
    public void ComposeSkipsAPathTheTextAlreadyLinks()
    {
        const string text = "Look\n\n@C:\\a.txt";
        Assert.Equal(text, PromptPaths.Compose(text, [@"C:\a.txt"]));
        Assert.Equal(text, PromptPaths.Compose(text, [@"c:\A.TXT"]));
        // Anywhere in the text, not only in its last block.
        Assert.Equal("@C:\\a.txt\nis the one", PromptPaths.Compose("@C:\\a.txt\nis the one", [@"C:\a.txt"]));
    }

    [Fact]
    public void ComposeAddsUnderAnExistingBlock()
    {
        Assert.Equal("x\n\n@C:\\a.txt\n@C:\\b\\", PromptPaths.Compose("x\n\n@C:\\a.txt", [@"C:\b\"]));
    }

    [Fact]
    public void ARecalledPromptSentAgainIsOneBlock()
    {
        var first = PromptPaths.Compose("x", [@"C:\a.txt"]);
        var again = PromptPaths.Compose(first, [@"C:\a.txt", @"C:\b.txt"]);
        Assert.Equal([@"C:\a.txt", @"C:\b.txt"], PromptPaths.Split(again).Linked.Select(l => l.Path));
        Assert.Equal("x", PromptPaths.Split(again).Typed);
    }

    [Fact]
    public void ASentMessageComesApartIntoWordsAndChipsAndBack()
    {
        const string draft = "Merge the two\n\nkeep the tests";
        var sent = PromptPaths.Compose(PromptPaths.Compose(draft, [@"C:\a\one.cs"]), [@"C:\code\api\", @"C:\code\web\"]);
        var parts = PromptPaths.Split(sent);
        Assert.Equal(draft, parts.Typed);
        Assert.Equal([@"C:\a\one.cs", @"C:\code\api\", @"C:\code\web\"], parts.Linked.Select(l => l.Path));
        Assert.Equal(sent, PromptPaths.ComposeLinks(parts.Typed, parts.Linked));
        // Sending it again changes nothing.
        Assert.Equal(sent, PromptPaths.ComposeLinks(sent, parts.Linked));
    }

    [Fact]
    public void WindowsLineEndingsComeBackAsTheyWere()
    {
        const string draft = "line one\r\nline two";
        Assert.Equal(draft, PromptPaths.Split(PromptPaths.Compose(draft, [@"C:\a"])).Typed);
        const string pasted = "line one\r\nline two\r\n\r\n@C:\\a\r\nAttached image: C:\\b.png";
        var parts = PromptPaths.Split(pasted);
        Assert.Equal(draft, parts.Typed);
        Assert.Equal([new LinkedPath(@"C:\a"), LinkedPath.Image(@"C:\b.png")], parts.Linked);
    }

    // MARK: Pictures as lines

    [Fact]
    public void APictureIsALineToo()
    {
        Assert.Equal(@"Attached image: C:\kept\shot.png", PromptPaths.Line(LinkedPath.Image(@"C:\kept\shot.png")));
        Assert.Equal(LinkedPath.Image(@"D:\My Shots\a b.png"), PromptPaths.ParseLine(@"Attached image: D:\My Shots\a b.png "));
        Assert.Null(PromptPaths.ParseLine(@"Attached image: shots\a.png")); // only absolute paths
        Assert.Null(PromptPaths.ParseLine(@"attached image: C:\a.png")); // the prefix as written
        Assert.Null(PromptPaths.ParseLine(@"Look at C:\code\api"));
        // A picture line and a link to the same file are different links.
        Assert.NotEqual(LinkedPath.Image(@"C:\a.png"), new LinkedPath(@"C:\a.png"));
        Assert.True(LinkedPath.Image(@"C:\a.png").IsImage);
        Assert.False(LinkedPath.Image(@"C:\a.png").IsFolder);
        Assert.Equal("a.png", LinkedPath.Image(@"C:\a.png").Name);
        Assert.StartsWith("C:\\a.png\nPicture named by its path", LinkedPath.Image(@"C:\a.png").Tooltip, StringComparison.Ordinal);
    }

    [Fact]
    public void MacLinkLinesReadAsChips()
    {
        var parts = PromptPaths.Split("Fix\n\nAttached file: /Users/pat/a.md\nAttached folder: /code/api");
        Assert.Equal("Fix", parts.Typed);
        Assert.Equal(2, parts.Linked.Count);
        Assert.Equal("/Users/pat/a.md", parts.Linked[0].Path);
        Assert.False(parts.Linked[0].IsFolder);
        Assert.True(parts.Linked[1].IsFolder);
        Assert.Equal("/code/api/", parts.Linked[1].Path);
        Assert.Equal(LinkedPath.Image("/kept/0123456789abcdef-shot.png"), PromptPaths.ParseLine("Attached image: /kept/0123456789abcdef-shot.png"));
    }

    [Fact]
    public void PicturesFilesAndFoldersRoundTrip()
    {
        LinkedPath[] links =
        [
            LinkedPath.Image(@"C:\Users\pat\AppData\Roaming\Vision\attachments\c1\images\0123456789abcdef\pasted-image-1.png"),
            LinkedPath.Image(@"D:\My Shots\before & after.jpg"),
            new(@"C:\notes\plan v2.md"),
            new(@"C:\code\my api\"),
        ];
        const string draft = "Why does the second one look off?\n\nCompare with the plan";
        var sent = PromptPaths.ComposeLinks(draft, links);
        Assert.Equal(draft + "\n\n" + string.Join("\n", links.Select(PromptPaths.Line)), sent);
        var parts = PromptPaths.Split(sent);
        Assert.Equal(draft, parts.Typed);
        Assert.Equal(links, parts.Linked);
        Assert.Equal(sent, PromptPaths.ComposeLinks(parts.Typed, parts.Linked));
        // Sending it again with the same pictures doesn't write them twice.
        Assert.Equal(sent, PromptPaths.ComposeLinks(sent, links));
        // A kept draft whose chips are still in the box loses their lines; after a relaunch it keeps them.
        Assert.Equal(draft, PromptPaths.Restore(sent, links));
        Assert.Equal(sent, PromptPaths.Restore(sent, []));
        Assert.Equal(PromptPaths.ComposeLinks(draft, links.Skip(1)), PromptPaths.Restore(sent, [links[0]]));
    }

    [Fact]
    public void ThePicturesAndFilesATextNames()
    {
        const string text = "Attached image: C:\\a\\one.png\n" +
                            "look at both\n" +
                            "@C:\\code\\api\\\n" +
                            "@C:\\n\\plan.md\n" +
                            "Attached image: C:\\a\\one.png\n" +
                            "Attached image: C:\\b\\two words.png\n" +
                            "Attached folder: /code/web";
        Assert.Equal([LinkedPath.Image(@"C:\a\one.png"), new LinkedPath(@"C:\n\plan.md"), LinkedPath.Image(@"C:\b\two words.png")],
            PromptPaths.Referenced(text));
        Assert.Empty(PromptPaths.Referenced("nothing here"));
        Assert.False(PromptPaths.MayName("plain words"));
        Assert.True(PromptPaths.MayName("Attached image: C:\\a.png"));
        // A mention in a sentence names nothing.
        Assert.Empty(PromptPaths.Referenced(@"Fix @C:\src\a.cs please"));
    }

    [Fact]
    public void TakingALineOutOfThePrompt()
    {
        const string text = "Look\n\nAttached image: C:\\a.png\n@\"C:\\b c.md\"";
        Assert.Equal("Look\n\nAttached image: C:\\a.png", PromptPaths.Removing(new LinkedPath(@"C:\b c.md"), text));
        Assert.Equal("Look\n\n@\"C:\\b c.md\"", PromptPaths.Removing(LinkedPath.Image(@"C:\a.png"), text));
        // The last line goes with the blank line above it.
        Assert.Equal("Look", PromptPaths.Removing(LinkedPath.Image(@"C:\a.png"), "Look\n\nAttached image: C:\\a.png"));
        // In the middle, the rest stays as it was.
        Assert.Equal("one\r\ntwo", PromptPaths.Removing(LinkedPath.Image(@"C:\a.png"), "one\r\nAttached image: C:\\a.png\r\ntwo"));
        Assert.Equal("rest", PromptPaths.Removing(LinkedPath.Image(@"C:\a.png"), "Attached image: C:\\a.png\nrest"));
        // A line it doesn't name: nothing changes.
        Assert.Equal(text, PromptPaths.Removing(LinkedPath.Image(@"C:\z.png"), text));
        // A picture line isn't a link to the same file, nor the other way round.
        Assert.Equal(text, PromptPaths.Removing(new LinkedPath(@"C:\a.png"), text));
        // One of several mentions on a line goes alone.
        Assert.Equal("x\n\n@C:\\a.md @C:\\c.md", PromptPaths.Removing(new LinkedPath(@"C:\b.md"), "x\n\n@C:\\a.md @C:\\b.md @C:\\c.md"));
    }

    [Fact]
    public void MentionsAndImageLinesAreMappedForWsl()
    {
        static string Map(string path) => "/mnt/" + char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/');
        var mapped = PromptPaths.MapMentions("Look\n\n@C:\\src\\a.cs\nAttached image: C:\\Shots\\my shot.png\r\nAttached image: /kept/x.png", Map);
        Assert.Equal("Look\n\n@/mnt/c/src/a.cs\nAttached image: /mnt/c/Shots/my shot.png\r\nAttached image: /kept/x.png", mapped);
    }

    // MARK: A draft kept with its chips

    [Fact]
    public void ADraftKeptOnDiskSpellsOutItsChips()
    {
        LinkedPath[] chips = [new(@"C:\code\api\"), new(@"C:\n\plan.md")];
        var kept = PromptPaths.DraftForDisk("Half a thought", chips);
        Assert.Equal("Half a thought\n\n@C:\\code\\api\\\n@C:\\n\\plan.md", kept);
        // Back in the same box, chips and all: the lines come off.
        Assert.Equal("Half a thought", PromptPaths.Restore(kept, chips));
        // After a relaunch the chips are gone: the paths stay in the text.
        Assert.Equal(kept, PromptPaths.Restore(kept, []));
        // Only the lines the chips stand for come off.
        Assert.Equal("Half a thought\n\n@C:\\n\\plan.md", PromptPaths.Restore(kept, [new LinkedPath(@"C:\code\api\")]));
        // Nothing but chips was in the box.
        Assert.Equal("", PromptPaths.Restore(PromptPaths.ComposeLinks("", chips), chips));
    }

    [Fact]
    public void ADraftWithoutChipsIsKeptAsTyped()
    {
        Assert.Equal("line\n", PromptPaths.DraftForDisk("line\n", []));
        Assert.Equal("  spaced  \r\n", PromptPaths.DraftForDisk("  spaced  \r\n", []));
        // With chips the end is trimmed so the lines follow one blank line.
        Assert.Equal("line\n\n@C:\\a", PromptPaths.DraftForDisk("line\n", [new LinkedPath(@"C:\a")]));
    }

    // MARK: A recalled prompt writes out what it carried

    [Fact]
    public void ARecalledPromptWritesOutWhatItCarried()
    {
        var shot = new PromptPaths.KeptAttachment(Picture("shot.png", "images/0123456789abcdef/shot.png"), Kept);
        const string log = @"C:\Users\pat\AppData\Roaming\Vision\attachments\c1\files\fedcba9876543210\build log.txt";
        var file = new PromptPaths.KeptAttachment(new AttachmentBadge("build log.txt", "Text · 4 lines") { Kept = "files/fedcba9876543210/build log.txt" }, log);
        var lost = new PromptPaths.KeptAttachment(Picture("gone.png"), null);
        var back = PromptPaths.RecallText("Fix this", [shot, file, lost]);
        Assert.Equal("Fix this\n\nAttached image: " + Kept + "\n@\"" + log + "\"", back);
        // A prompt that was sent with its lines comes back the same.
        Assert.Equal(back, PromptPaths.RecallText(back, [shot, file]));
        // Nothing kept: the words as they were.
        Assert.Equal("Just words ", PromptPaths.RecallText("Just words ", [lost]));
        // Folder links stay under the words, pictures go right under them.
        Assert.Equal("x\n\n@C:\\code\\\nAttached image: " + Kept, PromptPaths.RecallText("x\n\n@C:\\code\\", [shot]));
        // Every line names a path the composer can show and send.
        Assert.Equal([LinkedPath.Image(Kept), new LinkedPath(log)], PromptPaths.Referenced(back));
    }

    [Fact]
    public void APictureTypedByPathComesBackOnce()
    {
        // "Attached image: C:\Users\pat\Desktop\shot 1.png" typed into a prompt went as a picture, kept as a copy.
        const string typed = "Look\n\nAttached image: C:\\Users\\pat\\Desktop\\shot 1.png";
        const string copyPath = @"C:\Vision\attachments\c1\images\0123456789abcdef\shot 1.png";
        var copy = Picture("shot 1.png", "images/0123456789abcdef/shot 1.png");
        Assert.True(PromptPaths.Covers(LinkedPath.Image(@"C:\Users\pat\Desktop\shot 1.png"), copy, copyPath));
        Assert.Equal(typed, PromptPaths.RecallText(typed, [new PromptPaths.KeptAttachment(copy, copyPath)]));
        // A HEIC named by path went re-encoded as PNG.
        var heic = Picture("IMG_1.png", "images/fedcba9876543210/IMG_1.png");
        Assert.True(PromptPaths.Covers(LinkedPath.Image(@"D:\p\IMG_1.HEIC"), heic, @"C:\Vision\attachments\c1\images\fedcba9876543210\IMG_1.png"));
        // A different picture that only shares the name with a kept copy's line stays its own.
        const string otherPath = @"C:\Vision\attachments\c1\images\1111111111111111\shot.png";
        var other = Picture("shot.png", "images/1111111111111111/shot.png");
        Assert.False(PromptPaths.Covers(LinkedPath.Image(Kept), other, otherPath));
        Assert.Equal("x\n\nAttached image: " + Kept + "\nAttached image: " + otherPath,
            PromptPaths.RecallText("x\n\nAttached image: " + Kept, [new PromptPaths.KeptAttachment(other, otherPath)]));
        // The same picture kept by another chat (a line recalled from it, sent here) is the same picture.
        Assert.True(PromptPaths.Covers(LinkedPath.Image(Kept), Picture("shot.png"), @"C:\Vision\attachments\c2\images\0123456789abcdef\shot.png"));
        // A picture not kept by a store is only ever its own path.
        Assert.False(PromptPaths.Covers(LinkedPath.Image(@"C:\a\shot.png"), Picture("shot.png"), @"C:\b\shot.png"));
        Assert.Equal("0123456789abcdef", PromptPaths.KeptPictureHash(Kept));
        Assert.Null(PromptPaths.KeptPictureHash(@"C:\b\shot.png"));
    }

    /// <summary>A document recalled into another chat goes again and is kept there too: the line and the copy are one file.</summary>
    [Fact]
    public void AKeptFileNamedFromAnotherChatComesBackOnce()
    {
        const string first = @"C:\Vision\attachments\c1\files\0123456789abcdef\report.pdf";
        const string second = @"C:\Vision\attachments\c2\files\0123456789abcdef\report.pdf";
        var badge = new AttachmentBadge("report.pdf", "PDF · 3 pages") { Kept = "files/0123456789abcdef/report.pdf" };
        Assert.Equal("0123456789abcdef", PromptPaths.KeptFileHash(first));
        Assert.Null(PromptPaths.KeptFileHash(Kept));
        Assert.Null(PromptPaths.KeptFileHash(@"C:\files\report.pdf"));
        Assert.True(PromptPaths.Covers(new LinkedPath(first), badge, second));
        const string sent = "Again\n\n@" + first;
        Assert.Equal(sent, PromptPaths.RecallText(sent, [new PromptPaths.KeptAttachment(badge, second)]));
        // Another file of the same name, and one linked where it lives, stay their own.
        Assert.False(PromptPaths.Covers(new LinkedPath(@"C:\Vision\attachments\c1\files\1111111111111111\report.pdf"), badge, second));
        Assert.False(PromptPaths.Covers(new LinkedPath(@"C:\docs\report.pdf"), badge, second));
        // A picture line never names a file's copy, nor the other way round.
        Assert.False(PromptPaths.Covers(LinkedPath.Image(first), badge, second));
        Assert.False(PromptPaths.Covers(new LinkedPath(first), Picture("report.pdf"), second));
    }
}
