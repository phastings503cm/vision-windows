namespace Vision.Core.Tests;

/// <summary>Whether a finished goal has anything to look at, what the agent is asked to do about it, and which of its captures
/// are kept. (Vision for macOS VisualWorkTests, 0.25.)</summary>
public sealed class VisualWorkTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-visual");

    public void Dispose() => _root.Dispose();

    private static VisualWork.Reason? Reason(string goal = "do the thing", string[]? files = null, string[]? tools = null,
                                            string[]? roots = null, Dictionary<string, string>? contents = null) =>
        VisualWork.ReasonFor(goal, files ?? [], tools ?? [], roots, path => contents?.GetValueOrDefault(path));

    private static VisualWork.Reason Files(params string[] names) => new VisualWork.Reason.Files(names);

    [Fact]
    public void FilesPeopleSeeAreSomethingToLookAt()
    {
        Assert.Equal(Files("index.html"), Reason(files: ["/p/site/index.html"]));
        // Each file once, and only the ones that show.
        Assert.Equal(Files("App.tsx", "app.css"), Reason(files: ["/p/src/App.tsx", "/p/README.md", "/p/src/app.css", "/p/src/App.tsx"]));
        Assert.Equal(Files("main.tscn"), Reason(files: [@"C:\p\scenes\main.tscn"]));
        Assert.Equal(Files("MainWindow.xaml"), Reason(files: [@"C:\p\Views\MainWindow.xaml"]));
        Assert.Equal(Files("Contents.json"), Reason(files: ["/p/App/Assets.xcassets/AppIcon.appiconset/Contents.json"]));
        Assert.Equal(Files("deck.pptx"), Reason(files: ["/p/out/deck.pptx"]));
        Assert.Null(Reason(files: ["/p/server/main.go", "/p/schema.sql", "/p/Makefile"]));
        Assert.Null(Reason());
    }

    [Fact]
    public void ASourceFileCountsWhenItDrawsSomething()
    {
        Assert.Equal(Files("Login.cs"), Reason(files: ["/p/Login.cs"], contents: new() { ["/p/Login.cs"] = "using System.Windows.Controls;\n\nclass Login {}" }));
        Assert.Null(Reason(files: ["/p/Parser.cs"], contents: new() { ["/p/Parser.cs"] = "using System.Text;" }));
        Assert.Null(Reason(files: ["/p/Gone.cs"])); // a file that can't be read says nothing
        Assert.Equal(Files("plot.py"), Reason(files: ["/p/plot.py"], contents: new() { ["/p/plot.py"] = "import matplotlib.pyplot as plt" }));
        Assert.Null(Reason(files: ["/p/job.py"], contents: new() { ["/p/job.py"] = "import json" }));
    }

    [Theory]
    [InlineData("/p/Tests/AppTests/LoginView.swift")]
    [InlineData("/p/LoginViewTests.swift")]
    [InlineData("/p/web/button.test.tsx")]
    [InlineData("/p/web/__tests__/button.tsx")]
    [InlineData("/p/test_page.py")]
    [InlineData(@"C:\p\tests\Vision.App.Tests\ThemeTests.cs")]
    public void TestsOfTheInterfaceAreNotTheInterface(string path)
    {
        Assert.Null(Reason(files: [path], roots: ["/p", @"C:\p"], contents: new() { [path] = "import SwiftUI\nusing System.Windows;" }));
    }

    [Fact]
    public void AFolderNamedLikeATestIsJudgedFromInsideTheProject()
    {
        // A project that itself sits in a folder called "test" is a project like any other.
        Assert.NotNull(Reason(files: ["/home/me/test/site/index.html"], roots: ["/home/me/test/site"]));
        Assert.Null(Reason(files: ["/home/me/site/test/index.html"], roots: ["/home/me/site"]));
        Assert.NotNull(Reason(files: ["/p/latest/index.html"], roots: ["/p"])); // a folder that only ends like one
        Assert.NotNull(Reason(files: ["/p/contests/index.html"], roots: ["/p"]));
    }

    [Fact]
    public void WhatItWorkedWithCounts()
    {
        Assert.Equal(new VisualWork.Reason.Looked(VisualWork.Surface.Screen), Reason(tools: ["read_file", "screenshot", "mouse"]));
        Assert.Equal(new VisualWork.Reason.Looked(VisualWork.Surface.Web), Reason(tools: ["screenshot", "browser_screenshot"])); // the last thing it looked at
        Assert.Equal(new VisualWork.Reason.Looked(VisualWork.Surface.Web), Reason(tools: ["browser_navigate", "browser_click"]));
        // Looking something up on the web is not the result.
        Assert.Null(Reason(tools: ["browser_navigate", "browser_read", "web_fetch", "run_shell_command"]));
        Assert.Equal(Files("a.css"), Reason(files: ["/p/a.css"], tools: ["screenshot"])); // the files say more
    }

    [Theory]
    [InlineData("Add dark mode")]
    [InlineData("make the GUI nicer")]
    [InlineData("Build a snake game")]
    [InlineData("fix the login page")]
    [InlineData("Center the button.")]
    [InlineData("update the settings screen")]
    [InlineData("a chart of last month's sales")]
    [InlineData("The pop-up should close on Escape")]
    [InlineData("make slides for the review")]
    [InlineData("crop the picture")]
    public void TheGoalsOwnWordsAreTheLastResort(string goal) => Assert.IsType<VisualWork.Reason.Described>(Reason(goal));

    [Theory]
    [InlineData("increase the context window")]
    [InlineData("design the database schema")]
    [InlineData("page through the results")]
    [InlineData("print the dependency graph")]
    [InlineData("this requires a rebuild")]
    [InlineData("write a style guide")]
    [InlineData("speed up the queue")]
    [InlineData("update the docker image")]
    [InlineData("think about the big picture")]
    public void WordsThatShowNothing(string goal) => Assert.Null(Reason(goal));

    [Fact]
    public void TheReasonReadsAsASentence()
    {
        // (The offer comes after a plain message too, so it doesn't speak of a goal.)
        Assert.Equal("The agent changed a.css.", Files("a.css").Line);
        Assert.Equal("The agent changed a.css and b.html.", Files("a.css", "b.html").Line);
        Assert.Equal("The agent changed a and 3 other files that affect what you see.", Files("a", "b", "c", "d").Line);
        Assert.Equal("The agent worked with a web page.", new VisualWork.Reason.Looked(VisualWork.Surface.Web).Line);
        Assert.Equal("a and 3 other files", Files("a", "b", "c", "d").What);
        Assert.Equal("This goal was about something you can see.", new VisualWork.Reason.Described().Line);
    }

    // MARK: Files a command made

    [Fact]
    public void FilesACommandMadeAreFoundButNotOldOnesTestsOrBuildProducts()
    {
        var old = _root.Write("old.png", "x");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-2));
        var start = DateTimeOffset.UtcNow.AddMinutes(-1);
        var chart = _root.Write("renders/chart.png", "x");
        _root.Write("out/stale.png", "x"); // a build product
        var page = _root.Write("report.html", "x");
        _root.Write("node_modules/pkg/logo.png", "x");
        _root.Write("tests/fixture.png", "x");
        _root.Write("bin/Release/icon.png", "x");
        _root.Write("notes.txt", "x");
        File.SetLastWriteTimeUtc(page, DateTime.UtcNow.AddSeconds(-5));

        var made = VisualWork.Made(start, _root.Path);
        Assert.Equal([page, chart], made); // the oldest change first
    }

    [Fact]
    public void TheWalkIsBounded()
    {
        var start = DateTimeOffset.UtcNow.AddMinutes(-1);
        for (var i = 0; i < 30; i++) _root.Write($"f{i:00}.png", "x");
        Assert.Equal(5, VisualWork.Made(start, _root.Path, limit: 5).Count);
        Assert.True(VisualWork.Made(start, _root.Path, 50, entries: 10, home: Path.GetTempPath() + "elsewhere").Count <= 10);
    }

    [WindowsFact]
    public void TheWholeDiskTheUsersFoldersAndAppDataAreNotWalked()
    {
        const string home = @"C:\Users\ann";
        foreach (var path in new[] { @"C:\", @"C:\Users", home, @"C:\Windows\System32", @"C:\Program Files\App", @"C:\ProgramData\x",
                                     @"C:\Users\ann\AppData", @"C:\Users\ann\AppData\Roaming" })
            Assert.False(VisualWork.MayWalk(path, home), path);
        foreach (var path in new[] { @"C:\Users\ann\source\site", @"D:\work\game", @"C:\Users\ann\AppData\Roaming\Vision\chats\c1",
                                     @"C:\Users\ann\OneDrive\Documents\deck" })
            Assert.True(VisualWork.MayWalk(path, home), path);
    }

    [UnixFact]
    public void TheHomeFolderAndAboveAreNotWalked()
    {
        Assert.False(VisualWork.MayWalk("/", "/Users/ann"));
        Assert.False(VisualWork.MayWalk("/Users", "/Users/ann"));
        Assert.False(VisualWork.MayWalk("/Users/ann", "/Users/ann"));
        Assert.True(VisualWork.MayWalk("/Users/ann/site", "/Users/ann"));
    }

    // MARK: The request

    [Fact]
    public void TheRequestNamesOnlyTheToolsTheChatHas()
    {
        var all = GoalScreenshot.Request("ship the page", new GoalScreenshot.Means(true, true, true));
        foreach (var word in new[] { "FINISHED GOAL: ship the page", "`screenshot`", "`browser_screenshot`", "`device_screenshot`", "`view_image`",
                                     "Change none of the work itself" })
            Assert.Contains(word, all);
        Assert.StartsWith(Compaction.PictureOpener, all);
        var web = GoalScreenshot.Request("g", new GoalScreenshot.Means(false, true, false));
        Assert.Contains("`browser_screenshot`", web);
        Assert.DoesNotContain("`screenshot`", web);
        Assert.DoesNotContain("device_screenshot", web);
        Assert.False(GoalScreenshot.Means.None.Any);
    }

    // MARK: The captures

    private static GoalScreenshot.Capture Shot(string tool, string target, byte b) =>
        new(tool, target, new MessageAttachment(AttachmentKind.Image, $"{b}.png", [b]));

    private static string[] Names(IReadOnlyList<MessageAttachment> kept) => kept.Select(k => k.Name).ToArray();

    [Fact]
    public void TheNewestCaptureOfEachViewIsKept()
    {
        // The first try at the window was blank; the settings window is a second view.
        var kept = GoalScreenshot.Keep([Shot("screenshot", "MyApp", 1), Shot("screenshot", "MyApp", 2), Shot("screenshot", "MyApp Settings", 3)]);
        Assert.Equal(["2.png", "3.png"], Names(kept));
        Assert.Empty(GoalScreenshot.Keep([]));
    }

    [Fact]
    public void APictureFileCountsWhenTheRunEndedOnOne()
    {
        Assert.Equal(["2.png"], Names(GoalScreenshot.Keep([Shot("view_image", "mockup.png", 1), Shot("browser_screenshot", "http://localhost", 2)])));
        Assert.Equal(["1.png"], Names(GoalScreenshot.Keep([Shot("view_image", "icon.png", 1)])));
        Assert.Equal(["2.png"], Names(GoalScreenshot.Keep([Shot("screenshot", "Paint", 1), Shot("view_image", "render.png", 2)])));
    }

    [Fact]
    public void APartOfTheScreenOrTheWholeScreenCountsOnlyWithoutAWindow()
    {
        Assert.Equal(["1.png"], Names(GoalScreenshot.Keep([Shot("screenshot", "MyApp", 1), Shot("screenshot", "10, 20, 300, 200", 2)])));
        Assert.Equal(["2.png"], Names(GoalScreenshot.Keep([Shot("screenshot", "10,20,300,200", 2)])));
        Assert.Equal(["2.png"], Names(GoalScreenshot.Keep([Shot("screenshot", "screenshot", 1), Shot("screenshot", "MyApp", 2)])));
        Assert.Equal(["1.png"], Names(GoalScreenshot.Keep([Shot("screenshot", "screenshot", 1)])));
        Assert.True(GoalScreenshot.IsPartOfScreen("100, 200, 800, 600"));
        Assert.False(GoalScreenshot.IsPartOfScreen("My, App"));
    }

    [Fact]
    public void TheMarkdownExportSaysWhereThePicturesAreKept()
    {
        var session = new LogSession { Id = "chat-1", Title = "Bakery" };
        const string stored = """[{"name":"finished-work.png","path":"images/0123456789abcdef/finished-work.png","kind":"image"}]""";
        var markdown = ChatExport.Markdown(session, [new LogItemRow("chat-1", 0, "shots", "build the page", null, null, stored, false, DateTimeOffset.Now)]);
        var kept = Path.Combine(AppPaths.Attachments, "chat-1", "images", "0123456789abcdef", "finished-work.png");
        Assert.Contains($"*Screenshot of the finished work: {kept}*", markdown);
        // A path that would lead out of the chat's folder is named by the picture's name; a row with nothing readable, not at all.
        var outside = ChatExport.Markdown(session, [new LogItemRow("chat-1", 0, "shots", "g", null, null,
            """[{"name":"x.png","path":"../../elsewhere/x.png"}]""", false, DateTimeOffset.Now)]);
        Assert.Contains("*Screenshot of the finished work: x.png*", outside);
        Assert.DoesNotContain("Screenshot", ChatExport.Markdown(session, [new LogItemRow("chat-1", 0, "shots", "g", null, null, "not json", false, DateTimeOffset.Now)]));
    }

    /// <summary>The plan's ticks and the plan as it was left are in the export, as in Vision for macOS's (ChatArchive.render, 0.26): of
    /// the lists only the last, and none when it was cleared.</summary>
    [Fact]
    public void TheMarkdownExportHasThePlansTicksAndHowItWasLeft()
    {
        var session = new LogSession { Id = "chat-1", Title = "Bakery" };
        LogItemRow Row(int seq, string kind, string? text, string? output = null) => new("chat-1", seq, kind, text, null, null, output, false, DateTimeOffset.Now);
        TodoItem Step(string id, string content, TodoStatus status) => new(id, content, status);
        var first = WorkPlan.Stored([Step("1", "Read the code", TodoStatus.InProgress), Step("2", "Build the page", TodoStatus.Pending)]);
        var last = WorkPlan.Stored([Step("1", "Read the code", TodoStatus.Completed), Step("2", "Build the page", TodoStatus.Completed)]);
        var markdown = ChatExport.Markdown(session, [Row(0, "user", "build a page"), Row(1, "todos", null, first),
            Row(2, "ticks", "✓ Step 1 of 2: Read the code"), Row(3, "todos", null, last), Row(4, "assistant", "The page is built.")]);
        Assert.Contains("*✓ Step 1 of 2: Read the code*", markdown);
        Assert.Contains("- [x] Read the code\n- [x] Build the page", markdown);
        Assert.Equal(2, markdown.Split("Read the code").Length - 1); // the tick, and the plan as it was left, once
        var cleared = ChatExport.Markdown(session, [Row(0, "todos", null, last), Row(1, "todos", null, WorkPlan.Stored([]))]);
        Assert.DoesNotContain("- [", cleared);
    }

    [Fact]
    public void AtMostAFewPicturesAreKept()
    {
        var kept = GoalScreenshot.Keep(Enumerable.Range(1, 7).Select(i => Shot("screenshot", $"view {i}", (byte)i)).ToList());
        Assert.Equal(["4.png", "5.png", "6.png", "7.png"], Names(kept)); // the newest, in order
        Assert.Equal(GoalScreenshot.Limit, kept.Count);
    }
}
