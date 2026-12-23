using System.IO;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>The pictures a chat shows by itself after a turn or a round of a goal, against the fake model server: free ones, ones it is
/// asked for, and the offer where it may not take one. The work here is a picture file, which every chat with this PC's tools may open:
/// "drawing" it copies a picture into the project with a command, as a script would. (Vision for macOS WorkPicturesHostTests, 0.26.)</summary>
public sealed class WorkPicturesHostTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-pictures-{Guid.NewGuid():N}");
    private readonly FakeModelServer _server = new();
    private AppConfig _config = null!;

    public WorkPicturesHostTests()
    {
        Directory.CreateDirectory(Project);
        _server.Reset((_, _) => new FakeReply.Text("Hello."));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A log file still closing; the temp folder is cleaned eventually.
        }
    }

    // MARK: - Harness

    private string Project => Path.Combine(_dir, "site");
    private string Source => Path.Combine(_dir, "source.png");
    private string Chart => Path.Combine(Project, "chart.png");

    private AgentHost MakeHost(PermissionPreset preset = PermissionPreset.FullAccess)
    {
        _config = new AppConfig(Path.Combine(_dir, "settings.json"));
        _config.Activate(new ProviderProfile(ProviderKind.OpenAICompat, "stub", "http://stub.test/v1", "stub-model"));
        _config.Preset = preset.RawValue();
        _config.ComputerToolsEnabled = true;
        _config.BrowserToolsEnabled = false;
        _config.MemoryEnabled = false;
        return new AgentHost(_config, new ConversationLog(Path.Combine(_dir, "log")), Dispatcher.CurrentDispatcher,
            queueFile: Path.Combine(_dir, "task-queue.json"),
            skillLocations: new SkillLocations(_dir, Path.Combine(_dir, "support")),
            vault: new CredentialVault(Path.Combine(_dir, "vault"), new MemoryBlobStore()),
            memory: new MemoryStore(Path.Combine(_dir, "memory")))
        {
            HttpHandlerForTesting = _server,
            RetryPolicy = new RetryPolicy { Delay = _ => TimeSpan.FromMilliseconds(50) },
            GoalErrorBackoff = _ => TimeSpan.FromMilliseconds(50),
            AttachmentsRootForTesting = Path.Combine(_dir, "attachments"),
            // (These tests are about the screen being the chat's to look at.)
            MayRecordScreen = () => true,
        };
    }

    private void Run(Func<AgentHost, Task> body, PermissionPreset preset = PermissionPreset.FullAccess) => UiThread.Run(async () =>
    {
        var host = MakeHost(preset);
        host.AdoptProject(Project);
        try
        {
            await body(host);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    private static async Task WaitUntil(string what, Func<bool> condition, double seconds = 20)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"timed out waiting for: {what}");
            await Task.Delay(10);
        }
    }

    private static string Json(object value) => JsonSerializer.Serialize(value);

    private static byte[] Png(int width = 40, int height = 30)
    {
        var pixels = new byte[width * height * 4];
        new Random(5).NextBytes(pixels);
        for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>"Draws" the chart: a command copies a picture into the project. (The picture is written just before, so the copy is
    /// new whether the shell keeps the original's time or not. And its time is set from the clock the app reads: Windows stamps a
    /// write with a time that moves in ticks of up to 15.6 ms, and the fake model answers within milliseconds of the turn's start, so
    /// the stamp alone can be from before the turn began. A real model takes longer than a tick to answer.)</summary>
    private FakeReply Draw()
    {
        File.WriteAllBytes(Source, Png());
        File.SetLastWriteTimeUtc(Source, DateTime.UtcNow);
        return new FakeReply.ToolCall("run_shell_command", Json(new { command = $"copy \"{Source}\" chart.png" }));
    }

    private FakeReply Look() => new FakeReply.ToolCall("view_image", Json(new { file_path = Chart }));
    private FakeReply Page() => new FakeReply.ToolCall("write_file", Json(new { file_path = Path.Combine(Project, "index.html"), content = "<h1>Hello</h1>" }));

    private const string Question = "the user hasn't seen how it looks now";

    /// <summary>The run was about to end and is asked to show its work.</summary>
    private static bool AsksForAPicture(SeenRequest request) => request.Fresh && request.LastUser.Contains(Question, StringComparison.Ordinal);

    /// <summary>Where the last thing it was told is, the pictures its own tools took left out (they go back as a user message, which
    /// carries them as parts beside its text: the fake server sees no plain text in it, as Vision for macOS's doesn't).</summary>
    private static int LastTold(SeenRequest request)
    {
        for (var i = request.Messages.Count - 1; i >= 0; i--)
        {
            var (role, content) = request.Messages[i];
            if (role == "user" && content is { } text && !text.Contains("image(s) captured by", StringComparison.Ordinal)) return i;
        }
        return 0;
    }

    /// <summary>It is still busy with showing its work.</summary>
    private static bool IsShowing(SeenRequest request) => (request.Messages[LastTold(request)].Content ?? "").Contains(Question, StringComparison.Ordinal);

    /// <summary>How many tools have run since it was told something.</summary>
    private static int Results(SeenRequest request) => request.Messages.Skip(LastTold(request)).Count(m => m.Role == "tool");

    private int TimesAsked => _server.Seen.Count(AsksForAPicture);

    private static List<WorkShots> Cards(SessionVM vm) => vm.Entries.OfType<ShotsEntryVM>().Select(c => c.Shots).ToList();

    private static List<string> Replies(SessionVM vm) =>
        vm.Entries.OfType<MessageEntryVM>().Where(m => m.Role == MessageRole.Assistant).Select(m => m.Text).ToList();

    private static List<string> Notes(SessionVM vm) =>
        vm.Entries.OfType<MessageEntryVM>().Where(m => m.Role is MessageRole.Notice or MessageRole.Error).Select(m => m.Text).ToList();

    /// <summary>Send <paramref name="text"/> and wait until the chat is idle again. An offer is worked out after that: give it time.</summary>
    private static async Task Ask(AgentHost host, string text, SessionVM vm)
    {
        var before = vm.Entries.Count;
        host.Send(text, vm.Id);
        await WaitUntil($"“{text}” to end", () => !vm.Running && vm.Entries.Count > before + 1);
        await Task.Delay(300);
    }

    private static async Task<ScreenshotOffer> Offer(SessionVM vm)
    {
        await WaitUntil("the offer", () => vm.ScreenshotOffer is not null);
        return vm.ScreenshotOffer!;
    }

    // MARK: - After a turn

    [Fact]
    public void WhatTheAgentLookedAtLastIsShownForFree() => Run(async host =>
    {
        _server.Reset((request, _) => Results(request) switch
        {
            0 => Draw(),
            1 => Look(),
            _ => new FakeReply.Text("The chart is drawn."),
        });
        var vm = host.NewSession(Project);
        await Ask(host, "draw the sales by month", vm);
        var card = Assert.Single(Cards(vm));
        Assert.Equal("chart.png", card.Subject);
        Assert.Equal("draw the sales by month", card.Goal);
        // Under the reply; only the turn's "Files changed" row comes after it.
        var under = Assert.IsType<ShotsEntryVM>(vm.Entries.Last(e => e is not CheckpointEntryVM));
        var shown = Assert.Single(under.Pictures);
        Assert.True(File.Exists(shown.Path), shown.Path); // kept with the chat
        Assert.Equal("Screenshot of chart.png", under.Title);
        Assert.Equal(0, TimesAsked); // it had looked already
        Assert.Null(vm.ScreenshotOffer); // there is nothing left to offer

        // The same state again: no second card.
        _server.Reset((_, _) => new FakeReply.Text("You're welcome."));
        await Ask(host, "thanks", vm);
        Assert.Single(Cards(vm));
        Assert.Null(vm.ScreenshotOffer);

        // And it is there after a relaunch.
        host.Log.Flush(wait: true);
        var again = MakeHost();
        var reopened = again.Sessions.Single(s => s.Id == vm.Id);
        again.Hydrate(reopened);
        // (A card is compared by what it holds: WorkShots keeps its pictures in a list, which a record compares by reference.)
        var back = Assert.Single(Cards(reopened));
        Assert.Equal((card.Goal, card.Subject), (back.Goal, back.Subject));
        Assert.Equal(card.Pictures, back.Pictures);
        again.StopAll();

        // Until the chat goes.
        host.DeleteSession(vm.Id);
        await WaitUntil("its pictures to go", () => !File.Exists(shown.Path));
    });

    [Fact]
    public void ARunThatDidNotLookIsAskedOnce() => Run(async host =>
    {
        _server.Reset((request, _) =>
        {
            if (IsShowing(request)) return Results(request) == 0 ? Look() : new FakeReply.Text("A bar for each of the twelve months.");
            return Results(request) == 0 ? Draw() : new FakeReply.Text("The chart is drawn.");
        });
        var vm = host.NewSession(Project);
        await Ask(host, "draw the sales by month", vm);
        Assert.Equal(1, TimesAsked);
        Assert.Equal(["chart.png"], Cards(vm).Select(c => c.Subject));
        Assert.Equal(["The chart is drawn.", "A bar for each of the twelve months."], Replies(vm));
        Assert.Null(vm.ScreenshotOffer);
        Assert.False(host.IsWatching(vm.Id));
        // The prompt told it how, with what it may use.
        Assert.Contains("--- Showing the work ---", _server.Seen[^1].System);
    });

    [Fact]
    public void AMockUpItWasGivenIsNotTheWork() => Run(async host =>
    {
        var mockup = Path.Combine(Project, "mockup.png");
        await File.WriteAllBytesAsync(mockup, Png());
        _server.Reset((request, _) => Results(request) switch
        {
            0 => Page(),
            1 => new FakeReply.ToolCall("view_image", Json(new { file_path = mockup })),
            _ => new FakeReply.Text("It looks like the mock-up."),
        });
        var vm = host.NewSession(Project);
        await Ask(host, "build the page in mockup.png", vm);
        var offered = await Offer(vm);
        Assert.Equal("The agent changed index.html.", offered.Line);
        Assert.Empty(Cards(vm));
    });

    [Fact]
    public void WorkWithNothingToSeeStaysQuiet() => Run(async host =>
    {
        _server.Reset((request, _) => Results(request) == 0
            ? new FakeReply.ToolCall("write_file", Json(new { file_path = Path.Combine(Project, "notes.txt"), content = "hello" }))
            : new FakeReply.Text("Noted."));
        var vm = host.NewSession(Project);
        await Ask(host, "write that down", vm);
        Assert.Equal(0, TimesAsked);
        Assert.Empty(Cards(vm));
        Assert.Null(vm.ScreenshotOffer);
    });

    /// <summary>These cards come after every turn: a capture of a large screen is kept no larger than the popup shows it.</summary>
    [Fact]
    public void ALargePictureIsKeptSmallerOnTheCard()
    {
        const int width = 2_400, height = 1_200;
        var pixels = new byte[width * height * 4];
        new Random(7).NextBytes(pixels);
        Array.Clear(pixels, 0, width * 4 * 200); // see-through along the top
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        var large = stream.ToArray();
        Assert.True(large.Length > 1_000_000);
        var kept = AgentHost.ForCard(new MessageAttachment(AttachmentKind.Image, "Game.png", large));
        Assert.Equal("Game.jpg", kept.Name);
        Assert.True(kept.Data.Length < large.Length);
        var shown = BitmapDecoder.Create(new MemoryStream(kept.Data), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        Assert.Equal(2_000, shown.PixelWidth);
        Assert.Equal(1_000, shown.PixelHeight);
        var corner = new byte[4];
        new FormatConvertedBitmap(shown, PixelFormats.Bgra32, null, 0).CopyPixels(new System.Windows.Int32Rect(20, 20, 1, 1), corner, 4, 0);
        Assert.True(corner[2] > 230, "white, not black");

        var small = new MessageAttachment(AttachmentKind.Image, "chart.png", Png());
        Assert.Same(small, AgentHost.ForCard(small));
    }

    // MARK: - What it may use

    /// <summary>The page can only be shown on the screen here, which this chat hasn't been allowed to look at.</summary>
    [Fact]
    public void WhatNeedsPermissionIsOfferedInstead() => Run(async host =>
    {
        _server.Reset((request, _) =>
        {
            if (IsShowing(request)) return new FakeReply.Text("There is no browser on this PC.");
            return Results(request) == 0 ? Page() : new FakeReply.Text("The page says hello.");
        });
        var vm = host.NewSession(Project);
        await Ask(host, "say hello on the front page", vm);
        Assert.Equal(0, TimesAsked); // it isn't asked for what it may not do
        var offered = await Offer(vm);
        Assert.Equal("The agent changed index.html.", offered.Line); // after an ordinary message too
        Assert.Equal("say hello on the front page", offered.Goal);
        Assert.False(host.MayObserve(vm.Id)); // nothing was lent

        // Allowed in this chat, it is.
        host.GrantsFor(vm.Id).Grant(ComputerAccess.Observe);
        await Ask(host, "bigger, please", vm);
        Assert.Equal(1, TimesAsked);
        var question = _server.Seen.First(AsksForAPicture).LastUser;
        Assert.Contains("`screenshot`", question);
        Assert.Contains("--- Showing the work ---", _server.Seen[^1].System);
        await Offer(vm); // nothing came of it
    }, PermissionPreset.WorkspaceWrite);

    [Fact]
    public void TheWaysThatNeedNoQuestion() => Run(host =>
    {
        var vm = host.NewSession(Project);
        Assert.False(host.FreeMeans(vm).Screen);
        Assert.True(host.FreeMeans(vm).Files);
        Assert.Null(host.ShowingMeans(vm)); // picture files alone aren't worth a rule
        host.GrantsFor(vm.Id).Grant(ComputerAccess.Observe);
        Assert.True(host.FreeMeans(vm).Screen);
        Assert.True(host.ShowingMeans(vm)?.Screen);
        Assert.False(host.MayAct(vm));
        // A PC that won't let it look.
        host.MayRecordScreen = () => false;
        Assert.False(host.FreeMeans(vm).Screen);
        host.MayRecordScreen = () => true;
        host.GrantsFor(vm.Id).Grant(ComputerAccess.Control);
        Assert.True(host.MayAct(vm));
        _config.WorkPictures = WorkPictures.Ask;
        Assert.Null(host.ShowingMeans(vm));
        _config.WorkPictures = WorkPictures.Automatic;
        _config.ComputerToolsEnabled = false;
        Assert.False(host.FreeMeans(vm).Any);
        return Task.CompletedTask;
    }, PermissionPreset.WorkspaceWrite);

    [Fact]
    public void AnAgentThatNeverShowsItIsNotAskedForever() => Run(async host =>
    {
        _server.Reset((request, _) => Results(request) == 0 && !IsShowing(request) ? Draw() : new FakeReply.Text("The chart is drawn."));
        var vm = host.NewSession(Project);
        for (var turn = 1; turn <= 3; turn++)
        {
            await Ask(host, $"draw it again, take {turn}", vm);
            Assert.Equal(Math.Min(turn, 2), TimesAsked);
            Assert.Empty(Cards(vm));
            var offered = await Offer(vm);
            Assert.Equal("The agent changed chart.png.", offered.Line);
        }
        // A picture was taken after all: it is asked again.
        _server.Reset((request, _) => Results(request) == 0 ? Look() : new FakeReply.Text("The chart."));
        Assert.NotNull(host.TakeGoalScreenshot(vm));
        await WaitUntil("the picture", () => !vm.Running && vm.Entries[^1] is ShotsEntryVM);
        Assert.Equal(0, host.MissedPictures(vm.Id));
    });

    // MARK: - The setting

    [Fact]
    public void AskOnlyOffersAndOffDoesNothing() => Run(async host =>
    {
        _server.Reset((request, _) => Results(request) switch
        {
            0 => Draw(),
            1 => Look(),
            _ => new FakeReply.Text("The chart is drawn."),
        });
        foreach (var (choice, offers) in new[] { (WorkPictures.Ask, true), (WorkPictures.Off, false) })
        {
            _config.WorkPictures = choice;
            var vm = host.NewSession(Project);
            await Ask(host, "draw the sales by month", vm);
            Assert.Empty(Cards(vm));
            if (offers) await Offer(vm);
            else Assert.Null(vm.ScreenshotOffer);
        }
        Assert.Equal(0, TimesAsked);
    });

    /// <summary>Off holds from the moment it is chosen, for the turn that is running too.</summary>
    [Fact]
    public void SwitchedOffInTheMiddleOfATurnNothingIsShown() => Run(async host =>
    {
        _server.Reset((request, _) => Results(request) switch
        {
            0 => Draw(),
            1 => Look(),
            _ => new FakeReply.Slow(TimeSpan.FromSeconds(1), "The chart is drawn."),
        });
        var vm = host.NewSession(Project);
        host.Send("draw the sales by month", vm.Id);
        await WaitUntil("the picture it looked at", () => _server.Seen.Any(r => Results(r) == 2));
        _config.WorkPictures = WorkPictures.Off;
        await WaitUntil("the turn to end", () => !vm.Running);
        await Task.Delay(300);
        Assert.Equal(0, TimesAsked);
        Assert.Empty(Cards(vm));
        Assert.Null(vm.ScreenshotOffer);
    });

    // MARK: - Background agents

    /// <summary>What they report goes to the run at work, and one that only takes a picture would do nothing with it.</summary>
    [Fact]
    public void NoPictureIsTakenWhileBackgroundAgentsWork() => Run(async host =>
    {
        _server.Reset((request, _) =>
        {
            if (request.System.StartsWith("You are a focused subagent", StringComparison.Ordinal))
                return new FakeReply.Slow(TimeSpan.FromSeconds(2), "Three places.");
            if (request.LastUser.Contains("Your background agents finished")) return new FakeReply.Text("All of it is on the page.");
            return request.Messages.Count(m => m.Role == "tool") switch
            {
                0 => Page(),
                1 => new FakeReply.ToolCall("agent", """{"description":"look","prompt":"Look around","run_in_background":true}"""),
                _ => new FakeReply.Text("I put it together when they are done."),
            };
        });
        var vm = host.NewSession(Project);
        host.Send("say hello on the front page", vm.Id);
        await WaitUntil("the offer", () => !vm.Running && vm.ScreenshotOffer is not null);
        Assert.NotEmpty(vm.RunningBackgroundJobs);
        Assert.Null(host.TakeGoalScreenshot(vm));
        Assert.Contains(Notes(vm), n => n.StartsWith("Background agents are still working in this chat.", StringComparison.Ordinal));
        await WaitUntil("the chat to carry on", () => !vm.Running && Replies(vm).LastOrDefault() == "All of it is on the page.");
        Assert.NotNull(vm.ScreenshotOffer); // it is there again
        _server.Reset((_, _) => new FakeReply.Text("There is no browser here."));
        Assert.NotNull(host.TakeGoalScreenshot(vm));
        await WaitUntil("the picture's run to end", () => !vm.Running && vm.ScreenshotOffer is not null);
    }, PermissionPreset.WorkspaceWrite);

    /// <summary>They did their work before the turn that carries on with it began: it is shown then. (Vision for macOS, 9113db1.)</summary>
    [Fact]
    public void WhatBackgroundAgentsMadeIsShownWhenTheChatCarriesOn() => Run(async host =>
    {
        _server.Reset((request, _) =>
        {
            if (request.System.StartsWith("You are a focused subagent", StringComparison.Ordinal))
                return request.Fresh ? Draw() : new FakeReply.Text("Drawn.");
            if (IsShowing(request)) return Results(request) == 0 ? Look() : new FakeReply.Text("A bar for each of the twelve months.");
            if (request.LastUser.Contains("Your background agents finished")) return new FakeReply.Text("The chart is drawn.");
            return request.Fresh
                ? new FakeReply.ToolCall("agent", """{"description":"chart","prompt":"Draw it","run_in_background":true}""")
                : new FakeReply.Text("It is being drawn.");
        });
        var vm = host.NewSession(Project);
        host.Send("draw the sales by month", vm.Id);
        await WaitUntil("the picture", () => !vm.Running && Cards(vm).Count > 0 && vm.RunningBackgroundJobs.Count == 0);
        Assert.Equal(1, TimesAsked);
        var card = Assert.Single(Cards(vm));
        Assert.Equal("chart.png", card.Subject);
        Assert.Equal("draw the sales by month", card.Goal);
        Assert.Null(vm.ScreenshotOffer); // it has just been shown
    });

    /// <summary>The user asks for something else while the picture they clicked for is taken: the one from before that is out of date.
    /// (Vision for macOS, 9113db1.)</summary>
    [Fact]
    public void APictureFromBeforeWhatTheUserWroteIsNotShown() => Run(async host =>
    {
        _config.WorkPictures = WorkPictures.Ask;
        _server.Reset((request, _) => Results(request) == 0 ? Draw() : new FakeReply.Text("The chart is drawn."));
        var vm = host.NewSession(Project);
        await Ask(host, "draw the sales by month", vm);
        await Offer(vm);
        _server.Reset((request, _) =>
        {
            if (request.AllUserText.Contains("put it on a page", StringComparison.Ordinal))
                return request.Messages[^1].Role == "tool" ? new FakeReply.Text("It is on a page.") : Page();
            return Results(request) == 0 ? Look() : new FakeReply.Slow(TimeSpan.FromSeconds(1.5), "The chart.");
        });
        Assert.NotNull(host.TakeGoalScreenshot(vm));
        await WaitUntil("the picture to be taken", () => _server.Seen.Count >= 2);
        Assert.NotNull(host.Steer(vm.Id, "put it on a page"));
        await WaitUntil("the end", () => !vm.Running && Replies(vm).LastOrDefault() == "It is on a page." && vm.ScreenshotOffer is not null);
        Assert.Empty(Cards(vm));
    });

    // MARK: - A goal

    /// <summary>Stop while only the picture is missing: the goal was finished before that.</summary>
    [Fact]
    public void StopWhileItShowsItsWorkLeavesTheGoalFinished() => Run(async host =>
    {
        _server.Reset((request, _) =>
        {
            if (IsShowing(request)) return new FakeReply.Slow(TimeSpan.FromSeconds(10), "too late");
            return Results(request) == 0 ? Draw() : new FakeReply.Text("The chart is drawn.\n" + GoalProtocol.CompleteMarker);
        });
        var vm = host.NewSession(Project);
        host.Send("/goal draw the sales by month", vm.Id);
        await WaitUntil("the question", () => TimesAsked == 1);
        host.StopSession(vm.Id);
        await WaitUntil("the stop", () => !vm.Running);
        var said = vm.Entries.OfType<MessageEntryVM>().Select(m => m.Text).ToList();
        Assert.Contains(said, s => s.StartsWith("✅ Goal complete after 1 round", StringComparison.Ordinal));
        Assert.DoesNotContain(said, s => s.StartsWith("Stopped", StringComparison.Ordinal));
        Assert.Empty(Cards(vm)); // a picture that was on its way isn't shown
        // Nothing unfinished to come back to.
        host.Log.Flush(wait: true);
        Assert.Null(GoalRecall.Find(host.Log.LoadItems(vm.Id)));
    });

    /// <summary>The app quits while only the picture is missing: there is nothing to resume. Unless the user has asked for more.</summary>
    [Fact]
    public void AFinishedGoalThatShowsItsWorkIsNotLeftUnfinished() => Run(async host =>
    {
        _server.Reset((request, _) =>
        {
            if (request.AllUserText.Contains("make it wider")) return new FakeReply.Slow(TimeSpan.FromSeconds(10), "too late");
            if (IsShowing(request)) return new FakeReply.Slow(TimeSpan.FromSeconds(1.5), "Twelve bars.");
            return Results(request) == 0 ? Draw() : new FakeReply.Text("The chart is drawn.\n" + GoalProtocol.CompleteMarker);
        });
        var vm = host.NewSession(Project);
        host.Send("/goal draw the sales by month", vm.Id);
        await WaitUntil("the question", () => TimesAsked == 1);
        host.Log.Flush(wait: true);
        Assert.Null(GoalRecall.Find(host.Log.LoadItems(vm.Id))); // a quit now leaves nothing to resume
        Assert.NotNull(host.Steer(vm.Id, "make it wider"));
        await WaitUntil("the goal to go on", () => _server.Seen.LastOrDefault()?.AllUserText.Contains("make it wider") == true);
        host.Log.Flush(wait: true);
        Assert.NotNull(GoalRecall.Find(host.Log.LoadItems(vm.Id))); // the user wrote to it: it is at work again
        host.StopSession(vm.Id);
        await WaitUntil("the stop", () => !vm.Running);
    });

    // MARK: - What moves

    [Fact]
    public void AGameIsOfferedAsAVideo() => Run(async host =>
    {
        _server.Reset((request, _) => Results(request) == 0
            ? new FakeReply.ToolCall("write_file", Json(new { file_path = Path.Combine(Project, "player.gd"), content = "extends Node2D" }))
            : new FakeReply.Text("It jumps."));
        var vm = host.NewSession(Project);
        await Ask(host, "make the player jump", vm);
        var offered = await Offer(vm);
        Assert.True(offered.Moves);
        Assert.Equal("Record Video", offered.Button);

        _server.Reset((_, _) => new FakeReply.Text("Godot isn't installed here."));
        Assert.NotNull(host.TakeGoalScreenshot(vm));
        await WaitUntil("the offer again", () => !vm.Running && vm.ScreenshotOffer is not null);
        Assert.Contains(vm.Entries.OfType<MessageEntryVM>(), m => m.Text == GoalScreenshot.VideoPrompt);
        var request = _server.Seen[0].LastUser;
        Assert.Contains("`record_video`", request);
        Assert.Contains("Leave out `actions`", request); // the click lends no keyboard
        Assert.Contains("No video was taken. **Record Video** tries again.", Notes(vm));
    }, PermissionPreset.WorkspaceWrite);
}
