using Vision.Core;
using Xunit;

namespace Vision.Core.Tests.Git;

/// <summary>"Use worktree": the branch a first message names, and when a chat gets one (Vision for macOS's AutoWorktreeTests).</summary>
public sealed class AutoWorktreeTests
{
    // MARK: Names

    [Fact]
    public void ThePromptNamesTheBranch()
    {
        Assert.Equal("fix-login-bug", AutoWorktree.Slug("Fix the login bug"));
        Assert.Equal("fix-login-bug-on-safari", AutoWorktree.Slug("Please can you fix the login bug on Safari?"));
        Assert.Equal("add-dark-mode", AutoWorktree.Slug("Let's add dark mode"));
        Assert.Equal("add-dark-mode", AutoWorktree.Slug("Let\u2019s add dark mode"));
        Assert.Equal("rename-userservice", AutoWorktree.Slug("I want to RENAME UserService → AccountService"));
    }

    [Fact]
    public void OnlyTheFirstLineAndAFewWordsCount()
    {
        Assert.Equal("refactor-parser", AutoWorktree.Slug("\n\n  Refactor parser\nThen run every test and tell me"));
        Assert.Equal("refactor-parser", AutoWorktree.Slug("\r\n\r\n  Refactor parser\r\nThen run every test and tell me"));
        Assert.Equal("one-two-three-four-five", AutoWorktree.Slug("one two three four five six seven"));
        var longest = AutoWorktree.Slug("internationalization localization accessibility");
        Assert.True(longest.Length <= 32);
        Assert.Equal("internationalization", longest);
        Assert.Equal(32, AutoWorktree.Slug(new string('x', 80)).Length);
    }

    [Fact]
    public void ANameIsAlwaysSafeAndNeverEmpty()
    {
        Assert.Equal("chat", AutoWorktree.Slug(""));
        Assert.Equal("chat", AutoWorktree.Slug("😀 ¿¡!!"));
        Assert.Equal("chat", AutoWorktree.Slug("please"));
        Assert.Equal("etc-passwd-rm-rf", AutoWorktree.Slug("../../etc/passwd; rm -rf ~"));
        Assert.Equal("deploy-staging", AutoWorktree.Slug("/deploy staging"));
        Assert.Equal("fix-cafe-menu", AutoWorktree.Slug("Fix café menü"));
        Assert.Equal("reparer-le-menu", AutoWorktree.Slug("Réparer le menu"));
        Assert.Equal("fix-abc", AutoWorktree.Slug("Fix ＡＢＣ")); // full-width letters fold to plain ones
    }

    [Fact]
    public void FillerGoesFromTheFrontOnly()
    {
        Assert.Equal("fix-what-you-broke", AutoWorktree.Slug("fix what you broke"));
    }

    [Fact]
    public void TakenNamesGetASuffix()
    {
        Assert.Equal("fix", AutoWorktree.UniqueName("fix", _ => false));
        Assert.Equal("fix-2", AutoWorktree.UniqueName("fix", name => name == "fix"));
        Assert.Equal("fix-4", AutoWorktree.UniqueName("fix", name => name is "fix" or "fix-2" or "fix-3"));
        // Windows device names can't name a folder.
        Assert.Equal("aux-2", AutoWorktree.UniqueName("aux", AutoWorktree.IsReservedName));
        Assert.True(AutoWorktree.IsReservedName("COM3"));
        Assert.True(AutoWorktree.IsReservedName("nul"));
        Assert.False(AutoWorktree.IsReservedName("console"));
        Assert.False(AutoWorktree.IsReservedName("com"));
    }

    // MARK: Typed words only (the paths a prompt links never name the branch)

    [Fact]
    public void ALinkedFolderAloneNamesNothing()
    {
        Assert.Equal("chat", AutoWorktree.Slug(PromptPaths.Split("@C:\\Users\\pat\\src\\app\\").Typed));
        Assert.Equal("fix-this", AutoWorktree.Slug(PromptPaths.Split("Fix this\n\n@C:\\Users\\pat\\a.cs").Typed));
    }

    // MARK: When

    private static readonly AutoWorktree.ChatFacts FirstMessage = new(IsCodeChat: true, HasProject: true);

    [Fact]
    public void TheFirstMessageOfACodeChatGetsAWorktree()
    {
        Assert.True(AutoWorktree.ShouldCreate(projectUsesWorktrees: true, FirstMessage));
        Assert.False(AutoWorktree.ShouldCreate(projectUsesWorktrees: false, FirstMessage)); // the checkbox is off
    }

    [Fact]
    public void OnlyAnUnstartedCodeChatInAProject()
    {
        Assert.False(AutoWorktree.ShouldCreate(true, FirstMessage with { HasMessages = true }));   // began in the checkout: stays there
        Assert.False(AutoWorktree.ShouldCreate(true, FirstMessage with { InWorktree = true }));    // already has one
        Assert.False(AutoWorktree.ShouldCreate(true, FirstMessage with { IsCodeChat = false }));   // a Chat-mode conversation
        Assert.False(AutoWorktree.ShouldCreate(true, FirstMessage with { IsAgent = true }));       // an Agent thread
        Assert.False(AutoWorktree.ShouldCreate(true, FirstMessage with { HasProject = false }));   // no project
        Assert.False(AutoWorktree.ShouldCreate(true, FirstMessage with { OptedOut = true }));      // chose the main checkout
    }

    // MARK: Files and terminals left where they are

    [Theory]
    [InlineData(true, false, "a terminal is open there")]
    [InlineData(false, true, "a file there has unsaved changes")]
    [InlineData(true, true, "a terminal is open there and a file has unsaved changes")]
    public void TheNoticeSaysWhyTheFilesStayedAndHowToMoveThem(bool terminals, bool unsaved, string why) =>
        Assert.Equal($"📂 The file tree, editor and terminal still show “app”: {why}. Show This Chat's Files, above the box in Code " +
                     "mode, moves them to this chat's worktree.", AutoWorktree.FilesStayedNotice("app", terminals, unsaved));
}
