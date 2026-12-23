using System.IO;
using System.Text.Json.Nodes;
using Vision.Core;
using Xunit.Abstractions;

namespace Vision.Windows.Tests;

/// <summary>Writing a clip and reading it back, with drawn frames: what records the screen feeds the same writer. (Vision for macOS's
/// ClipWriterTests, 0.26, which draw their clips the same way: the test machine may not record its screen.) A PC without Media Foundation
/// (a Windows "N" edition, a server without the feature) can't do either, and says so: these tests then only check that it does.</summary>
public sealed class ClipTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"vision-clips-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>A frame of <paramref name="width"/> × <paramref name="height"/>: dark, with a white square at <paramref name="x"/>.</summary>
    private static byte[] Drawn(int width, int height, int x)
    {
        var pixels = new byte[width * height * 4];
        for (var row = 0; row < height; row++)
        {
            for (var column = 0; column < width; column++)
            {
                var i = (row * width + column) * 4;
                var lit = column >= x && column < x + 40 && row >= 40 && row < 80;
                pixels[i] = lit ? (byte)240 : (byte)30;
                pixels[i + 1] = lit ? (byte)240 : (byte)60;
                pixels[i + 2] = lit ? (byte)240 : (byte)90;
                pixels[i + 3] = 255;
            }
        }
        return pixels;
    }

    /// <summary>A one-second clip of a square crossing a 320×200 picture, or null (and why) when this PC can't write one.</summary>
    private string? Write(string name, bool still = false)
    {
        Directory.CreateDirectory(_folder);
        var file = Path.Combine(_folder, name);
        try
        {
            using var writer = new ClipWriter(file, 320, 200);
            for (var frame = 0; frame < ClipWriter.FramesPerSecond; frame++)
                Assert.True(writer.Add(Drawn(320, 200, still ? 20 : frame * 8), TimeSpan.FromSeconds(frame / (double)ClipWriter.FramesPerSecond)));
            writer.Finish(TimeSpan.FromSeconds(1));
        }
        catch (ClipException error) when (error.Message.Contains("Media Foundation", StringComparison.Ordinal) || error.Message.Contains("can't write H.264", StringComparison.Ordinal))
        {
            output.WriteLine("No clip on this PC: " + error.Message);
            return null;
        }
        return file;
    }

    [Fact]
    public void AClipIsWrittenAndReadBack()
    {
        if (Write("drawn.mp4") is not { } file) return;
        Assert.True(new FileInfo(file).Length > 1_000);
        var (info, problem) = ClipReader.Info(file);
        Assert.Null(problem);
        Assert.Equal(320, info!.Width);
        Assert.Equal(200, info.Height);
        Assert.InRange(info.Seconds, 0.9, 1.2);

        var frames = ClipReader.Frames(file, ClipFrames.Times(info.Seconds, 4), 1280);
        Assert.Equal(4, frames.Count);
        Assert.All(frames, f => Assert.Equal((320, 200), (f.Width, f.Height)));
        // The square moved, and the reader sees where: the first frame's is at the left, the last one's further right.
        Assert.Equal([true, true, true], ClipFrames.Changes(frames));
        static int Brightest(ClipFrame frame)
        {
            var best = 0;
            var at = 0;
            for (var x = 0; x < frame.Width; x++)
            {
                var i = (60 * frame.Width + x) * 4;
                if (frame.Pixels[i] > best)
                {
                    best = frame.Pixels[i];
                    at = x;
                }
            }
            return at;
        }
        Assert.True(Brightest(frames[0]) < Brightest(frames[^1]), $"{Brightest(frames[0])} then {Brightest(frames[^1])}");
        // And the colours came through the encoder about as they went in (BGRA: blue 30, green 60, red 90 behind the square).
        var corner = frames[0].Pixels;
        Assert.InRange(corner[0], 15, 45);
        Assert.InRange(corner[2], 75, 105);

        var poster = ClipReader.Poster(file, 64);
        Assert.NotNull(poster);
        Assert.True(poster.Value.Frame.Width <= 64);
    }

    [Fact]
    public void AStillClipSaysThatNothingMoved()
    {
        if (Write("still.mp4", still: true) is not { } file) return;
        var frames = ClipReader.Frames(file, ClipFrames.Times(1, 4), 1280);
        Assert.Equal("Movement: none. All 4 frames look the same, so if something should be moving, it isn't.", ClipFrames.Movement(ClipFrames.Changes(frames)));
    }

    [Fact]
    public void AFrameOutOfOrderIsLeftOut()
    {
        Directory.CreateDirectory(_folder);
        try
        {
            using var writer = new ClipWriter(Path.Combine(_folder, "order.mp4"), 320, 200);
            Assert.True(writer.Add(Drawn(320, 200, 0), TimeSpan.FromSeconds(1)));
            Assert.False(writer.Add(Drawn(320, 200, 8), TimeSpan.FromSeconds(0.5)));
            Assert.False(writer.Add(new byte[10], TimeSpan.FromSeconds(2))); // not a whole frame
            writer.Cancel();
            Assert.False(File.Exists(Path.Combine(_folder, "order.mp4"))); // nothing is left of a cancelled one
        }
        catch (ClipException error)
        {
            output.WriteLine("No clip on this PC: " + error.Message);
        }
    }

    [Fact]
    public void AMissingOrBrokenFileSaysWhy()
    {
        Assert.StartsWith("there is no file", ClipReader.Info(Path.Combine(_folder, "nowhere.mp4")).Problem);
        Directory.CreateDirectory(_folder);
        var text = Path.Combine(_folder, "notes.mp4");
        File.WriteAllText(text, "not a video");
        Assert.NotNull(ClipReader.Info(text).Problem);
        Assert.Empty(ClipReader.Frames(text, [0], 64));
    }

    [Fact]
    public void PixelsGoThroughNv12AndBack()
    {
        var frame = Drawn(64, 64, 10);
        var nv12 = new byte[64 * 64 * 3 / 2];
        ClipPixels.ToNv12(frame, 64, 64, nv12);
        var back = ClipPixels.FromNv12(nv12, 64, 64, 64, 64);
        for (var i = 0; i < frame.Length; i += 4)
        {
            Assert.InRange(back[i] - frame[i], -12, 12);
            Assert.InRange(back[i + 2] - frame[i + 2], -12, 12);
        }
        var half = ClipPixels.Scale(frame, 64, 64, 32, 32);
        Assert.Equal(32 * 32 * 4, half.Length);
    }

    [Fact]
    public async Task AVideoTheWorkMadeIsShownAndKept()
    {
        if (Write("trailer.mp4") is not { } file) return;
        var store = new ClipStore(Path.Combine(_folder, "kept"));
        var context = new ToolContext
        {
            Workspace = _folder, Policy = new PermissionPolicy(PermissionPreset.WorkspaceWrite, _folder), Client = null!,
            Registry = new ToolRegistry([]), Clips = store,
        };
        var result = await new RecordVideoTool().ExecuteAsync("""{"file":"trailer.mp4"}""", context, default);
        Assert.StartsWith("Loaded trailer.mp4: 1.0 s, 320×200. The user can play it in the chat.", result.Output);
        Assert.Contains("Movement: every frame differs", result.Output);
        Assert.Single(result.Images);
        Assert.Equal("frames-trailer.jpg", result.Images[0].Name);
        Assert.Empty(result.Originals);
        var clip = Assert.Single(result.Clips);
        Assert.True(clip.IsWorkFile);
        Assert.Equal("trailer.mp4", clip.Name);
        Assert.InRange(clip.Seconds, 0.9, 1.2);
        Assert.Equal(Path.Combine(_folder, "kept"), Path.GetDirectoryName(clip.Path));
        Assert.Equal(File.ReadAllBytes(file), File.ReadAllBytes(clip.Path));
        Assert.True(File.Exists(file)); // a video the work made stays where it is
        Assert.Equal(clip.Path, RecordVideo.KeptClip(result.Output)?.Path);
        // Without a store (a subagent's) nobody gets the clip, and that is said.
        var unkept = await new RecordVideoTool().ExecuteAsync("""{"file":"trailer.mp4"}""", context with { Clips = null }, default);
        Assert.Empty(unkept.Clips);
        Assert.Contains("The clip itself isn't kept", unkept.Output);
    }

    [Fact]
    public async Task FilesThatCantBeShownSayWhy()
    {
        Directory.CreateDirectory(_folder);
        var policy = new PermissionPolicy(PermissionPreset.WorkspaceWrite, _folder);
        Assert.StartsWith("there is no file", (await RecordVideoTool.WorkFileAsync("gone.mp4", policy, default)).Item2);
        File.WriteAllText(Path.Combine(_folder, "notes.txt"), "x");
        Assert.Contains("isn't a video this can show", (await RecordVideoTool.WorkFileAsync("notes.txt", policy, default)).Item2);
        File.WriteAllText(Path.Combine(_folder, "movie.avi"), "x");
        Assert.Contains("ffmpeg, which would convert it, isn't installed", (await RecordVideoTool.WorkFileAsync("movie.avi", policy, default, lookForFfmpeg: false)).Item2);
        // A device, and nothing named at all.
        var context = new ToolContext { Workspace = _folder, Policy = policy, Client = null!, Registry = new ToolRegistry([]) };
        Assert.StartsWith("Error: this chat has no simulators", (await new RecordVideoTool().ExecuteAsync("""{"device":"current"}""", context, default)).Output);
        Assert.StartsWith("Error: say what to record", (await new RecordVideoTool().ExecuteAsync("{}", context, default)).Output);
        Assert.StartsWith("Error: action 1 needs a key", (await new RecordVideoTool().ExecuteAsync("""{"window":"x","actions":[{"at":1}]}""", context, default)).Output);
        Assert.StartsWith("Error: area must be", (await new RecordVideoTool().ExecuteAsync("""{"area":"nowhere"}""", context, default)).Output);
        Assert.StartsWith("Error: no window matching", (await new RecordVideoTool().ExecuteAsync($$"""{"window":"{{Guid.NewGuid():N}}"}""", context, default)).Output);
    }

    [Fact]
    public void AClickMustBeInWhatIsRecorded()
    {
        var bounds = new ScreenRect(100, 100, 400, 300);
        Assert.Equal((200.0, 150.0), RecordVideoTool.Place(new ClipScript.Spot(200, 150, ClipScript.Coordinates.Screen), bounds, null, out var none));
        Assert.Null(none);
        Assert.Null(RecordVideoTool.Place(new ClipScript.Spot(20, 20, ClipScript.Coordinates.Screen), bounds, null, out var problem));
        Assert.Contains("(20,20) is outside what is recorded (x 100–500, y 100–400", problem);
        Assert.Null(RecordVideoTool.Place(new ClipScript.Spot(20, 20, ClipScript.Coordinates.Picture), bounds, null, out var noShot));
        Assert.Contains("there is none yet", noShot);
        // Keys are the keyboard tool's.
        Assert.Equal(0x57, RecordVideoTool.Resolve("w")!.Code);
        Assert.True(RecordVideoTool.Resolve("ctrl+s")!.Ctrl);
        Assert.Null(RecordVideoTool.Resolve("bogus"));
        Assert.Contains(MachineTools.All(), t => t.Name == RecordVideo.ToolName);
        _ = JsonNode.Parse(new RecordVideoTool().Spec.Parameters);
    }

    [Fact]
    public void AVideoIsNoPictureForViewImage()
    {
        Directory.CreateDirectory(_folder);
        var file = Path.Combine(_folder, "clip.mp4");
        File.WriteAllText(file, "x");
        Assert.StartsWith("Error: clip.mp4 is a video, not an image. record_video with \"file\"", ViewImageTool.Load(file).Output);
    }
}
