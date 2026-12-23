using System.IO;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.App.Views;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>A finished goal that left something to look at offers a screenshot; Take Screenshot is a turn in which the agent
/// captures the work, under a lent "look at the screen" that ends with the run; the pictures are a card in the chat, kept with it
/// at full size after a relaunch; Not Now, the next message and the setting drop the offer; a page a background agent makes after
/// the goal is offered then. End to end through AgentHost against a fake model server. (Vision for macOS GoalScreenshotHostTests,
/// 0.25.)</summary>
public sealed class GoalScreenshotHostTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-shots-{Guid.NewGuid():N}");
    private readonly FakeModelServer _server = new();

    public GoalScreenshotHostTests()
    {
        Directory.CreateDirectory(_dir);
        _server.Reset((_, _) => new FakeReply.Text("Done."));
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
    private string LogFolder => Path.Combine(_dir, "log");

    private AgentHost MakeHost(PermissionPreset preset = PermissionPreset.WorkspaceWrite)
    {
        var config = new AppConfig(Path.Combine(_dir, "settings.json"));
        config.Activate(new ProviderProfile(ProviderKind.OpenAICompat, "stub", "http://stub.test/v1", "stub-model"));
        config.Preset = preset.RawValue();
        // The picture is taken with this PC's tools; the browser isn't there.
        config.ComputerToolsEnabled = true;
        config.BrowserToolsEnabled = false;
        config.MemoryEnabled = false;
        return new AgentHost(config, new ConversationLog(LogFolder), Dispatcher.CurrentDispatcher,
            queueFile: Path.Combine(_dir, "task-queue.json"),
            skillLocations: new SkillLocations(_dir, Path.Combine(_dir, "support")),
            vault: new CredentialVault(Path.Combine(_dir, "vault"), new MemoryBlobStore()),
            memory: new MemoryStore(Path.Combine(_dir, "memory")),
            // From the start: a relaunched host opens the newest chat while it is made, and its cards' pictures and clips are looked
            // for here then too, not in the data folder.
            attachmentsRoot: Path.Combine(_dir, "attachments"))
        {
            HttpHandlerForTesting = _server,
            RetryPolicy = new RetryPolicy { Delay = _ => TimeSpan.FromMilliseconds(50) },
            GoalErrorBackoff = _ => TimeSpan.FromMilliseconds(50),
        };
    }

    private void Run(Func<AgentHost, Task> body, PermissionPreset preset = PermissionPreset.WorkspaceWrite) => UiThread.Run(async () =>
    {
        Directory.CreateDirectory(Project);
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

    private static List<string> Notes(SessionVM vm) =>
        vm.Entries.OfType<MessageEntryVM>().Where(m => m.Role is MessageRole.Notice or MessageRole.Error).Select(m => m.Text).ToList();

    private static string Json(object value) => JsonSerializer.Serialize(value);

    private static bool IsSubagent(SeenRequest request) => request.System.StartsWith("You are a focused subagent", StringComparison.Ordinal);

    private static bool AsksForThePicture(SeenRequest request) =>
        request.Fresh && request.LastUser.StartsWith(Compaction.PictureOpener, StringComparison.Ordinal);

    /// <summary>A goal that writes <paramref name="file"/> in its first round and is done in its second.</summary>
    private void ScriptAGoalThatWrites(string file)
    {
        _server.Reset((request, _) =>
        {
            if (!request.Messages.Any(m => m.Role == "tool"))
                return new FakeReply.ToolCall("write_file", Json(new { file_path = Path.Combine(Project, file), content = "<h1>Hi</h1>" }));
            return new FakeReply.ToolCall("goal_complete", """{"summary":"Built it."}""");
        });
    }

    private static byte[] Png(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        new Random(3).NextBytes(pixels);
        for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private async Task<SessionVM> FinishAGoalWithAPage(AgentHost host)
    {
        ScriptAGoalThatWrites("index.html");
        var vm = host.NewSession(Project);
        host.Send("/goal build the landing page", vm.Id);
        await WaitUntil("the offer", () => !vm.Running && vm.ScreenshotOffer is not null);
        return vm;
    }

    // MARK: - The offer

    [Fact]
    public void AFinishedGoalThatChangedAPageOffersAScreenshot() => Run(async host =>
    {
        var vm = await FinishAGoalWithAPage(host);
        Assert.Equal("build the landing page", vm.ScreenshotOffer!.Goal);
        Assert.Equal("The agent changed index.html.", vm.ScreenshotOffer.Line);
    });

    [Fact]
    public void AGoalWithNothingToShowGetsNoOffer() => Run(async host =>
    {
        ScriptAGoalThatWrites("queue.go");
        var vm = host.NewSession(Project);
        host.Send("/goal speed up the queue", vm.Id);
        await WaitUntil("the goal", () => !vm.Running && Notes(vm).Any(n => n.StartsWith("✅ Goal complete", StringComparison.Ordinal)));
        await Task.Delay(300);
        Assert.Null(vm.ScreenshotOffer);
    });

    /// <summary>Vision for macOS 0.26: an ordinary message that changed something to see gets the offer too (the screen here needs a
    /// yes, so it isn't shown by itself); one that only talked doesn't.</summary>
    [Fact]
    public void APlainTurnThatChangedAPageOffersOneToo() => Run(async host =>
    {
        _server.Reset((request, _) => request.Messages.Any(m => m.Role == "tool")
            ? new FakeReply.Text("Wrote the page.")
            : new FakeReply.ToolCall("write_file", Json(new { file_path = Path.Combine(Project, "index.html"), content = "<p>x</p>" })));
        var vm = host.NewSession(Project);
        host.Send("write the page", vm.Id);
        await WaitUntil("the offer", () => !vm.Running && vm.ScreenshotOffer is not null);
        Assert.Equal("write the page", vm.ScreenshotOffer!.Goal);
        Assert.Equal("The agent changed index.html.", vm.ScreenshotOffer.Line);
        Assert.Equal("Take Screenshot", vm.ScreenshotOffer.Button);

        _server.Reset((_, _) => new FakeReply.Text("It is a page that says x."));
        host.Send("what does it say?", vm.Id);
        await WaitUntil("the reply", () => !vm.Running && vm.Entries.OfType<MessageEntryVM>().Any(m => m.Text == "It is a page that says x."));
        await Task.Delay(300);
        Assert.Null(vm.ScreenshotOffer);
    });

    [Fact]
    public void TheSettingTurnsTheOfferOff() => Run(async host =>
    {
        // (The old switch, as an older build sets it: Off here.)
        host.Config.OffersGoalScreenshots = false;
        Assert.Equal(WorkPictures.Off, host.Config.WorkPictures);
        ScriptAGoalThatWrites("index.html");
        var vm = host.NewSession(Project);
        host.Send("/goal build the landing page", vm.Id);
        await WaitUntil("the goal", () => !vm.Running && Notes(vm).Any(n => n.StartsWith("✅ Goal complete", StringComparison.Ordinal)));
        await Task.Delay(300);
        Assert.Null(vm.ScreenshotOffer);
    });

    [Fact]
    public void NotNowAndTheNextMessageDropTheOffer() => Run(async host =>
    {
        var vm = await FinishAGoalWithAPage(host);
        host.DismissScreenshotOffer(vm);
        Assert.Null(vm.ScreenshotOffer);

        var again = await FinishAGoalWithAPage(host);
        _server.Reset((_, _) => new FakeReply.Text("Sure."));
        host.Send("thanks", again.Id);
        await WaitUntil("the reply", () => !again.Running && again.Entries.OfType<MessageEntryVM>().Any(m => m.Text == "Sure."));
        Assert.Null(again.ScreenshotOffer);
    });

    [Fact]
    public void ATaskListTaskOffersOneInItsChat() => Run(async host =>
    {
        ScriptAGoalThatWrites("page.html");
        var chat = host.NewSession(Project);
        host.QueueAdd(chat.Id, "Say hello on the front page");
        host.StartQueue(chat.Id);
        await WaitUntil("the task list", () => !host.QueueRunning && !chat.Running);
        await WaitUntil("the offer", () => chat.ScreenshotOffer is not null);
        Assert.Equal("The agent changed page.html.", chat.ScreenshotOffer!.Line);
    }, PermissionPreset.FullAccess);

    [Fact]
    public void AResumedGoalCountsWhatItDidBeforeItWasStopped() => Run(async host =>
    {
        var never = new TaskCompletionSource();
        _server.Reset((request, _) => request.Messages.Any(m => m.Role == "tool")
            ? new FakeReply.Gated(never.Task, "too late")
            : new FakeReply.ToolCall("write_file", Json(new { file_path = Path.Combine(Project, "index.html"), content = "<h1>Hi</h1>" })));
        var vm = host.NewSession(Project);
        host.Send("/goal say hello on the front page", vm.Id);
        await WaitUntil("the page", () => _server.Seen.Count >= 2 && vm.EditRecords.Count > 0);
        host.StopSession(vm.Id);
        await WaitUntil("the stop", () => !vm.Running);
        await Task.Delay(300);
        Assert.Null(vm.ScreenshotOffer); // not finished yet

        _server.Reset((_, _) => new FakeReply.ToolCall("goal_complete", """{"summary":"It was all there already."}"""));
        host.Send("/goal-resume", vm.Id);
        await WaitUntil("the offer", () => !vm.Running && vm.ScreenshotOffer is not null);
        Assert.Equal("The agent changed index.html.", vm.ScreenshotOffer!.Line);
    });

    /// <summary>A goal that writes the page and starts a background agent, which reports <paramref name="report"/> after a second,
    /// and is then done. The chat carrying on with the report answers <paramref name="noted"/> (after <paramref name="noting"/>).</summary>
    private void ScriptAGoalWithABackgroundAgent(string noted, TimeSpan noting = default, Func<SeenRequest, FakeReply?>? first = null)
    {
        _server.Reset((request, _) =>
        {
            if (IsSubagent(request)) return new FakeReply.Slow(TimeSpan.FromSeconds(1), "Three places.");
            if (first?.Invoke(request) is { } reply) return reply;
            if (request.LastUser.Contains("Your background agents finished")) return new FakeReply.Slow(noting, noted);
            return request.Messages.Count(m => m.Role == "tool") switch
            {
                0 => new FakeReply.ToolCall("write_file", Json(new { file_path = Path.Combine(Project, "index.html"), content = "<h1>Hi</h1>" })),
                1 => new FakeReply.ToolCall("agent", """{"description":"look","prompt":"Look around","run_in_background":true}"""),
                _ => new FakeReply.ToolCall("goal_complete", """{"summary":"Built it."}"""),
            };
        });
    }

    [Fact]
    public void TheOfferOutlivesTheChatCarryingOnByItself() => Run(async host =>
    {
        ScriptAGoalWithABackgroundAgent("Noted the three places.");
        var began = DateTimeOffset.Now;
        var vm = host.NewSession(Project);
        host.Send("/goal say hello on the front page", vm.Id);
        await WaitUntil("the chat to carry on", () => !vm.Running && vm.Entries.OfType<MessageEntryVM>().Any(m => m.Text == "Noted the three places."));
        await WaitUntil("the offer", () => vm.ScreenshotOffer is not null);

        // Also when it is worked out only after the chat has begun to carry on.
        var goalRun = vm.RunGeneration - 1;
        host.DismissScreenshotOffer(vm);
        host.OfferGoalScreenshot(vm, "say hello on the front page", began, goalRun);
        await WaitUntil("the late offer", () => vm.ScreenshotOffer is not null);

        // Once the user has asked for something else it has passed.
        _server.Reset((_, _) => new FakeReply.Text("Sure."));
        host.Send("thanks, now the footer", vm.Id);
        await WaitUntil("the reply", () => !vm.Running && vm.Entries.OfType<MessageEntryVM>().Any(m => m.Text == "Sure."));
        Assert.Null(vm.ScreenshotOffer);
        host.OfferGoalScreenshot(vm, "say hello on the front page", began, goalRun);
        await Task.Delay(300);
        Assert.Null(vm.ScreenshotOffer);
    }, PermissionPreset.FullAccess);

    [Fact]
    public void AMessageSentWhileTheChatCarriesOnByItselfDropsTheOffer() => Run(async host =>
    {
        ScriptAGoalWithABackgroundAgent("Noted the three places.", TimeSpan.FromSeconds(2),
            first: request => request.AllUserText.Contains("now the footer") ? new FakeReply.Text("The footer too.") : null);
        var began = DateTimeOffset.Now;
        var vm = host.NewSession(Project);
        host.Send("/goal say hello on the front page", vm.Id);
        await WaitUntil("the chat to carry on", () => vm.Running && vm.ScreenshotOffer is not null
            && _server.Seen.Any(r => r.Fresh && r.LastUser.Contains("Your background agents finished")));
        var goalRun = vm.RunGeneration - 1;
        Assert.NotNull(host.Steer(vm.Id, "thanks, now the footer"));
        Assert.Null(vm.ScreenshotOffer);
        await WaitUntil("the reply", () => !vm.Running && vm.Entries.OfType<MessageEntryVM>().Any(m => m.Text == "The footer too."));
        Assert.Null(vm.ScreenshotOffer);
        // Nor when it is worked out only now.
        host.OfferGoalScreenshot(vm, "say hello on the front page", began, goalRun);
        await Task.Delay(300);
        Assert.Null(vm.ScreenshotOffer);
    }, PermissionPreset.FullAccess);

    [Fact]
    public void CompactingKeepsTheOffer() => Run(async host =>
    {
        var vm = await FinishAGoalWithAPage(host);
        _server.Reset((_, _) => new FakeReply.Text("The front page says hello."));
        host.Send("/compact", vm.Id);
        // (There may be too little to fold yet, which it says.)
        await WaitUntil("the end of it", () => !vm.Running && Notes(vm).Any(n => n.Contains("ompact", StringComparison.Ordinal)));
        Assert.Equal("The agent changed index.html.", vm.ScreenshotOffer?.Line);
    });

    [Fact]
    public void ForceStopDropsALateOffer() => Run(async host =>
    {
        var never = new TaskCompletionSource();
        _server.Reset((request, _) => request.Messages.Any(m => m.Role == "tool")
            ? new FakeReply.Gated(never.Task, "too late")
            : new FakeReply.ToolCall("write_file", Json(new { file_path = Path.Combine(Project, "index.html"), content = "<h1>Hi</h1>" })));
        var began = DateTimeOffset.Now;
        var vm = host.NewSession(Project);
        host.Send("/goal say hello on the front page", vm.Id);
        await WaitUntil("the page", () => _server.Seen.Count >= 2 && vm.EditRecords.Count > 0);
        var letGo = vm.RunGeneration;
        host.ForceStopSession(vm.Id);
        Assert.False(vm.Running);
        host.OfferGoalScreenshot(vm, "say hello on the front page", began, letGo);
        await Task.Delay(300);
        Assert.Null(vm.ScreenshotOffer);
        // (Only because of the run it is for: the page itself is something to offer.)
        host.OfferGoalScreenshot(vm, "say hello on the front page", began, vm.RunGeneration);
        await WaitUntil("the offer", () => vm.ScreenshotOffer is not null);
    });

    // MARK: - Taking it

    [Fact]
    public void StoppingTheRunKeepsTheOfferAndTakesBackScreenAccess() => Run(async host =>
    {
        var vm = await FinishAGoalWithAPage(host);
        var never = new TaskCompletionSource();
        _server.Reset((_, _) => new FakeReply.Gated(never.Task, "too late"));
        Assert.False(host.MayObserve(vm.Id));
        Assert.NotNull(host.TakeGoalScreenshot(vm));
        await WaitUntil("the request", () => _server.Seen.Count > 0);
        Assert.True(host.MayObserve(vm.Id)); // lent for this run
        host.StopSession(vm.Id);
        await WaitUntil("the stop", () => !vm.Running && vm.ScreenshotOffer is not null);
        Assert.False(host.MayObserve(vm.Id));
        // The chat already says it was stopped.
        Assert.DoesNotContain(Notes(vm), n => n.Contains("No picture was taken", StringComparison.Ordinal));
        Assert.Empty(vm.Entries.OfType<ShotsEntryVM>());
    });

    [Fact]
    public void TakeScreenshotShowsThePictureInTheChatAndKeepsItWithTheChat() => Run(async host =>
    {
        var vm = await FinishAGoalWithAPage(host);
        var picture = Path.Combine(Project, "page.png");
        await File.WriteAllBytesAsync(picture, Png(64, 48));
        _server.Reset((request, _) => AsksForThePicture(request)
            ? new FakeReply.ToolCall("view_image", Json(new { file_path = picture }))
            : new FakeReply.Text("The page shows a big Hi."));

        // Under Workspace Write, looking at the screen asks — but the click is the yes, for this one turn.
        Assert.NotNull(host.TakeGoalScreenshot(vm));
        Assert.Null(vm.ScreenshotOffer); // taken up
        await WaitUntil("the pictures", () => !vm.Running && vm.Entries.OfType<ShotsEntryVM>().Any());
        Assert.Empty(vm.PendingGates);

        var card = Assert.Single(vm.Entries.OfType<ShotsEntryVM>());
        Assert.Equal("Screenshot of page.png", card.Title); // what it is of (Vision for macOS 0.26)
        Assert.Equal("page.png", card.Shots.Subject);
        Assert.Equal("build the landing page", card.Goal);
        var shown = Assert.Single(card.Pictures);
        Assert.Equal("Finished work", shown.Name);
        Assert.True(File.Exists(shown.Path), shown.Path);
        Assert.Equal(await File.ReadAllBytesAsync(picture), await File.ReadAllBytesAsync(shown.Path!)); // as it was captured
        Assert.Contains(vm.Entries.OfType<MessageEntryVM>(), m => m.IsUser && m.Text == GoalScreenshot.Prompt);
        // The request names only what this chat has: its screen tools, not the browser's.
        var asked = _server.Seen.First(AsksForThePicture).LastUser;
        Assert.Contains("FINISHED GOAL: build the landing page", asked);
        Assert.DoesNotContain("browser_screenshot", asked);

        // Kept with the chat: read back after a relaunch, the card is still there.
        host.Log.Flush(wait: true);
        var rows = host.Log.LoadItems(vm.Id);
        Assert.Contains(rows, r => r.Kind == "shots");
        var replayed = Assert.Single(host.ReplayEntries(rows, vm.Id).OfType<ShotsEntryVM>());
        Assert.Equal(shown.Path, Assert.Single(replayed.Pictures).Path);

        // The yes was lent: the next look at the screen asks again. (A picture file in the project needs no yes since Vision for macOS
        // 0.26: the screen does.)
        Assert.False(host.MayObserve(vm.Id));
        _server.Reset((request, _) => request.Fresh
            ? new FakeReply.ToolCall("screenshot", "{}")
            : new FakeReply.Text("Looked."));
        host.Send("look at it again", vm.Id);
        await WaitUntil("the question", () => vm.PendingGates.Count == 1);
        host.AnswerGate(vm.Id, vm.PendingGates[0].Id, false);
        await WaitUntil("the turn", () => !vm.Running);
    });

    /// <summary>A one-second clip of a square crossing a 320×200 picture, drawn with the writer that records the screen; null when this
    /// PC can't write one (no Media Foundation).</summary>
    private static string? DrawnClip(string file)
    {
        try
        {
            using var writer = new Vision.Windows.ClipWriter(file, 320, 200);
            for (var frame = 0; frame < Vision.Windows.ClipWriter.FramesPerSecond; frame++)
            {
                var pixels = new byte[320 * 200 * 4];
                for (var i = 0; i < pixels.Length; i += 4)
                {
                    var column = i / 4 % 320;
                    var row = i / 4 / 320;
                    var lit = column >= frame * 8 && column < frame * 8 + 40 && row is >= 40 and < 80;
                    pixels[i] = pixels[i + 1] = pixels[i + 2] = lit ? (byte)240 : (byte)40;
                    pixels[i + 3] = 255;
                }
                writer.Add(pixels, TimeSpan.FromSeconds(frame / (double)Vision.Windows.ClipWriter.FramesPerSecond));
            }
            writer.Finish(TimeSpan.FromSeconds(1));
            return file;
        }
        catch (Vision.Windows.ClipException)
        {
            return null;
        }
    }

    /// <summary>A result that moves: the agent shows it with a video, which the card plays, also after a relaunch. The call's own card
    /// plays it too: the same clip, from where the chat's takes are kept (WorkFiles), which can be cleared out without the finished work
    /// losing its video. (Vision for macOS 0.26, 5c4f17b and 67aff68.)</summary>
    [Fact]
    public void AClipOfTheResultIsShownAndKept() => Run(async host =>
    {
        var video = Path.Combine(Project, "demo.mp4");
        if (DrawnClip(video) is null) return; // this PC can't make one
        var vm = await FinishAGoalWithAPage(host);
        _server.Reset((request, _) => request.Messages.Any(m => (m.Content ?? "").Contains("Loaded demo.mp4", StringComparison.Ordinal))
            ? new FakeReply.Text("The hello slides in.")
            : new FakeReply.ToolCall("record_video", """{"file":"demo.mp4"}"""));
        Assert.NotNull(host.TakeGoalScreenshot(vm));
        await WaitUntil("the clip", () => !vm.Running && vm.Entries[^1] is ShotsEntryVM);

        var card = Assert.IsType<ShotsEntryVM>(vm.Entries[^1]);
        Assert.Equal(["demo.mp4"], card.Shots.Pictures.Select(p => p.Name)); // the clip, not the frames the model was given of it
        Assert.Equal([true], card.Shots.Pictures.Select(p => p.IsClip));
        Assert.Equal("Video of demo.mp4", card.Title);
        var shown = Assert.Single(card.Pictures);
        Assert.True(shown.IsClip);
        Assert.Equal(await File.ReadAllBytesAsync(video), await File.ReadAllBytesAsync(shown.Path!));
        Assert.NotEqual(video, shown.Path); // the chat has a copy of its own
        var call = vm.Entries.OfType<ToolEntryVM>().Last(t => t.Name == RecordVideo.ToolName);
        Assert.Equal(["demo.mp4"], call.Clips.Select(c => c.Name));
        var take = call.Clips[0].Path!;
        Assert.Equal(await File.ReadAllBytesAsync(video), await File.ReadAllBytesAsync(take));
        Assert.NotEqual(take, shown.Path);
        Assert.Empty(call.Images);

        // After a relaunch both still play.
        host.Log.Flush(wait: true);
        var again = MakeHost();
        var reopened = again.Sessions.Single(s => s.Id == vm.Id);
        again.Hydrate(reopened);
        var kept = Assert.Single(reopened.Entries.OfType<ShotsEntryVM>());
        Assert.Equal(card.Shots.Pictures, kept.Shots.Pictures);
        Assert.Equal(shown.Path, Assert.Single(kept.Pictures).Path);
        Assert.Equal(take, reopened.Entries.OfType<ToolEntryVM>().Last(t => t.Name == RecordVideo.ToolName).Clips.Single().Path);
        again.StopAll();
    });

    [Fact]
    public void NoPictureTakenOffersAgain() => Run(async host =>
    {
        var vm = await FinishAGoalWithAPage(host);
        _server.Reset((_, _) => new FakeReply.Text("There is nothing to show."));
        Assert.NotNull(host.TakeGoalScreenshot(vm));
        await WaitUntil("the offer back", () => !vm.Running && vm.ScreenshotOffer is not null);
        Assert.Contains("No picture was taken. **Take Screenshot** tries again.", Notes(vm));
        Assert.Empty(vm.Entries.OfType<ShotsEntryVM>());
    });

    [Fact]
    public void TheScreenshotsPromptSentAgainTakesTheScreenshot() => Run(async host =>
    {
        var vm = await FinishAGoalWithAPage(host);
        _server.Reset((request, _) => new FakeReply.Text(AsksForThePicture(request) ? "Could not start it." : "?"));
        host.Send(GoalScreenshot.Prompt, vm.Id);
        await WaitUntil("the run", () => !vm.Running && _server.Seen.Any(AsksForThePicture));
        Assert.DoesNotContain(_server.Seen, r => r.Fresh && r.LastUser == GoalScreenshot.Prompt); // not the bare words
    });

    // MARK: - A page made after the goal

    [Fact]
    public void APageABackgroundAgentMakesAfterTheGoalIsOfferedThen() => Run(async host =>
    {
        // (In a build-output folder, which the look for files a command made passes over: only the agent's own report of it
        // counts, and that comes when it ends.)
        Directory.CreateDirectory(Path.Combine(Project, "out"));
        var page = Path.Combine(Project, "out", "late.html");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.Reset((request, _) =>
        {
            if (IsSubagent(request))
            {
                if (!request.Messages.Any(m => m.Role == "tool"))
                    return new FakeReply.ToolCall("write_file", Json(new { file_path = page, content = "<h1>Late</h1>" }));
                return new FakeReply.Gated(release.Task, "Made the page.");
            }
            if (request.LastUser.Contains("Your background agents finished")) return new FakeReply.Text("The page is in.");
            if (!request.Messages.Any(m => m.Role == "tool"))
                return new FakeReply.ToolCall("agent", """{"description":"page","prompt":"make the page","run_in_background":true}""");
            return new FakeReply.ToolCall("goal_complete", """{"summary":"Started the page."}""");
        });
        var vm = host.NewSession(Project);
        host.Send("/goal make a late page", vm.Id);
        await WaitUntil("the goal", () => !vm.Running && Notes(vm).Any(n => n.StartsWith("✅ Goal complete", StringComparison.Ordinal)));
        await Task.Delay(200);
        Assert.Null(vm.ScreenshotOffer); // nothing to see yet

        release.SetResult();
        await WaitUntil("the offer", () => vm.ScreenshotOffer is not null && !vm.Running);
        Assert.Equal("The agent changed late.html.", vm.ScreenshotOffer!.Line);
        // What the background agent changed shows like the chat's own changes.
        Assert.Contains(vm.ChangedFiles, f => string.Equals(f.Path, page, StringComparison.OrdinalIgnoreCase));
    });

    // MARK: - Pieces

    [Fact]
    public void ThePicturesOfARowAreReadBackOrLeftOut()
    {
        var shots = new WorkShots("ship it", [new ShotPicture("finished-work.png", "images/abc/finished-work.png")]);
        Assert.Equal(shots.Pictures, WorkShots.FromStored("ship it", shots.Stored)!.Pictures);
        Assert.Null(WorkShots.FromStored("x", null));
        Assert.Null(WorkShots.FromStored("x", "[]"));
        Assert.Null(WorkShots.FromStored("x", "not json"));
        // A kind this build doesn't know (a later build's) is left out; a clip is read back, with what the card is of.
        Assert.Null(WorkShots.FromStored("x", """[{"name":"a.mp4","path":"clips/a.mp4","kind":"video"}]"""));
        var clip = WorkShots.FromStored("x", """[{"name":"a.mp4","path":"clips/a.mp4","kind":"clip"}]""", "localhost:3000");
        Assert.True(Assert.Single(clip!.Pictures).IsClip);
        Assert.Equal("localhost:3000", clip.Subject);
        Assert.Equal("Video of localhost:3000", ShotsEntryVM.TitleFor(0, 1, clip.What));
        Assert.Equal("Screenshots and video of the finished work", ShotsEntryVM.TitleFor(2, 1, "the finished work"));
        Assert.Equal("Videos of chart.png", ShotsEntryVM.TitleFor(0, 2, "chart.png"));
    }

    [Fact]
    public void TheClickedPictureOpensInAWindowOfItsOwnAtTheSizeItFits() => UiThread.Run(() =>
    {
        // What a click on the card's picture opens (ChatView.GoalScreenshot.cs → ImageViewerWindow.Show), not shown here.
        var path = Path.Combine(_dir, "finished-work.png");
        File.WriteAllBytes(path, Png(1200, 700));
        var window = ImageViewerWindow.For(path, "Finished work");
        Assert.NotNull(window);
        var fit = ImageFit.For(new System.Windows.Size(1200, 700),
            new System.Windows.Size(System.Windows.SystemParameters.WorkArea.Width, System.Windows.SystemParameters.WorkArea.Height));
        Assert.Equal(fit.Size.Width, window!.Width);
        Assert.Equal(fit.Size.Height, window.Height);
        Assert.Equal("Finished work", window.Title);
        window.Close();
        // A file that isn't a picture (or is gone) opens nothing.
        File.WriteAllText(path, "not a picture");
        Assert.Null(ImageViewerWindow.For(path, "Finished work"));
        Assert.Null(ImageViewerWindow.For(Path.Combine(_dir, "gone.png"), "Finished work"));
        return Task.CompletedTask;
    });

    [Fact]
    public void TheEnlargedPictureOpensAsLargeAsThePictureAndTheScreenAllow()
    {
        var screen = new System.Windows.Size(1920, 1040);
        // A picture that fits opens at its own size, plus what the buttons take.
        var fits = ImageFit.For(new System.Windows.Size(1200, 700), screen);
        Assert.Equal(1200 + ImageFit.Chrome.Width, fits.Size.Width);
        Assert.Equal(700 + ImageFit.Chrome.Height, fits.Size.Height);
        Assert.False(fits.Scrolls);
        // A small one opens at the usual size, not the smallest a window allows.
        Assert.Equal(ImageFit.Usual, ImageFit.For(new System.Windows.Size(200, 100), screen).Size);
        // A huge one as large as the screen has room for.
        var huge = ImageFit.For(new System.Windows.Size(3840, 2160), screen);
        Assert.True(huge.Size.Width <= screen.Width * 0.9 + 0.5 && huge.Size.Height <= screen.Height * 0.85 + 0.5);
        // A full-length page scrolls; a phone's tall screen is looked at whole.
        Assert.True(ImageFit.For(new System.Windows.Size(1280, 9000), screen).Scrolls);
        Assert.False(ImageFit.For(new System.Windows.Size(1170, 2532), screen).Scrolls);
    }
}
