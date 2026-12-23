using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Vision.Core.Tests;

/// <summary>What record_video plays while it records: reading the list, and the timeline it becomes. Ported from ClipTests.swift
/// (ClipScriptTests, ClipPlayerTests) in Vision for macOS 0.26, with Windows' virtual keys.</summary>
public sealed class ClipScriptTests
{
    /// <summary>A keyboard of a few keys: letters by their virtual-key code, and a combo with Ctrl.</summary>
    internal static ClipScript.Press? Keys(string name) => name.Trim().ToLowerInvariant() switch
    {
        "w" => new ClipScript.Press(0x57),
        "d" => new ClipScript.Press(0x44),
        "space" => new ClipScript.Press(0x20),
        "left" => new ClipScript.Press(0x25),
        "right" => new ClipScript.Press(0x27),
        "ctrl+s" => new ClipScript.Press(0x53, Ctrl: true),
        _ => null,
    };

    private static ClipScript Script(string json)
    {
        var (script, problem) = ClipScript.Parse(JsonNode.Parse(json));
        Assert.Null(problem);
        return script!;
    }

    private static string? Problem(string json) => ClipScript.Parse(JsonValue.Create(json)).Problem;

    [Fact]
    public void TheListTheToolAsksFor()
    {
        var read = Script("""[{"at":0.5,"key":"w","hold":2},{"at":1,"key":"space"},{"at":3,"x":400,"y":300}]""");
        Assert.Equal(new ClipScript.Item(0.5, 2, new ClipScript.What.Keys(["w"])), read.Items[0]);
        Assert.Equal(new ClipScript.Item(1, ClipScript.TapHold, new ClipScript.What.Keys(["space"])), read.Items[1]);
        Assert.Equal(new ClipScript.Item(3, ClipScript.TapHold, new ClipScript.What.Click(new ClipScript.Spot(400, 300, ClipScript.Coordinates.Screen), ClipScript.Button.Left, 1)), read.Items[2]);
        Assert.True(read.HasKeys);
        Assert.True(read.HasMouse);
        Assert.Equal(3 + ClipScript.TapHold, read.End, 3);
        Assert.Equal("w held 2 s at 0.5 s, space at 1 s, click (400,300) at 3 s", read.Line);
    }

    [Fact]
    public void NothingToPlay()
    {
        foreach (var raw in new JsonNode?[] { null, new JsonArray(), JsonValue.Create(""), JsonValue.Create("[]") })
        {
            var (script, problem) = ClipScript.Parse(raw);
            Assert.Null(problem);
            Assert.True(script!.IsEmpty);
        }
    }

    /// <summary>What small models write instead of what they were asked for.</summary>
    [Fact]
    public void OtherWaysOfWritingIt()
    {
        Assert.Equal([new ClipScript.Item(ClipScript.Lead, ClipScript.TapHold, new ClipScript.What.Keys(["w"]))], Script("""{"key":"w"}""").Items);
        var names = Script("""["left","right"]""");
        Assert.Equal([new ClipScript.What.Keys(["left"]), new ClipScript.What.Keys(["right"])], names.Items.Select(i => i.What));
        Assert.True(names.Items[1].At > names.Items[0].End); // one after the other when no times are given
        Assert.Equal([new ClipScript.What.Keys(["space"])], ClipScript.Parse(JsonValue.Create("space")).Script!.Items.Select(i => i.What));

        Assert.Equal([new ClipScript.Item(1.5, 0.5, new ClipScript.What.Keys(["w"]))], Script("""[{"time":"1.5s","press":"w","duration_ms":500}]""").Items);
        Assert.Equal([new ClipScript.Item(2, 0.25, new ClipScript.What.Keys(["w", "d"]))], Script("""[{"at":"2","keys":["w","d"],"hold":"250ms"}]""").Items);
        Assert.Equal([new ClipScript.What.Keys(["space"])], Script("""[{"at":1,"key":" "}]""").Items.Select(i => i.What));
        Assert.Equal([new ClipScript.What.Click(new ClipScript.Spot(10, 20, ClipScript.Coordinates.Picture), ClipScript.Button.Right, 2)],
                     Script("""[{"at":1,"click":[10,20],"clicks":2,"button":"right","coordinates":"picture"}]""").Items.Select(i => i.What));
        Assert.Equal([new ClipScript.Item(1, ClipScript.DragSeconds, new ClipScript.What.Drag(new ClipScript.Spot(1, 2, ClipScript.Coordinates.Screen),
                         new ClipScript.Spot(30, 40, ClipScript.Coordinates.Screen), ClipScript.Button.Left))],
                     Script("""[{"at":1,"from":{"x":1,"y":2},"to":"30, 40"}]""").Items);
    }

    [Fact]
    public void WhatCantBePlayedIsSaid()
    {
        Assert.StartsWith("action 1 needs a key, or x and y", Problem("""[{"at":1}]"""));
        Assert.StartsWith("can't read action 2", Problem("""[{"key":"w"},7]"""));
        Assert.Contains("at most 20 s", Problem("""[{"at":25,"key":"w"}]"""));
        Assert.Contains("coordinates must be", Problem("""[{"x":1,"y":2,"coordinates":"moon"}]"""));
        Assert.Contains("can't read actions", Problem("[{"));
        // A hold never runs past the longest clip.
        Assert.Equal(20, Script("""[{"at":19,"key":"w","hold":30}]""").Items[0].End, 3);
    }

    [Fact]
    public void KeysAndCombos()
    {
        Assert.Single(ClipScript.Presses("ctrl+s", Keys).Presses!); // a shortcut is one press
        Assert.True(ClipScript.Presses("ctrl+s", Keys).Presses![0].Ctrl);
        Assert.Equal([Keys("w")!, Keys("d")!], ClipScript.Presses("w+d", Keys).Presses!); // two letters are held together
        Assert.True(ClipScript.Presses("shift", Keys).Presses![0].IsModifier);
        Assert.True(ClipScript.Presses("cmd", Keys).Presses![0].Ctrl); // Ctrl is the Windows counterpart of the Mac's Command
        Assert.Null(ClipScript.Presses("bogus", Keys).Presses);
        Assert.Contains("unknown key 'w+bogus'", ClipScript.Presses("w+bogus", Keys).Problem);
    }

    private static (double, double)? At(ClipScript.Spot spot, out string? problem)
    {
        problem = null;
        return (spot.X, spot.Y);
    }

    [Fact]
    public void TheTimelineOverlaps()
    {
        var read = Script("""[{"at":0.5,"key":"w","hold":2},{"at":1,"key":"space"}]""");
        var (cues, problem) = read.Cues(At, Keys);
        Assert.Null(problem);
        var w = Keys("w")!;
        var space = Keys("space")!;
        Assert.Equal([new ClipScript.Event.KeyDown(w), new ClipScript.Event.KeyDown(space), new ClipScript.Event.KeyUp(space), new ClipScript.Event.KeyUp(w)],
                     cues!.Select(c => c.Event)); // a jump inside the run
        Assert.Equal(cues!.Select(c => c.At).Order(), cues!.Select(c => c.At));
        Assert.Equal(2.5, cues![^1].At, 3);
    }

    [Fact]
    public void ADragMovesAllTheWay()
    {
        var (cues, _) = Script("""[{"at":1,"x":0,"y":0,"to_x":100,"to_y":50}]""").Cues(At, Keys);
        Assert.Equal(new ClipScript.Event.MouseMove(0, 0), cues![0].Event);
        Assert.Equal(new ClipScript.Event.MouseDown(0, 0, ClipScript.Button.Left, 1), cues[1].Event);
        Assert.Equal(new ClipScript.Event.MouseUp(100, 50, ClipScript.Button.Left, 1), cues[^1].Event);
        Assert.True(cues.Count > 10); // with a hand's steps in between
    }

    [Fact]
    public void APlaceThatIsNotThereStopsItAll()
    {
        var (cues, problem) = Script("""[{"key":"w"},{"x":1,"y":2}]""").Cues((ClipScript.Spot _, out string? why) =>
        {
            why = "outside";
            return null;
        }, Keys);
        Assert.Null(cues);
        Assert.Equal("outside", problem);
    }

    // MARK: Playing it

    private static IReadOnlyList<ClipScript.Cue> Cues(string json) => Script(json).Cues(At, Keys).Cues!;

    private static string Name(ClipScript.Event e) => e switch
    {
        ClipScript.Event.KeyDown down => $"down {down.Press.Code}",
        ClipScript.Event.KeyUp up => $"up {up.Press.Code}",
        ClipScript.Event.MouseMove => "move",
        ClipScript.Event.MouseDown => "press",
        ClipScript.Event.MouseDrag => "drag",
        _ => "release",
    };

    private static async Task<(ClipScript.Report Report, List<string> Posted)> PlayAsync(string json, Func<List<string>, bool>? inFront = null,
                                                                                         Func<List<string>, bool>? recording = null, bool flags = false)
    {
        var posted = new List<string>();
        var clock = Stopwatch.StartNew();
        var report = await ClipScript.PlayAsync(Cues(json), () => clock.Elapsed,
            () =>
            {
                lock (posted) return inFront?.Invoke(posted) ?? true;
            },
            () =>
            {
                lock (posted) return recording?.Invoke(posted) ?? true;
            },
            (e, held) =>
            {
                lock (posted) posted.Add(flags ? $"{Name(e)} {held?.Shift == true}" : Name(e));
            }, default);
        return (report, posted);
    }

    [Fact]
    public async Task EverythingIsPlayedInOrder()
    {
        var (report, posted) = await PlayAsync("""[{"at":0,"key":"w","hold":0.1},{"at":0.03,"key":"space","hold":0.03}]""");
        Assert.Null(report.Stopped);
        Assert.Equal(["down 87", "down 32", "up 32", "up 87"], posted);
    }

    [Fact]
    public async Task AHeldModifierIsPartOfTheKeysAfterIt()
    {
        var (_, posted) = await PlayAsync("""[{"at":0,"key":"shift","hold":0.1},{"at":0.03,"key":"w","hold":0.03}]""", flags: true);
        Assert.Equal(["down 16 True", "down 87 True", "up 87 True", "up 16 False"], posted);
    }

    /// <summary>The user switched to another app: nothing more is typed, and nothing stays held down.</summary>
    [Fact]
    public async Task ItStopsWhenAnotherAppComesToTheFront()
    {
        var (report, posted) = await PlayAsync("""[{"at":0,"key":"w","hold":0.2},{"at":0.05,"key":"space"},{"at":0.1,"x":1,"y":2}]""",
            inFront: posted => posted.Count == 0);
        Assert.Contains("another app came to the front", report.Stopped);
        Assert.Equal(["down 87", "up 87"], posted);
    }

    /// <summary>Nor is their pointer pulled along for the rest of a drag.</summary>
    [Fact]
    public async Task ADragStopsWhenAnotherAppComesToTheFront()
    {
        var (report, posted) = await PlayAsync("""[{"at":0,"x":0,"y":0,"to_x":50,"to_y":50,"hold":3}]""", inFront: posted => !posted.Contains("drag"));
        Assert.Contains("another app came to the front", report.Stopped);
        Assert.True(posted.Count < 100, $"{posted.Count}"); // it would have been 180 moves
        Assert.Equal("release", posted[^1]);
    }

    [Fact]
    public async Task AMouseButtonIsLetGoWhenTheRecordingEnds()
    {
        var (_, posted) = await PlayAsync("""[{"at":0,"x":0,"y":0,"to_x":50,"to_y":50,"hold":0.2}]""", recording: posted => !posted.Contains("drag"));
        Assert.Equal(["move", "press", "drag", "release"], posted);
    }
}

/// <summary>A clip as the model gets it, and what a call to record_video asks for. Ported from ClipTests.swift and RecordVideoToolTests.swift
/// (Vision for macOS 0.26).</summary>
public sealed class RecordVideoTests
{
    [Fact]
    public void TheSizeFitsTheEncoder()
    {
        static int[] Size(double width, double height)
        {
            var fitted = ClipSize.Fitted(width, height);
            return [fitted.Width, fitted.Height];
        }
        Assert.Equal([1280, 800], Size(2560, 1600)); // a high-DPI window at half its pixels
        Assert.Equal([640, 400], Size(640, 400)); // never enlarged
        Assert.Equal([590, 1280], Size(1179, 2556));
        Assert.Equal([802, 604], Size(801, 603)); // even numbers only
        Assert.Equal([1280, 64], Size(4000, 20));
        Assert.Equal([64, 64], Size(0, double.NaN));
    }

    [Fact]
    public void AClipsLengthReadsAsPeopleSayIt()
    {
        Assert.Equal("4.5 s", ClipInfo.LengthOf(4.5));
        Assert.Equal("12 s", ClipInfo.LengthOf(12.2));
        Assert.Equal("2:05", ClipInfo.LengthOf(125));
        Assert.Equal("", ClipInfo.LengthOf(double.NaN));
    }

    [Fact]
    public void TheFramesAreSpreadOverTheClip()
    {
        Assert.Equal(4, ClipFrames.FrameCount(1));
        Assert.Equal(6, ClipFrames.FrameCount(5));
        Assert.Equal(9, ClipFrames.FrameCount(20));
        var times = ClipFrames.Times(5, 6);
        Assert.Equal(0, times[0]);
        Assert.Equal(4.95, times[^1], 3);
        Assert.Equal([0.0], ClipFrames.Times(0, 6));
        Assert.Equal([0, 2], ClipFrames.PicturesAt([0, 0.1, 0.2, 0.3], [0, 0.05, 0.25]));
        Assert.Equal(0.1, ClipFrames.GifDelay(0.0));
        Assert.Equal(0.04, ClipFrames.GifDelay(0.04));
    }

    [Fact]
    public void TheFramesGoInOnePictureAsLargeAsTheyFit()
    {
        var six = ClipFrames.LayoutFor(6, 1280, 800);
        Assert.True(six.Width <= 1600 && six.Height <= 1600, $"{six.Width}×{six.Height}");
        Assert.Equal(6, Math.Min(six.Columns * six.Rows, 6));
        Assert.True(six.Columns * six.Rows >= 6);
        var small = ClipFrames.LayoutFor(4, 100, 50);
        Assert.Equal(100, small.CellWidth); // never larger than the frame itself
        Assert.True(small.Columns > 1); // the most compact way, not a long strip
    }

    private static ClipFrame Frame(double at, byte shade, int width = 160, int height = 100, int square = -1)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                var lit = square >= 0 && x >= square && x < square + 30 && y >= 30 && y < 60;
                pixels[i] = pixels[i + 1] = pixels[i + 2] = lit ? (byte)255 : shade;
                pixels[i + 3] = 255;
            }
        }
        return new ClipFrame(at, width, height, pixels);
    }

    [Fact]
    public void WhatMovedIsSaidInWords()
    {
        var still = Enumerable.Range(0, 4).Select(i => Frame(i, 40)).ToList();
        Assert.Equal([false, false, false], ClipFrames.Changes(still));
        Assert.Equal("Movement: none. All 4 frames look the same, so if something should be moving, it isn't.", ClipFrames.Movement(ClipFrames.Changes(still)));
        var ball = Enumerable.Range(0, 4).Select(i => Frame(i, 40, square: i * 40)).ToList();
        Assert.Equal("Movement: every frame differs from the one before it.", ClipFrames.Movement(ClipFrames.Changes(ball)));
        var stops = new List<ClipFrame> { Frame(0, 40, square: 0), Frame(1, 40, square: 60), Frame(2, 40, square: 60) };
        Assert.Equal("Movement: some. Nothing changed between frames 2–3; it did between the others.", ClipFrames.Movement(ClipFrames.Changes(stops)));
        Assert.Equal("", ClipFrames.Movement([]));
    }

    [Fact]
    public void TheSheetHasEveryFrameUnderItsCaption()
    {
        var frames = Enumerable.Range(0, 6).Select(i => Frame(i * 0.5, (byte)(i * 30), square: i * 20)).ToList();
        var sheet = ClipFrames.Sheet(frames);
        Assert.NotNull(sheet);
        var grid = ClipFrames.LayoutFor(6, 160, 100);
        Assert.Equal(grid.Width, sheet.Width);
        Assert.Equal(grid.Height, sheet.Height);
        Assert.Equal(sheet.Width * sheet.Height * 4, sheet.Pixels.Length);
        // The caption is written in white on the dark background.
        var caption = Enumerable.Range(0, ClipFrames.Caption).SelectMany(y => Enumerable.Range(0, 80).Select(x => sheet.Pixels[((ClipFrames.Space + y) * sheet.Width + ClipFrames.Space + x) * 4]));
        Assert.Contains((byte)255, caption);
        Assert.Null(ClipFrames.Sheet([]));
    }

    // MARK: What a call asks for

    [Fact]
    public void OnlyWhatTheChatCanRecordIsOffered()
    {
        static List<string> Offered(ToolSpec spec)
        {
            var schema = (JsonObject)JsonNode.Parse(spec.Parameters)!;
            Assert.Equal("object", (string?)schema["type"]);
            return ((JsonObject)schema["properties"]!).Select(p => p.Key).ToList();
        }
        var screen = RecordVideo.Spec(screen: true);
        Assert.Equal(["window", "area", "file", "seconds", "actions", "question"], Offered(screen));
        Assert.Equal(["file", "question"], Offered(RecordVideo.Spec(screen: false)));
        Assert.Contains("--write-movie", screen.Description);
        // The example in the description is one the tool reads.
        var start = screen.Description.IndexOf("[{", StringComparison.Ordinal);
        var end = screen.Description.IndexOf("}]", start, StringComparison.Ordinal) + 2;
        Assert.Equal(3, ClipScript.Parse(JsonValue.Create(screen.Description[start..end])).Script!.Items.Count);
    }

    [Fact]
    public void WhatACallRecords()
    {
        Assert.Equal(new RecordVideo.Source.Window("Godot"), RecordVideo.SourceOf("""{"window":"Godot","seconds":3}"""));
        Assert.Equal(new RecordVideo.Source.Area("0,0,800,600"), RecordVideo.SourceOf("""{"area":"0,0,800,600"}"""));
        Assert.Equal(new RecordVideo.Source.Device(null), RecordVideo.SourceOf("""{"device":"current"}"""));
        Assert.Equal(new RecordVideo.Source.Device(null), RecordVideo.SourceOf("""{"device":true}"""));
        Assert.Equal(new RecordVideo.Source.File("out.mp4"), RecordVideo.SourceOf("""{"file_path":"out.mp4"}"""));
        Assert.Equal(new RecordVideo.Source.File("out.mp4"), RecordVideo.SourceOf("""{"window":"","file":"out.mp4"}""")); // an empty one isn't meant
        Assert.Null(RecordVideo.SourceOf("{}"));
        Assert.Equal("Godot", Engine.Preview(new ToolCall("1", RecordVideo.ToolName, """{"window":"Godot","question":"Does it jump?"}""")));
    }

    [Fact]
    public void HowLongItRecords()
    {
        static double Seconds(string json) => RecordVideo.Seconds(json, RecordVideo.ScriptOf(json).Script!);
        Assert.Equal(5, Seconds("{}"));
        Assert.Equal(3, Seconds("""{"seconds":"3 s"}"""));
        Assert.Equal(20, Seconds("""{"seconds":60}"""));
        Assert.Equal(1, Seconds("""{"seconds":0.1}"""));
        Assert.Equal(6.5, Seconds("""{"seconds":2,"actions":[{"at":4,"key":"w","hold":2}]}"""), 3); // until the last action is over
    }

    [Fact]
    public void WhatItHasToAsk()
    {
        using var root = new TempDirectory("vision-record-access");
        var policy = new PermissionPolicy(PermissionPreset.WorkspaceWrite, root.Path);
        ComputerAccess? Access(string json, string tool = RecordVideo.ToolName) => ComputerAccessInfo.ForCall(new ToolCall("1", tool, json), policy);
        Assert.Equal(ComputerAccess.Observe, Access("""{"window":"Godot"}""")); // like a screenshot
        Assert.Equal(ComputerAccess.Observe, Access("""{"area":"0,0,8,8","actions":[]}"""));
        Assert.Equal(ComputerAccess.Control, Access("""{"window":"Godot","actions":[{"key":"w"}]}""")); // like the keyboard
        Assert.Equal(ComputerAccess.Control, Access("""{"window":"Godot","actions":"[{\"x\":1,\"y\":2}]"}""")); // also when written as text
        Assert.Null(Access("""{"file":"out.mp4"}""")); // a file in the project
        var outside = Path.Combine(Path.GetTempPath(), "elsewhere-" + Guid.NewGuid().ToString("N"), "private.mp4");
        Assert.Equal(ComputerAccess.Observe, Access($$"""{"file":{{JsonArgs.Quote(outside)}}}"""));
        Assert.Equal(ComputerAccess.Observe, Access("""{"file":"../private.mp4"}"""));
        // A picture in the project is a file like any other there.
        Assert.Null(Access("""{"file_path":"art/icon.png"}""", "view_image"));
        Assert.Equal(ComputerAccess.Observe, Access($$"""{"file_path":{{JsonArgs.Quote(Path.Combine(Path.GetTempPath(), "x-" + Guid.NewGuid().ToString("N") + ".png"))}}}""", "view_image"));
        Assert.Equal(ComputerAccess.Observe, Access("{}", "view_image"));
        Assert.Equal(ComputerAccess.Control, Access("{}", "mouse"));
        Assert.Null(Access("{}", "grep"));
    }

    [Fact]
    public void ACommandThatCapturesTheScreenAsks()
    {
        Assert.True(PermissionPolicy.LooksMutating("ffmpeg -f gdigrab -i desktop out.mp4"));
        Assert.True(PermissionPolicy.LooksMutating("powershell -c \"[System.Windows.Forms.Screen]::PrimaryScreen; $g.CopyFromScreen(0,0,0,0,$s)\""));
        Assert.True(PermissionPolicy.LooksMutating("screencapture -x shot.png"));
        Assert.False(PermissionPolicy.LooksMutating("ffmpeg -i in.avi out.mp4"));
    }

    [Fact]
    public void AKeptClipIsFoundAgainInTheResult()
    {
        var path = Path.Combine("C:", "Users", "x", "AppData", "Roaming", "Vision", "attachments", "chat", "takes", "0123456789abcdef-Godot.mp4");
        var output = $"Recorded Godot: 1.0 s, 320×200. The user can play it in the chat. {RecordVideo.KeptLine(path)}\nPlayed: w at 0.5 s.";
        var clip = RecordVideo.KeptClip(output);
        Assert.NotNull(clip);
        Assert.Equal(path, clip.Path);
        Assert.Equal("Godot.mp4", clip.Name);
        Assert.Null(RecordVideo.KeptClip("Error: nothing"));
        Assert.Null(RecordVideo.KeptClip("(Kept at /tmp/0123456789abcdef-notes.txt.)"));
    }

    [Fact]
    public void AClipIsNamedForWhatItIsOf()
    {
        Assert.Equal("Godot — Level 1- Caves.mp4", RecordVideo.ClipName("Godot — Level 1: Caves", "mp4"));
        Assert.Equal("trailer.mp4", RecordVideo.ClipName("trailer.mp4", "mp4"));
        Assert.Equal("movie.mp4", RecordVideo.ClipName("movie.avi", "mp4"));
        Assert.Equal("Clip.mp4", RecordVideo.ClipName("  ", "mp4"));
        Assert.True(RecordedClip.IsClipName("a.MP4"));
        Assert.False(RecordedClip.IsClipName("a.gif"));
    }

    [Fact]
    public void TheResultSaysWhatWasRecordedAndWhatMoved()
    {
        var script = ClipScript.Parse(JsonNode.Parse("""[{"at":0.5,"key":"w","hold":2}]""")).Script!;
        var report = RecordVideo.Report("Godot — Level 1", false, new ClipInfo(1, 320, 200), " The user can play it in the chat.", script,
                                        ["Note: something."], [false, false, false], 4);
        Assert.StartsWith("Recorded Godot — Level 1: 1.0 s, 320×200. The user can play it in the chat.", report);
        Assert.Contains("Played: w held 2 s at 0.5 s.", report);
        Assert.Contains("Note: something.", report);
        Assert.Contains("Movement: none.", report);
        Assert.EndsWith("Say what moves and whether it looks right before the next step.", report);
        Assert.StartsWith("Loaded trailer.mp4:", RecordVideo.Report("trailer.mp4", true, new ClipInfo(1, 320, 200), "", script, [], [true], 2));
        Assert.DoesNotContain("Played:", RecordVideo.Report("trailer.mp4", true, new ClipInfo(1, 320, 200), "", script, [], [true], 2));
    }
}
