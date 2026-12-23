using System.IO;
using System.Text;
using Vision.Core;

namespace Vision.Windows;

// MARK: - record_video
//
// A screenshot of a game says little about how it plays. This records a few seconds of a window or a part of the screen (ScreenRecorder,
// into an H.264 .mp4), plays keys and clicks into it meanwhile when asked to (ClipScript's timeline, sent with SendInput as the mouse and
// keyboard tools send them, and stopped as soon as another app comes to the front), and also takes a video the work made itself. The user
// gets the clip in the chat; the model gets frames of it in one picture and in words whether anything moved, never the video. Permission
// is the engine's: recording asks what a screenshot asks, playing keys and clicks what the mouse and keyboard ask (ComputerAccessInfo
// .ForCall). The same tool and words as Vision for macOS (RecordVideoTool.swift, 0.26), without its simulators and phones.

public sealed class RecordVideoTool : IToolExecutor
{
    private readonly MachineChat _chat;

    public RecordVideoTool() : this(MachineChat.Standalone()) { }

    /// <param name="chat">Whose recording it is: the apps it may play keys into ("keep each chat to the apps it started"), its place in line
    /// for the real mouse and keyboard, and its last screenshot (for positions given in it).</param>
    public RecordVideoTool(MachineChat chat) => _chat = chat;

    public string Name => RecordVideo.ToolName;
    public ToolSpec Spec { get; } = RecordVideo.Spec(screen: true);

    /// <summary>A clip on disk that the user hasn't been given yet. <paramref name="IsTemporary"/>: made for this call, and removed after
    /// it. <paramref name="Gif"/>: an animated GIF, shown as the picture it is.</summary>
    internal sealed record Taken(string File, string Label, bool IsTemporary, bool IsWorkFile = false, List<string>? Notes = null, byte[]? Gif = null);

    public async Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var (script, problem) = RecordVideo.ScriptOf(arguments);
        if (script is null) return $"Error: {problem}";
        var seconds = RecordVideo.Seconds(arguments, script);
        (Taken? Clip, string? Problem) taken;
        switch (RecordVideo.SourceOf(arguments))
        {
            case RecordVideo.Source.File file:
                taken = await WorkFileAsync(file.Path, context.Policy, cancellationToken).ConfigureAwait(false);
                break;
            case RecordVideo.Source.Device:
                return "Error: this chat has no simulators, emulators or phones to record (Vision for Windows records windows and parts of the screen). `window`, `area` and `file` work.";
            case RecordVideo.Source.Window window:
                if (WindowServices.Match(window.Name) is not { } hit)
                {
                    var open = string.Join("\n", WindowServices.OnScreenWindows().Where(w => !w.Minimized).Take(12).Select(w => w.Label));
                    return $"Error: no window matching \"{window.Name}\". On screen now:\n{open}\n(Start the app first, with process_start, if it isn't running.)";
                }
                if (hit.Minimized) return ScreenshotTool.Minimized(hit.Label, hit);
                taken = await RecordScreenAsync(hit, hit.Bounds, seconds, script, cancellationToken).ConfigureAwait(false);
                break;
            case RecordVideo.Source.Area area:
                if (!ToolArgs.TryParseArea(area.Text, out var rect)) return "Error: area must be x,y,width,height (e.g. \"100,200,800,600\").";
                var screen = ScreenCapture.VirtualScreen();
                if (rect.Intersect(screen).IsEmpty) return $"Error: area {rect} is off screen (the screen spans {screen}).";
                taken = await RecordScreenAsync(null, rect.Intersect(screen), seconds, script, cancellationToken).ConfigureAwait(false);
                break;
            default:
                var windows = string.Join("\n", WindowServices.OnScreenWindows().Where(w => !w.Minimized).Take(12).Select(w => w.Label));
                return $"Error: say what to record: window, area or file. Windows on screen now:\n{windows}";
        }
        if (taken.Clip is not { } clip) return $"Error: {taken.Problem}";
        return await DeliverAsync(clip, script, arguments, context, cancellationToken).ConfigureAwait(false);
    }

    private static string TemporaryFile(string extension) => Path.Combine(Path.GetTempPath(), $"vision-clip-{Guid.NewGuid():N}"[..20] + "." + extension);

    // MARK: The screen

    private async Task<(Taken?, string?)> RecordScreenAsync(WindowInfo? window, ScreenRect area, double seconds, ClipScript script,
                                                           CancellationToken cancellationToken)
    {
        var label = window is null ? "a part of the screen" : window.Title.Length == 0 || window.Title == window.Owner ? window.Owner : window.Label;
        // Everything that can be wrong with the actions is found before anything is recorded or pressed.
        IReadOnlyList<ClipScript.Cue> cues = [];
        IntPtr front = IntPtr.Zero;
        InputLease? lease = null;
        if (!script.IsEmpty)
        {
            var (prepared, problem) = await PrepareAsync(script, window, area, cancellationToken).ConfigureAwait(false);
            if (prepared is null) return (null, problem);
            (cues, front) = prepared.Value;
            // The real mouse and keyboard: its turn, as the mouse and keyboard tools wait for theirs (the person, another chat).
            lease = await _chat.AcquireRealInputAsync(cancellationToken).ConfigureAwait(false);
            await MachineControl.Activity.WhenGlowShownAsync(MachineScoped.GlowWait, cancellationToken).ConfigureAwait(false);
        }
        var file = TemporaryFile("mp4");
        try
        {
            ScreenRecorder recorder;
            try
            {
                recorder = await ScreenRecorder.StartAsync(window, area, file, cancellationToken).ConfigureAwait(false);
            }
            catch (ClipException error)
            {
                return (null, error.Message);
            }
            using (recorder)
            {
                var report = cues.Count == 0
                    ? new ClipScript.Report(null)
                    : await ClipScript.PlayAsync(cues, () => recorder.Elapsed, () => IsInFront(front), () => recorder.EndedEarly is null,
                                                 Post, cancellationToken).ConfigureAwait(false);
                lease?.Dispose();
                lease = null;
                while (!cancellationToken.IsCancellationRequested && recorder.EndedEarly is null)
                {
                    var left = TimeSpan.FromSeconds(seconds) - recorder.Elapsed;
                    if (left <= TimeSpan.Zero) break;
                    try
                    {
                        await Task.Delay(left < TimeSpan.FromMilliseconds(200) ? left : TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
                if (cancellationToken.IsCancellationRequested)
                {
                    recorder.Abandon();
                    return (null, "cancelled by user.");
                }
                var early = recorder.EndedEarly;
                try
                {
                    await Task.Run(recorder.Finish, CancellationToken.None).ConfigureAwait(false);
                }
                catch (ClipException error)
                {
                    return (null, error.Message);
                }
                var notes = new List<string>();
                if (report.Stopped is { } stopped) notes.Add($"Note: {stopped}.");
                if (early is not null) notes.Add($"Note: {early}, before the {RecordVideo.Number(seconds, 1)} s were over.");
                return (new Taken(file, label, IsTemporary: true, Notes: notes), null);
            }
        }
        finally
        {
            lease?.Dispose();
        }
    }

    /// <summary>Bring the recorded app to the front and work out where every key and click goes. The rules are the keyboard's and the
    /// mouse's: nothing is typed into a terminal, a launcher or Vision itself, and with "keep each chat to the apps it started" only
    /// into those. The window in front is returned: the actions stop when another one comes in front of it.</summary>
    private async Task<((IReadOnlyList<ClipScript.Cue>, IntPtr)? Ready, string? Problem)> PrepareAsync(ClipScript script, WindowInfo? window,
                                                                                                      ScreenRect area, CancellationToken cancellationToken)
    {
        // A key that doesn't exist is told before any window moves.
        var (_, keyProblem) = script.Cues((ClipScript.Spot _, out string? why) =>
        {
            why = null;
            return (0, 0);
        }, Resolve, KeyNames.Known);
        if (keyProblem is not null) return (null, keyProblem);
        if (window is not null)
        {
            if (TerminalGuard.IsHarness(window.Handle)) return (null, Plain(TerminalGuard.SelfClickRefusal("playing keys into")));
            if (!WindowFocus.Bring(window.Handle, out var why))
                return (null, $"couldn't bring {window.Owner} to the front ({why}), so nothing was pressed or recorded");
            await Task.Delay(350, cancellationToken).ConfigureAwait(false);
        }
        var front = Native.GetForegroundWindow();
        var root = front == IntPtr.Zero ? IntPtr.Zero : Native.GetAncestor(front, Native.GA_ROOT);
        if (root == IntPtr.Zero) root = front;
        if (window is not null && root != window.Handle && !WindowFocus.IsForeground(window.Handle))
            return (null, $"{window.Owner} didn't come to the front ({(root == IntPtr.Zero ? "nothing" : TerminalGuard.AppName(root))} is), so nothing was pressed or recorded");
        if (root != IntPtr.Zero)
        {
            if (TerminalGuard.IsHarness(root)) return (null, Plain(TerminalGuard.SelfClickRefusal("playing keys into")));
            if (script.HasKeys && TerminalGuard.IsBlocked(root)) return (null, Plain(TerminalGuard.Refusal(TerminalGuard.AppName(root))));
            if (_chat.Refuse(root, "playing keys and clicks into") is { } refusal) return (null, Plain(refusal));
        }
        else if (script.HasKeys)
        {
            return (null, "nothing is in front to play the keys into: name its window with `window`");
        }
        // Where the window is now that it is in front.
        var bounds = window is null ? area : WindowServices.Bounds(window.Handle);
        var capture = _chat.LastCapture;
        var (cues, problem) = script.Cues((ClipScript.Spot spot, out string? why) => Place(spot, bounds, capture, out why), Resolve, KeyNames.Known);
        return cues is null ? (null, problem) : ((cues, root), null);
    }

    /// <summary>Where on the screen a position is. It has to be in what is recorded: a click beside it lands in another app.</summary>
    internal static (double X, double Y)? Place(ClipScript.Spot spot, ScreenRect bounds, CaptureGeometry? capture, out string? problem)
    {
        var space = spot.Space switch
        {
            ClipScript.Coordinates.Picture => CaptureGeometry.Space.Picture,
            ClipScript.Coordinates.Normalized => CaptureGeometry.Space.Normalized,
            _ => CaptureGeometry.Space.Screen,
        };
        if (CaptureGeometry.Target(spot.X, spot.Y, space, capture, out var error) is not { } point)
        {
            problem = Plain(error ?? "that position can't be placed");
            return null;
        }
        if (point.X < bounds.X - 1 || point.Y < bounds.Y - 1 || point.X > bounds.X + bounds.Width + 1 || point.Y > bounds.Y + bounds.Height + 1)
        {
            problem = $"({CaptureGeometry.Number(spot.X)},{CaptureGeometry.Number(spot.Y)}) is outside what is recorded " +
                      $"(x {bounds.X}–{bounds.X + bounds.Width}, y {bounds.Y}–{bounds.Y + bounds.Height} in screen pixels). For a position you see in the last screenshot, add \"coordinates\":\"picture\".";
            return null;
        }
        problem = null;
        return point;
    }

    private static string Plain(string message) => message.StartsWith("Error: ", StringComparison.Ordinal) ? message[7..] : message;

    /// <summary>A key name as the keyboard tool reads it.</summary>
    internal static ClipScript.Press? Resolve(string name) =>
        KeyNames.Parse(name) is { } combo ? new ClipScript.Press(combo.VirtualKey, combo.Ctrl, combo.Alt, combo.Shift, combo.Win) : null;

    /// <summary>Whether the app the actions are for is still the one in front: its window, or one it owns (a dialog). With no window in
    /// front when they began, anything is.</summary>
    private static bool IsInFront(IntPtr window) => window == IntPtr.Zero || WindowFocus.IsForeground(window);

    /// <summary>Sends one event as the mouse and keyboard tools send theirs. A combo's own modifiers go down with its key and up after it,
    /// unless they are held down on their own (Shift held to run).</summary>
    private static void Post(ClipScript.Event e, ClipScript.Press? held)
    {
        switch (e)
        {
            case ClipScript.Event.KeyDown down:
            {
                var inputs = new List<Native.INPUT>();
                if (!down.Press.IsModifier)
                {
                    foreach (var vk in Modifiers(down.Press)) inputs.Add(InputSender.Key(vk, up: false));
                }
                inputs.Add(InputSender.Key(down.Press.Code, up: false));
                InputSender.Send(inputs);
                break;
            }
            case ClipScript.Event.KeyUp up:
            {
                var inputs = new List<Native.INPUT> { InputSender.Key(up.Press.Code, up: true) };
                if (!up.Press.IsModifier)
                {
                    foreach (var vk in Modifiers(up.Press).Reverse()) inputs.Add(InputSender.Key(vk, up: true));
                }
                InputSender.Send(inputs);
                break;
            }
            case ClipScript.Event.MouseMove move:
                InputSender.MoveTo((int)Math.Round(move.X), (int)Math.Round(move.Y));
                break;
            case ClipScript.Event.MouseDown press:
                InputSender.MoveTo((int)Math.Round(press.X), (int)Math.Round(press.Y));
                InputSender.Send([Native.INPUT.Mouse(InputSender.ButtonFlags(ButtonName(press.Button)).Down)]);
                break;
            case ClipScript.Event.MouseDrag drag:
                InputSender.MoveTo((int)Math.Round(drag.X), (int)Math.Round(drag.Y));
                break;
            case ClipScript.Event.MouseUp release:
                InputSender.MoveTo((int)Math.Round(release.X), (int)Math.Round(release.Y));
                InputSender.Send([Native.INPUT.Mouse(InputSender.ButtonFlags(ButtonName(release.Button)).Up)]);
                break;
        }
    }

    private static IEnumerable<ushort> Modifiers(ClipScript.Press press)
    {
        if (press.Ctrl) yield return KeyNames.VkControl;
        if (press.Alt) yield return KeyNames.VkMenu;
        if (press.Shift) yield return KeyNames.VkShift;
        if (press.Win) yield return KeyNames.VkLWin;
    }

    private static string ButtonName(ClipScript.Button button) => button switch
    {
        ClipScript.Button.Right => "right",
        ClipScript.Button.Middle => "middle",
        _ => "left",
    };

    // MARK: A video the work made

    internal static async Task<(Taken?, string?)> WorkFileAsync(string path, PermissionPolicy policy, CancellationToken cancellationToken,
                                                                string? ffmpeg = null, bool lookForFfmpeg = true)
    {
        var full = policy.Resolve(path).Path;
        var name = Path.GetFileName(full);
        var extension = Path.GetExtension(full).TrimStart('.').ToLowerInvariant();
        FileInfo info;
        try
        {
            info = new FileInfo(full);
            if (!info.Exists) return (null, $"there is no file {full}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, $"there is no file {full}");
        }
        if (info.Length > RecordVideo.LargestFile)
            return (null, $"{name} is {info.Length / 1_048_576} MB; at most {RecordVideo.LargestFile / 1_048_576} MB can be shown. Make a shorter or smaller one.");
        if (extension == "gif")
        {
            try
            {
                var data = await File.ReadAllBytesAsync(full, cancellationToken).ConfigureAwait(false);
                return (new Taken(full, name, IsTemporary: false, IsWorkFile: true, Gif: data), null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return (null, $"can't read {full}");
            }
        }
        if (RecordVideo.Playable.Contains(extension)) return (new Taken(full, name, IsTemporary: false, IsWorkFile: true), null);
        if (!RecordVideo.Convertible.Contains(extension))
            return (null, $"{name} isn't a video this can show (.mp4, .mov, .m4v, .gif). For a picture use view_image.");
        ffmpeg ??= lookForFfmpeg ? FindFfmpeg() : null;
        if (ffmpeg is null)
            return (null, $"Windows can't play .{extension} in the chat, and ffmpeg, which would convert it, isn't installed (winget install Gyan.FFmpeg). Save it as .mp4, or record the window instead.");
        var made = TemporaryFile("mp4");
        string problemText = "";
        // The usual encoder first; a build without it has Windows' own (Media Foundation).
        foreach (var encoder in new[] { new[] { "libx264", "-preset", "veryfast", "-crf", "23" }, new[] { "h264_mf", "-b:v", "4M" } })
        {
            string[] args = ["-nostdin", "-y", "-v", "error", "-i", full, "-vf", "scale='min(1280,iw)':-2", "-c:v", .. encoder,
                             "-pix_fmt", "yuv420p", "-c:a", "aac", "-movflags", "+faststart", made];
            var result = await ChildProcess.RunAsync(ffmpeg, args, TimeSpan.FromSeconds(180), cancellationToken: cancellationToken).ConfigureAwait(false);
            if (result.Ok) return (new Taken(made, name, IsTemporary: true, IsWorkFile: true, Notes: [$"Converted from .{extension}."]), null);
            ClipStore.TryDelete(made);
            if (result.Cancelled) return (null, "cancelled by user.");
            problemText = result.TimedOut ? "it took too long" : result.LaunchError ?? Encoding.UTF8.GetString(result.Error);
        }
        var trimmed = problemText.Trim();
        return (null, $"ffmpeg couldn't convert {name}: {(trimmed.Length > 300 ? trimmed[..300] : trimmed)}");
    }

    /// <summary>ffmpeg on the PATH, or where winget, Chocolatey and Scoop put it.</summary>
    internal static string? FindFfmpeg()
    {
        if (AgentShell.FindOnPath("ffmpeg.exe") is { } onPath) return onPath;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] places =
        [
            Path.Combine(local, "Microsoft", "WinGet", "Links", "ffmpeg.exe"),
            @"C:\ProgramData\chocolatey\bin\ffmpeg.exe",
            Path.Combine(home, "scoop", "shims", "ffmpeg.exe"),
            @"C:\ffmpeg\bin\ffmpeg.exe",
        ];
        return places.FirstOrDefault(File.Exists);
    }

    // MARK: Handing it over

    /// <summary>The frames for the model, and the clip for the user.</summary>
    private static async Task<ToolResult> DeliverAsync(Taken taken, ClipScript script, string arguments, ToolContext context,
                                                       CancellationToken cancellationToken)
    {
        try
        {
            ClipInfo info;
            IReadOnlyList<ClipFrame> frames;
            if (taken.Gif is { } gif)
            {
                if (await Task.Run(() => ClipReader.Gif(gif), CancellationToken.None).ConfigureAwait(false) is not { } read)
                    return $"Error: {taken.Label} has only one picture in it. Use view_image to look at it.";
                (info, frames) = read;
            }
            else
            {
                var (read, problem) = await Task.Run(() => ClipReader.Info(taken.File), CancellationToken.None).ConfigureAwait(false);
                if (read is null) return $"Error: {problem}";
                info = read;
                var times = ClipFrames.Times(info.Seconds, ClipFrames.FrameCount(info.Seconds));
                frames = await Task.Run(() => ClipReader.Frames(taken.File, times, (int)ClipSize.LongEdge, cancellationToken), CancellationToken.None).ConfigureAwait(false);
            }
            var drawn = await Task.Run(() => (Sheet: ClipFrames.Sheet(frames), Changes: ClipFrames.Changes(frames)), CancellationToken.None).ConfigureAwait(false);
            if (drawn.Sheet is not { } sheet) return $"Error: no frame of {taken.Label} could be read. If it is a video file, save it as H.264.";

            // (Stopped meanwhile: nobody gets the clip, and when the chat was deleted its folder must not come back.)
            if (cancellationToken.IsCancellationRequested) return ToolWatchdog.CancelledMessage;

            // The user's copy, kept before the result names it.
            var clips = new List<RecordedClip>();
            var kept = "";
            if (taken.Gif is null && context.Clips is { } store)
            {
                var name = RecordVideo.ClipName(taken.Label, Path.GetExtension(taken.File).TrimStart('.').ToLowerInvariant());
                if (await Task.Run(() => store.Keep(taken.File, name, info.Seconds, taken.IsWorkFile, moving: taken.IsTemporary), CancellationToken.None).ConfigureAwait(false) is { } clip)
                {
                    clips.Add(clip);
                    kept = " The user can play it in the chat. " + RecordVideo.KeptLine(clip.Path);
                }
                else
                {
                    kept = " It couldn't be kept (is the disk full?), so the user can't play it.";
                }
            }
            else if (taken.Gif is null)
            {
                kept = " The clip itself isn't kept: only the chat's own agent can show one to the user.";
            }

            var output = RecordVideo.Report(taken.Label, taken.IsWorkFile, info, kept, script, taken.Notes ?? [], drawn.Changes, frames.Count);
            var baseName = Path.GetFileNameWithoutExtension(RecordVideo.ClipName(taken.Label, "jpg"));
            var jpeg = await Task.Run(() => ClipReader.Jpeg(sheet), CancellationToken.None).ConfigureAwait(false);
            var picture = new MessageAttachment(AttachmentKind.Image, $"frames-{baseName}.jpg", jpeg);
            output += await LookAsync(arguments, picture, sheet, frames.Count, context, cancellationToken).ConfigureAwait(false);
            return new ToolResult(output)
            {
                Images = [picture],
                Clips = clips,
                Originals = taken.Gif is { } original ? [new MessageAttachment(AttachmentKind.Image, taken.Label, original)] : [],
            };
        }
        finally
        {
            if (taken.IsTemporary) ClipStore.TryDelete(taken.File);
        }
    }

    /// <summary>With a question: a separate look at the frames (as screenshot has at its picture), told what they are.</summary>
    private static async Task<string> LookAsync(string arguments, MessageAttachment picture, ClipFrame sheet, int frames, ToolContext context,
                                                CancellationToken cancellationToken)
    {
        if (JsonArgs.String(arguments, "question")?.Trim() is not { Length: > 0 } question) return "";
        if (!context.VisionEnabled) return "\n\n(No separate look: the selected model can't take pictures.)";
        var image = new PreparedImage(picture.Data, picture.Name, sheet.Width, sheet.Height);
        var answer = await PictureQuestion.AskAsync(context.Client, context.Model, image, RecordVideo.Question(question, frames),
                                                    context.Thinking, cancellationToken).ConfigureAwait(false);
        return "\n\nQuestion — " + question + "\n" + answer;
    }
}
