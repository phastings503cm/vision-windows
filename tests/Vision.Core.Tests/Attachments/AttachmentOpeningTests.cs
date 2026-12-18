namespace Vision.Core.Tests;

/// <summary>A click on an attachment card shows a file, never runs it: programs, scripts, installers and shortcuts are shown
/// in Explorer instead of opened.</summary>
public sealed class AttachmentOpeningTests
{
    [Theory]
    [InlineData(@"C:\Users\pat\Downloads\setup.exe")]
    [InlineData(@"C:\Vision\attachments\c1\files\0123456789abcdef\build.CMD")]
    [InlineData(@"D:\scripts\clean up.ps1")]
    [InlineData(@"C:\a\installer.msi")]
    [InlineData(@"C:\a\Shortcut.lnk")]
    [InlineData(@"C:\a\page.url")]
    [InlineData(@"C:\a\run.vbs")]
    [InlineData(@"C:\a\tool.exe.")] // Windows drops a trailing dot: this is tool.exe
    [InlineData(@"C:\a\tool.exe ")]
    [InlineData("/Users/pat/a.bat")]
    public void ProgramsAndScriptsAreNotOpened(string path) => Assert.True(AttachmentOpening.RunsWhenOpened(path));

    [Theory]
    [InlineData(@"C:\Users\pat\Documents\report.pdf")]
    [InlineData(@"C:\a\notes.txt")]
    [InlineData(@"C:\a\shot.png")]
    [InlineData(@"C:\a\data.xlsx")]
    [InlineData(@"C:\a\README")]
    [InlineData(@"C:\tools.exe\readme.md")] // a folder's name is no file's type
    [InlineData(@"C:\a\setup.exe.txt")]
    public void DocumentsArePlainlyOpened(string path) => Assert.False(AttachmentOpening.RunsWhenOpened(path));
}
