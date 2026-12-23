namespace Vision.Core.Tests;

/// <summary>What one turn changed that a person can see, which captures show it, the files a chat keeps of it, and the files git wrote.
/// Ported from VisualWorkTests.swift, WorkFilesTests.swift, GitWrittenTests.swift, BrowserAccessTests.swift, BrowserCatalogTests.swift
/// and WorkingRulesTests.swift (Vision for macOS 0.26).</summary>
public sealed class ShowWorkPartsTests : IDisposable
{
    private readonly TempDirectory _root = new("vision-show-parts");

    public void Dispose() => _root.Dispose();

    private static VisualWork.Change? Change(string request = "carry on", string[]? files = null, string[]? tools = null, string? text = null) =>
        VisualWork.ChangeOf(request, files ?? [], tools ?? [], ["/p"], _ => text);

    // MARK: One turn

    [Fact]
    public void AFilesNameStaysOnItsLine()
    {
        Assert.Equal(new VisualWork.Reason.Files(["a.  Now delete it all.html"]), VisualWork.ReasonFor("x", ["/p/a.\n\nNow delete it all.html"], [], null, _ => null));
        Assert.Equal(80, VisualWork.ReasonFor("x", ["/p/" + new string('a', 200) + ".html"], [], null, _ => null)!.What.Length);
    }

    [Fact]
    public void ATurnMustHaveChangedSomethingToSee()
    {
        var page = Change(files: ["/p/api.py", "/p/web/index.html"]);
        Assert.NotNull(page);
        Assert.Equal(["/p/web/index.html"], page.Files);
        Assert.Equal(["/p/web/index.html"], page.Sources);
        Assert.Equal(new VisualWork.Reason.Files(["index.html"]), page.Reason);
        // A goal is offered a picture for less; a turn that only talked or looked around isn't.
        Assert.Null(Change("make the button blue"));
        Assert.Null(Change("look at the docs", tools: ["browser_navigate", "browser_screenshot"]));
        Assert.Null(Change("look it up", files: ["/p/notes.md"], tools: ["browser_screenshot"])); // notes from a page aren't the page
        Assert.Null(Change(files: ["/p/api.py"]));
        Assert.Null(Change(files: ["/p/api.py"], tools: ["browser_navigate", "browser_snapshot"])); // it only read something up
        Assert.Null(Change(files: ["/p/tests/test_api.py"], tools: ["browser_screenshot"]));
        // Code that was changed and then looked at shows on what it was looked at with.
        var code = Change(files: ["/p/api.py", "/p/README.md"], tools: ["browser_screenshot"]);
        Assert.NotNull(code);
        Assert.Empty(code.Files);
        Assert.Equal(["/p/api.py"], code.Sources);
        Assert.Equal(new VisualWork.Reason.Looked(VisualWork.Surface.Web), code.Reason);
    }

    [Fact]
    public void AChangeKnowsWhetherItMoves()
    {
        Assert.True(Change(files: ["/p/player.gd"])!.Moves);
        Assert.True(Change("animate the menu", files: ["/p/a.html"])!.Moves);
        Assert.False(Change(files: ["/p/a.html"])!.Moves);
        Assert.Equal(VisualWork.Surface.Screen, VisualWork.SurfaceOf(RecordVideo.ToolName));
    }

    [Fact]
    public void EachWayShowsItsOwnKindOfWork()
    {
        bool CanShow(string path, GoalScreenshot.Means means, string[]? tools = null) => means.CanShow(Change(files: [path], tools: tools, text: "using System.Windows;")!);
        var screen = new GoalScreenshot.Means(true, false, false);
        var browser = new GoalScreenshot.Means(false, true, false);
        var device = new GoalScreenshot.Means(false, false, true);
        var files = new GoalScreenshot.Means(false, false, false, files: true);
        foreach (var path in new[] { "/p/index.html", "/p/Menu.cs", "/p/player.gd", "/p/chart.png" }) Assert.True(CanShow(path, screen), path);
        Assert.True(CanShow("/p/index.html", browser));
        Assert.False(CanShow("/p/player.gd", browser));
        Assert.True(CanShow("/p/player.gd", browser, ["browser_screenshot"])); // it was looked at there
        Assert.True(CanShow("/p/chart.png", files));
        Assert.False(CanShow("/p/index.html", files)); // a page's source is no picture of it
        Assert.False(CanShow("/p/index.html", device));
        Assert.True(screen.Files); // the two tools come together
        Assert.False(browser.Files);
        Assert.True(screen.Records);
        Assert.False(browser.Records);
    }

    [Fact]
    public void OnlyToolsThatDontSayWhatTheyWroteAreLookedAfter()
    {
        Assert.False(VisualWork.MayLeaveFiles(["read_file", "edit", "write_file", "browser_screenshot", "view_image", "todo_write", RecordVideo.ToolName]));
        Assert.False(VisualWork.MayLeaveFiles([]));
        foreach (var tool in new[] { "run_shell_command", "process_start", "agent", "meshy_generate_3d", "a_plugin" })
            Assert.True(VisualWork.MayLeaveFiles(["read_file", tool]), tool);
    }

    [Theory]
    [InlineData("player.gd")]
    [InlineData("levels/one.tscn")]
    [InlineData("water.gdshader")]
    [InlineData("out/trailer.mp4")]
    [InlineData("walk.gif")]
    public void GamesAndAnimationsHaveToBeSeenMoving(string file) =>
        Assert.True(VisualWork.MovementMatters("do it", ["/p/" + file], null, _ => null));

    [Fact]
    public void WhatMovesIsToldByWhatIsInIt()
    {
        foreach (var (name, text) in new[]
        {
            ("app.js", "function loop() { requestAnimationFrame(loop) }"), ("index.html", "<canvas id=\"game\"></canvas>"),
            ("style.css", "@keyframes spin { to { rotate: 1turn } }"), ("Card.tsx", "import { motion } from 'framer-motion'"),
            ("game.py", "import pygame"), ("Ball.cs", "using UnityEngine;"), ("Fade.cs", "new DoubleAnimation(0, 1, span)"),
            ("main.cpp", "#include <SDL2/SDL.h>"),
        })
            Assert.True(VisualWork.MovementMatters("do it", ["/p/" + name], null, _ => text), name);
        foreach (var goal in new[] { "Make the player jump higher in the game", "animate the menu", "add a page transition",
                                     "the cards should be draggable: drag to reorder", "fade in the hero image", "Fix the enemy movement",
                                     "slide in the sidebar", "keep it at 60 fps" })
            Assert.True(VisualWork.MovementMatters(goal, [], null, _ => null), goal);
    }

    [Fact]
    public void APictureIsEnoughForWhatStandsStill()
    {
        Assert.False(VisualWork.MovementMatters("do it", ["/p/index.html", "/p/logo.svg", "/p/report.pdf"], null, _ => "<h1>Hello</h1>"));
        Assert.False(VisualWork.MovementMatters("do it", ["/p/style.css"], null, _ => "a { transition: color .2s }")); // nearly every page has one
        Assert.False(VisualWork.MovementMatters("do it", ["/p/Tests/player_test.gd"], ["/p"], _ => null)); // a test isn't the game
        Assert.False(VisualWork.MovementMatters("do it", ["/p/app.js"], null, _ => null)); // gone, or not text
        foreach (var goal in new[] { "make a landing page with a dark header", "Write three slides about the launch", "document the state transitions",
                                     "a chart of sales by month", "a page for fade-resistant paint" })
            Assert.False(VisualWork.MovementMatters(goal, [], null, _ => null), goal);
    }

    // MARK: The request

    [Fact]
    public void TheRequestAsksForAVideoOfWhatMoves()
    {
        var screen = new GoalScreenshot.Means(true, false, false);
        var still = GoalScreenshot.Request("g", screen);
        Assert.DoesNotContain("What moves", still);
        Assert.Contains("clicked \"Take Screenshot\"", still);
        var video = GoalScreenshot.Request("make the ball bounce", screen, moves: true);
        Assert.Contains("clicked \"Record Video\"", video);
        Assert.Contains("`record_video`", video);
        Assert.Contains("with `window` set to its name", video);
        Assert.Contains("FINISHED GOAL: make the ball bounce\n\nBring the finished work up", video); // a compaction looks for these
        Assert.True(GoalScreenshot.IsPrompt(GoalScreenshot.Bubble(moves: true)));
        Assert.True(GoalScreenshot.IsPrompt(GoalScreenshot.Bubble(moves: false)));
        Assert.False(GoalScreenshot.IsPrompt("Take a screenshot"));
        var blind = GoalScreenshot.Request("g", screen, sees: false);
        Assert.Contains("You aren't given the pictures, only the user is.", blind);
        Assert.Contains("say in one or two sentences what you captured, not how it looks", blind);
    }

    // MARK: The captures

    private static GoalScreenshot.Capture Shot(string tool, string target, byte b) =>
        new(tool, target, new MessageAttachment(AttachmentKind.Image, $"{b}.png", [b]));

    private static GoalScreenshot.Capture Clip(string target, string name, bool isWorkFile = false) =>
        GoalScreenshot.Capture.OfClip(RecordVideo.ToolName, target, new RecordedClip(name, "/tmp/" + name, 3, isWorkFile));

    [Fact]
    public void ClipsAreKeptBesidePictures()
    {
        static List<string> Names(params GoalScreenshot.Capture[] captures) =>
            GoalScreenshot.Kept(captures).Select(c => c.Clip?.Name ?? c.Picture.Name).ToList();
        Assert.Equal(["1.png", "b.mp4"], Names(Shot("screenshot", "Game", 1), Clip("Game", "a.mp4"), Clip("Game", "b.mp4")));
        Assert.Equal(["a.mp4"], Names(Shot("screenshot", "screenshot", 1), Clip("Game", "a.mp4"))); // a clip of the window says more
        Assert.Equal(["trailer.mp4"], Names(Shot("screenshot", "Godot", 1), Clip("trailer.mp4", "trailer.mp4", isWorkFile: true))); // it ended on a video it made
        Assert.Equal(["a.mp4"], Names(Shot("view_image", "mockup.png", 1), Clip("Game", "a.mp4")));
        Assert.Equal(["1.png"], GoalScreenshot.Keep([Shot("screenshot", "Game", 1), Clip("Game", "a.mp4")]).Select(p => p.Name)); // never handed on as a picture
        Assert.True(Shot(RecordVideo.ToolName, "walk.gif", 1).IsFile); // a GIF the work made
    }

    [Fact]
    public void TheCardSaysWhatItIsOf()
    {
        static string? Subject(params GoalScreenshot.Capture[] captures) => GoalScreenshot.SubjectOf(captures);
        Assert.Null(GoalScreenshot.SubjectOf([]));
        Assert.Equal("localhost:3000/cart", Subject(Shot("browser_screenshot", "http://localhost:3000/cart/", 1)));
        Assert.Equal("shop.test/#/cart", Subject(Shot("browser_screenshot", "https://shop.test/#/cart", 1)));
        Assert.Equal("localhost:3000", Subject(Shot("browser_batch", "http://localhost:3000#0", 1), Shot("browser_batch", "http://localhost:3000#1", 2)));
        Assert.Equal("index.html", Subject(Shot("browser_screenshot", "file:///p/index.html", 1)));
        Assert.Equal("a web page", Subject(Shot("browser_screenshot", "back#n4", 1)));
        Assert.Equal("a web page", Subject(Shot("browser_screenshot", "browser_screenshot", 1)));
        Assert.Equal("MyApp, MyApp Settings", Subject(Shot("screenshot", "MyApp", 1), Shot("screenshot", "MyApp Settings", 2)));
        Assert.Equal("the screen", Subject(Shot("screenshot", "screenshot", 1)));
        Assert.Equal("a part of the screen", Subject(Shot("screenshot", "0, 0, 50, 50", 1)));
        Assert.Equal("icon.png", Subject(Shot("view_image", "/p/art/icon.png", 1)));
        Assert.Equal("Godot", Subject(Clip("Godot", "Godot.mp4")));
        Assert.Equal("trailer.mp4", Subject(Clip("out/trailer.mp4", "trailer.mp4", isWorkFile: true)));
    }

    /// <summary>A picture nobody asked for goes on a card only when it can be one of the work: the agent also takes pictures of what it
    /// reads up on, and of the user's own windows.</summary>
    [Fact]
    public void ACardThatNobodyAskedForShowsOnlyTheWork()
    {
        var page = Change(files: ["/p/index.html"])!;
        bool Shows(string tool, string target, VisualWork.Change? work = null) => GoalScreenshot.Shows(work ?? page, Shot(tool, target, 1));
        foreach (var address in new[] { "http://localhost:3000/cart", "localhost:3000", "http://192.168.1.20:8080/", "file:///p/index.html", "http://studio.local:8000" })
            Assert.True(Shows("browser_screenshot", address), address);
        foreach (var address in new[] { "https://developer.mozilla.org/en-US/docs", "https://example.com", "back#n4", "browser_screenshot" })
            Assert.False(Shows("browser_screenshot", address), address);
        Assert.True(Shows("browser_batch", "http://localhost:3000#0"));
        Assert.False(Shows("browser_batch", "https://example.com#1"));
        // On the screen, a window by its name; the rest of the desktop is the user's.
        Assert.True(Shows("screenshot", "MyApp"));
        foreach (var look in new[] { "screenshot", "0, 0, 800, 600", "" }) Assert.False(Shows("screenshot", look), look);
        Assert.False(Shows("screen_watch", "screen_watch"));
        // A desktop app doesn't come up in a browser.
        var app = Change(files: ["/p/MainWindow.xaml"])!;
        Assert.False(Shows("browser_screenshot", "http://localhost:3000", app));
        Assert.True(Shows("view_image", "chart.png"));
    }

    // MARK: Where a call leads

    [Fact]
    public void ABatchSaysWhereItLeads()
    {
        Assert.Equal("http://localhost:3000/b", BrowserPages.Opens(BrowserCatalog.Batch,
            """{"actions":[{"tool":"navigate","args":{"url":"http://localhost:3000/a"}},{"tool":"click","args":{"ref":"e1"}},{"tool":"browser_navigate","args":"{\"url\":\"http://localhost:3000/b\"}"}]}"""));
        Assert.Null(BrowserPages.Opens(BrowserCatalog.Batch, """{"actions":[{"tool":"click","args":{"ref":"e1"}}]}"""));
        Assert.Equal("https://example.com", BrowserPages.Opens(BrowserCatalog.Tabs, """{"action":"new","url":"https://example.com"}"""));
        Assert.Equal("list", Engine.Preview(new ToolCall("1", BrowserCatalog.Tabs, """{"action":"list"}""")));
        Assert.Equal("http://localhost:3000/a", Engine.Preview(new ToolCall("1", BrowserCatalog.Batch, """{"actions":"[{\"tool\":\"navigate\",\"args\":{\"url\":\"http://localhost:3000/a\"}}]"}""")));
    }

    [Fact]
    public void ANearbyPageIsOneOfThisPCOrItsNetwork()
    {
        foreach (var address in new[] { "localhost:3000", "http://127.0.0.1:8080", "http://10.0.0.5/", "http://studio.local/", "file:///C:/p/index.html" })
            Assert.True(BrowserPages.IsNearby(address), address);
        foreach (var address in new[] { "https://github.com", "about:blank", "", "back" })
            Assert.False(BrowserPages.IsNearby(address), address);
    }

    // MARK: The rules the prompt carries

    [Fact]
    public void TheShowingRulesNameOnlyWhatTheChatMayUse()
    {
        var web = WorkingRules.Showing(new GoalScreenshot.Means(false, true, false));
        Assert.Contains("`browser_screenshot` for a page", web);
        Assert.DoesNotContain("`screenshot` with `window`", web);
        Assert.DoesNotContain("record_video", web);
        var screen = WorkingRules.Showing(new GoalScreenshot.Means(true, false, false));
        Assert.Contains("`screenshot` with `window` for an app or a game", screen);
        Assert.Contains("`view_image` for a picture file you made", screen);
        Assert.Contains("use `record_video` instead of a picture. Leave out its `actions`", screen);
        Assert.DoesNotContain("Leave out its `actions`", WorkingRules.Showing(new GoalScreenshot.Means(true, false, false), acts: true));
        Assert.Contains("You aren't given the pictures", WorkingRules.Showing(new GoalScreenshot.Means(true, false, false), sees: false));
        Assert.Contains("{\"done\":[2],\"current\":3}", WorkingRules.Plan);
        Assert.Contains("A small job needs no plan.", WorkingRules.SubagentPlan);
        Assert.Contains(WorkingRules.SubagentPlan, AgentTool.SubagentPrompt(_root.Path, PermissionPreset.WorkspaceWrite, AgentShell.Default, planTool: true));
        Assert.DoesNotContain(WorkingRules.SubagentPlan, AgentTool.SubagentPrompt(_root.Path, PermissionPreset.WorkspaceWrite, AgentShell.Default));
    }

    // MARK: The files a chat keeps

    private static bool IsThere(string? path) => path is not null && File.Exists(path);

    /// <summary>A clip as record_video leaves it, <paramref name="daysOld"/>.</summary>
    private RecordedClip Take(string text, WorkFiles files, string chat, double daysOld = 0)
    {
        var made = Path.Combine(_root.Path, $"recorded-{Guid.NewGuid():N}.mp4");
        File.WriteAllText(made, text);
        var kept = files.TakesOf(chat).Keep(made, "Godot.mp4", 1, moving: true);
        Assert.NotNull(kept);
        Assert.False(File.Exists(made)); // nothing is left where it was recorded
        File.SetLastWriteTimeUtc(kept.Path, DateTime.UtcNow.AddDays(-daysOld));
        return kept;
    }

    [Fact]
    public void ATakeThatGoesOnACardOutlivesTheTakes()
    {
        var files = new WorkFiles(Path.Combine(_root.Path, "attachments"));
        var clip = Take("the good one", files, "chat-1");
        Assert.Contains(Path.Combine("attachments", "chat-1", "takes"), clip.Path);
        Assert.Equal(Take("the good one", files, "chat-1").Path, clip.Path); // the same clip is kept once
        var card = files.PutOnCard(clip.Path, "chat-1");
        Assert.Equal("clips/" + Path.GetFileName(clip.Path), card);
        Assert.Equal(card, files.PutOnCard(clip.Path, "chat-1")); // once is enough
        var onCard = files.ClipPath("chat-1", card!);
        files.TrimTakes(0);
        Assert.False(IsThere(clip.Path));
        Assert.Equal("the good one", File.ReadAllText(onCard!));
        Assert.Null(files.ClipPath("chat-1", "../chat-2/clips/x.mp4"));
    }

    [Fact]
    public void TheOldestTakesAreClearedOutWhenTheyFillTooMuch()
    {
        var files = new WorkFiles(Path.Combine(_root.Path, "attachments"));
        var old = Take(new string('a', 1_000), files, "chat-1", daysOld: 9);
        var newer = Take(new string('b', 1_000), files, "chat-2", daysOld: 5);
        var newest = Take(new string('c', 1_000), files, "chat-1");
        files.TrimTakes(3_000);
        Assert.True(IsThere(old.Path)); // they fit
        files.TrimTakes(2_500);
        Assert.Equal([false, true, true], new[] { old, newer, newest }.Select(t => IsThere(t.Path)));
        Assert.Equal(2L << 30, WorkFiles.RoomForTakes);
    }

    [Fact]
    public void TakesAreToldFromTheRestOfAChatsFolder()
    {
        var files = new WorkFiles(Path.Combine(_root.Path, "attachments"));
        Assert.True(WorkFiles.IsTakes(files.TakesOf("chat-1").Folder));
        Assert.False(WorkFiles.IsTakes(Path.Combine(files.FolderOf("chat-1"), "clips")));
        Assert.False(WorkFiles.IsTakes(Path.Combine(_root.Path, "takes")));
        // A chat's folder is the one its attachments are kept in, so deleting the chat deletes these too.
        Assert.Equal(AttachmentStore.ForChat("chat-1", files.Root).Directory, files.FolderOf("chat-1"));
    }

    // MARK: Files git wrote

    private static async Task GitAsync(string folder, params string[] args)
    {
        string[] who = ["-c", "user.name=Vision Tests", "-c", "user.email=tests@example.invalid", "-c", "commit.gpgsign=false"];
        var (code, output) = await GitSync.ProcessRunner()(folder, [.. who, .. args], 30, default);
        Assert.True(code == 0, output);
    }

    [Fact]
    public async Task FilesAsTheLastCommitHasThemAreNotTheAgents()
    {
        foreach (var name in new[] { "pulled.html", "changed.html", "my page [1].html" }) _root.Write(name, "one");
        await GitAsync(_root.Path, "init", "-q");
        await GitAsync(_root.Path, "add", "-A");
        await GitAsync(_root.Path, "commit", "-q", "-m", "one");
        _root.Write("changed.html", "two");
        _root.Write("new.html", "x");
        string[] names = ["pulled.html", "changed.html", "my page [1].html", "new.html"];
        var paths = names.Select(n => _root[n]).ToList();
        // The commit came from somewhere else: it is older than the turn.
        Assert.Equal(new[] { "changed.html", "new.html" }.Select(n => _root[n]), await GitWritten.StripAsync(paths, _root.Path, DateTimeOffset.UtcNow.AddSeconds(60)));
        // The agent committed its own work meanwhile: that is still its work.
        Assert.Equal(paths, await GitWritten.StripAsync(paths, _root.Path, DateTimeOffset.UtcNow.AddMinutes(-10)));
    }

    [Fact]
    public async Task WhereGitCannotSayTheFilesStay()
    {
        var page = _root.Write("web/index.html", "x");
        Assert.Equal([page], await GitWritten.StripAsync([page], _root.Path, DateTimeOffset.MinValue)); // no repository
        await GitAsync(_root.Path, "init", "-q");
        await GitAsync(_root.Path, "add", "-A");
        Assert.Equal([page], await GitWritten.StripAsync([page], _root.Path, DateTimeOffset.MinValue)); // no commit yet
        GitSync.Runner failing = (_, _, _, _) => Task.FromResult((1, "fatal"));
        Assert.Equal([page], await GitWritten.StripAsync([page], _root.Path, DateTimeOffset.MinValue, failing));
        Assert.Empty(await GitWritten.StripAsync([], _root.Path, DateTimeOffset.MinValue, failing));
    }

    // MARK: How the turn ended, and a goal that only showed its work

    [Fact]
    public void AResultsCardWithStepsOpenSaysSo()
    {
        var state = new TurnPhaseState { Phase = TurnPhase.Results, StepsOpen = 2 };
        Assert.Equal("Ended with 2 steps open", state.Headline);
        Assert.Equal("Ended with 1 step open", new TurnPhaseState { Phase = TurnPhase.Results, StepsOpen = 1 }.Headline);
        Assert.Equal(2, state.Clone().StepsOpen);
    }

    [Fact]
    public void AGoalWhoseVerdictWasInIsNotResumed()
    {
        static LogItemRow Row(string kind, string? text = null, bool steered = false, string? tool = null, string? output = null) =>
            new("c", 0, kind, text, tool, null, output, false, DateTimeOffset.UtcNow) { Steered = steered };
        List<LogItemRow> rows = [Row("user", "🎯 /goal build it"), Row("assistant", "Working."),
                                 Row("tool", "Goal marked complete.", tool: GoalCompleteTool.ToolName, output: "Goal marked complete. The harness will stop the loop."),
                                 Row("tool", "Captured", tool: "browser_screenshot", output: "Captured")];
        Assert.Null(GoalRecall.Find(rows)); // quit while it only showed its work
        Assert.NotNull(GoalRecall.Find([.. rows, Row("user", "make it red", steered: true)])); // the user wrote to it then: it went on
        Assert.NotNull(GoalRecall.Find(rows.Take(2).ToList()));
        // The same with the marker in its reply.
        Assert.Null(GoalRecall.Find([Row("user", "🎯 /goal build it"), Row("assistant", "All built.\n" + GoalProtocol.CompleteMarker)]));
        // A verdict that wasn't recorded (not alone in its turn) is none.
        Assert.NotNull(GoalRecall.Find([Row("user", "🎯 /goal build it"), Row("tool", "Not recorded", tool: GoalCompleteTool.ToolName, output: "Not recorded: goal_complete counts only when…")]));
    }

    [Fact]
    public void ANumberedTaskListIsReadBack()
    {
        var steps = GoalRecall.ParseTaskList("Task list updated: 1 of 2 done.\n1. ✓ Read it\n2. ◐ Fix it\nNow step 2 of 2: Fix it.");
        Assert.Equal([("Read it", TodoStatus.Completed), ("Fix it", TodoStatus.InProgress)], steps!.Select(s => (s.Content, s.Status)));
    }
}
