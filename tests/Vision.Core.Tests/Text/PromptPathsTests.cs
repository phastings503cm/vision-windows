namespace Vision.Core.Tests;

/// <summary>Issue #3: linked files and folders show as chips, but the prompt keeps their full absolute paths.</summary>
public sealed class PromptPathsTests
{
    [Fact]
    public void ComposeKeepsEveryFullPathAfterWhatWasTyped()
    {
        var text = PromptPaths.Compose("Compare these two", [@"C:\src\app\", @"C:\Users\me\My Docs\notes.md"]);
        Assert.Equal("Compare these two\n\n@C:\\src\\app\\\n@\"C:\\Users\\me\\My Docs\\notes.md\"", text);
    }

    [Fact]
    public void ComposeWithoutPathsIsWhatWasTyped()
    {
        Assert.Equal("hello", PromptPaths.Compose("hello", []));
        Assert.Equal(@"@C:\a.txt", PromptPaths.Compose("", [@"C:\a.txt"]));
    }

    [Fact]
    public void ComposeLinksAPathOnce()
    {
        Assert.Equal("@C:\\a\\\n@C:\\b.txt", PromptPaths.Compose("", [@"C:\a\", @"c:\A\", @"C:\b.txt"]));
    }

    [Fact]
    public void SplitUndoesCompose()
    {
        string[] paths = [@"C:\src\app\", @"C:\Users\me\My Docs\notes.md", @"\\server\share\plan.docx", "/Users/me/project/"];
        var parts = PromptPaths.Split(PromptPaths.Compose("Look at these\nand tell me", paths));
        Assert.Equal("Look at these\nand tell me", parts.Typed);
        Assert.Equal(paths, parts.Linked.Select(l => l.Path));
        Assert.Equal([true, false, false, true], parts.Linked.Select(l => l.IsFolder));
    }

    [Fact]
    public void SplitOfOnlyPathsHasNothingTyped()
    {
        var parts = PromptPaths.Split(PromptPaths.Compose("", [@"C:\a\", @"D:\b.txt"]));
        Assert.Equal("", parts.Typed);
        Assert.Equal(2, parts.Linked.Count);
    }

    [Fact]
    public void SplitHandlesWindowsLineEndsAndTrailingBlanks()
    {
        var parts = PromptPaths.Split("Read this\r\n\r\n@C:\\x\\y.cs\r\n@\"C:\\a b\\\"\r\n\r\n");
        Assert.Equal("Read this", parts.Typed);
        Assert.Equal([@"C:\x\y.cs", @"C:\a b\"], parts.Linked.Select(l => l.Path));
    }

    [Fact]
    public void AMentionInsideTheTextStaysText()
    {
        const string typed = @"Fix @C:\src\a.cs please";
        var parts = PromptPaths.Split(typed);
        Assert.Equal(typed, parts.Typed);
        Assert.Empty(parts.Linked);

        // A relative mention or a plain word on the last line is text too.
        Assert.Empty(PromptPaths.Split("see\n@src/a.cs").Linked);
        Assert.Empty(PromptPaths.Split("see\n@C:\\a.cs and more").Linked);
        Assert.Empty(PromptPaths.Split("email me@example.com").Linked);
        Assert.Empty(PromptPaths.Split("see\n@\"C:\\a b").Linked);
    }

    [Fact]
    public void OnlyTheTrailingBlockIsLinked()
    {
        var parts = PromptPaths.Split("@C:\\first.txt\n\nNow this:\n\n@C:\\second.txt");
        Assert.Equal("@C:\\first.txt\n\nNow this:", parts.Typed);
        Assert.Equal([@"C:\second.txt"], parts.Linked.Select(l => l.Path));
    }

    [Fact]
    public void SeveralMentionsOnOneLineAreLinked()
    {
        var parts = PromptPaths.Split("go\n@C:\\a.txt @\"C:\\b c\\\"");
        Assert.Equal("go", parts.Typed);
        Assert.Equal([@"C:\a.txt", @"C:\b c\"], parts.Linked.Select(l => l.Path));
    }

    [Fact]
    public void ChipNamesAreTheLastPart()
    {
        Assert.Equal("app", new LinkedPath(@"C:\src\app\").Name);
        Assert.Equal("notes.md", new LinkedPath(@"C:\Users\me\notes.md").Name);
        Assert.Equal("share", new LinkedPath(@"\\server\share\").Name);
        Assert.Equal(@"C:\", new LinkedPath(@"C:\").Name);
        Assert.Equal("/", new LinkedPath("/").Name);
        Assert.Equal(@"C:\src\app", new LinkedPath(@"C:\src\app\").Bare);
        Assert.Equal(@"C:\", new LinkedPath(@"C:\").Bare);
        Assert.StartsWith(@"C:\src\app\" + "\n", new LinkedPath(@"C:\src\app\").Tooltip);
    }

    [Fact]
    public void FoldersEndWithOneSeparator()
    {
        Assert.Equal(@"C:\src\app\", PromptPaths.AsFolder(@"C:\src\app"));
        Assert.Equal(@"C:\src\app\", PromptPaths.AsFolder(@"C:\src\app\"));
        Assert.Equal("/Users/me/", PromptPaths.AsFolder("/Users/me"));
    }

    [Fact]
    public void AbsolutePaths()
    {
        Assert.True(PromptPaths.IsAbsolute(@"C:\a"));
        Assert.True(PromptPaths.IsAbsolute("c:/a"));
        Assert.True(PromptPaths.IsAbsolute(@"\\server\share"));
        Assert.True(PromptPaths.IsAbsolute("/usr/bin"));
        Assert.False(PromptPaths.IsAbsolute(@"src\a.cs"));
        Assert.False(PromptPaths.IsAbsolute("C:"));
        Assert.False(PromptPaths.IsAbsolute("C:a"));
        Assert.False(PromptPaths.IsAbsolute(""));
    }

    [Fact]
    public void APasteOfSeveralPathsIsPaths()
    {
        // Explorer's "Copy as path" puts each in quotes.
        var paths = PromptPaths.PastedPaths("\"C:\\Users\\me\\My Docs\\a.pdf\"\r\n\"C:\\src\\app\"\r\n");
        Assert.Equal([@"C:\Users\me\My Docs\a.pdf", @"C:\src\app"], paths);
        Assert.Equal([@"C:\a.txt", @"D:\b"], PromptPaths.PastedPaths("@C:\\a.txt\n  D:\\b  "));
    }

    [Fact]
    public void APasteOfOnePathOrOfTextIsText()
    {
        Assert.Null(PromptPaths.PastedPaths(@"C:\src\app"));
        Assert.Null(PromptPaths.PastedPaths("C:\\a.txt\nand some words"));
        Assert.Null(PromptPaths.PastedPaths("src\\a.cs\nsrc\\b.cs"));
        Assert.Null(PromptPaths.PastedPaths(""));
        Assert.Null(PromptPaths.PastedPaths(string.Join("\n", Enumerable.Range(0, 300).Select(i => $@"C:\f{i}.txt"))));
    }

    [Fact]
    public void ALinkIsAddedOnceAndAFolderEndsWithASeparator()
    {
        var links = new List<LinkedPath>();
        Func<string, bool> isFolder = p => p == @"C:\src\app";
        Assert.True(PromptPaths.AddLink(links, @"C:\src\app", isFolder));
        Assert.True(PromptPaths.AddLink(links, @"C:\src\a.cs", isFolder));
        // The same folder again, in another case or already marked as one, and the same file: no second chip.
        Assert.False(PromptPaths.AddLink(links, @"c:\SRC\app", isFolder));
        Assert.False(PromptPaths.AddLink(links, @"C:\src\app\", _ => true));
        Assert.False(PromptPaths.AddLink(links, @"C:\src\A.cs", isFolder));
        Assert.False(PromptPaths.AddLink(links, "", isFolder));
        Assert.Equal([@"C:\src\app\", @"C:\src\a.cs"], links.Select(l => l.Path));
    }

    [Fact]
    public void AFolderOrABigFileIsLinkedAndOtherFilesAttached()
    {
        const long max = 25 * 1024 * 1024;
        Assert.Equal(PromptPaths.Staging.Link, PromptPaths.Stage(isFolder: true, fileLength: null, linkFiles: false, max));
        Assert.Equal(PromptPaths.Staging.Attach, PromptPaths.Stage(isFolder: false, fileLength: 1000, linkFiles: false, max));
        Assert.Equal(PromptPaths.Staging.Attach, PromptPaths.Stage(isFolder: false, fileLength: max, linkFiles: false, max));
        Assert.Equal(PromptPaths.Staging.Link, PromptPaths.Stage(isFolder: false, fileLength: max + 1, linkFiles: false, max));
        // Dropped with Alt held: linked whatever its size.
        Assert.Equal(PromptPaths.Staging.Link, PromptPaths.Stage(isFolder: false, fileLength: 10, linkFiles: true, max));
        Assert.Equal(PromptPaths.Staging.Skip, PromptPaths.Stage(isFolder: false, fileLength: null, linkFiles: true, max));
    }

    [Fact]
    public void APasteLinksOnlyWhenEveryPathIsThere()
    {
        var there = new HashSet<string> { @"C:\a.txt", @"C:\src" };
        Assert.Equal([@"C:\a.txt", @"C:\src"], PromptPaths.PasteLinks("C:\\a.txt\nC:\\src", there.Contains));
        Assert.Null(PromptPaths.PasteLinks("C:\\a.txt\nC:\\gone.txt", there.Contains));
        Assert.Null(PromptPaths.PasteLinks("C:\\a.txt", there.Contains));
    }

    [Fact]
    public void APastedNetworkPathIsNotLookedUp()
    {
        var asked = new List<string>();
        bool Exists(string p)
        {
            asked.Add(p);
            return true;
        }
        var paths = PromptPaths.PasteLinks("\\\\oldserver\\share\\a.txt\n\\\\oldserver\\share\\b.txt\nC:\\c.txt", Exists);
        Assert.Equal(3, paths!.Count);
        Assert.Equal([@"C:\c.txt"], asked);
        Assert.True(PromptPaths.IsNetwork(@"\\server\share"));
        Assert.False(PromptPaths.IsNetwork(@"C:\a"));
    }

    [Fact]
    public void MentionsOfDrivePathsAreMappedForWsl()
    {
        static string Wsl(string p) => "/mnt/c/" + p[3..].Replace('\\', '/');
        var text = PromptPaths.Compose("Look at these", [@"C:\src\app\", @"C:\My Docs\a.md"]);
        Assert.Equal("Look at these\n\n@/mnt/c/src/app/\n@\"/mnt/c/My Docs/a.md\"", PromptPaths.MapMentions(text, Wsl));
        // A mention inside a sentence is mapped too; an e-mail address and a relative path are not.
        Assert.Equal("see @/mnt/c/x.cs and me@C:\\y or @src\\z", PromptPaths.MapMentions("see @C:\\x.cs and me@C:\\y or @src\\z", Wsl));
        Assert.Equal("no paths here", PromptPaths.MapMentions("no paths here", Wsl));
    }
}
