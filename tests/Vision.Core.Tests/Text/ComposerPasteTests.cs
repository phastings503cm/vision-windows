namespace Vision.Core.Tests;

/// <summary>What a paste into the composer is (Vision for macOS ComposerLinksTests.testWhatAPasteIs, with Windows clipboard
/// format names): files win, a picture wins over text only when the text is empty or one address, otherwise the words.</summary>
public sealed class ComposerPasteTests
{
    [Fact]
    public void WhatAPasteIs()
    {
        // Explorer: the files, never the name it puts beside them.
        Assert.Equal(PasteKind.Files, ComposerPaste.Choice(["FileDrop", "UnicodeText"], "plan.md"));
        // A screenshot or an app's Copy: the picture.
        Assert.Equal(PasteKind.Image, ComposerPaste.Choice(["PNG", "Bitmap"], null));
        Assert.Equal(PasteKind.Image, ComposerPaste.Choice(["Bitmap"], ""));
        // A browser's Copy Image puts the picture's address beside it.
        Assert.Equal(PasteKind.Image, ComposerPaste.Choice(["Bitmap", "UnicodeText"], "https://example.com/cat.png"));
        // A spreadsheet puts a picture of the cells beside the words: the words.
        Assert.Equal(PasteKind.Text, ComposerPaste.Choice(["UnicodeText", "Bitmap"], "Q1\t1200\nQ2\t1400"));
        Assert.Equal(PasteKind.Text, ComposerPaste.Choice(["UnicodeText"], "hello"));
        Assert.Equal(PasteKind.Text, ComposerPaste.Choice([], null));
    }

    [Fact]
    public void AnAddressIsOneWebFileOrDataAddress()
    {
        Assert.True(ComposerPaste.IsAddress("https://example.com/cat.png"));
        Assert.True(ComposerPaste.IsAddress("data:image/png;base64,iVBORw0KGgo="));
        // A whole picture as a data address: longer than a Uri may be, an address all the same.
        Assert.True(ComposerPaste.IsAddress("data:image/png;base64," + new string('A', 80_000)));
        Assert.Equal(PasteKind.Image, ComposerPaste.Choice(["Bitmap", "UnicodeText"], "data:image/png;base64," + new string('A', 80_000)));
        Assert.False(ComposerPaste.IsAddress("https://example.com/a b.png"));
        Assert.False(ComposerPaste.IsAddress("mailto:pat@example.com"));
        Assert.False(ComposerPaste.IsAddress("cells"));
    }
}
