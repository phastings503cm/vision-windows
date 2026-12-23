using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vision.Core;

// MARK: - record_video: what a call asks for, and what comes back
//
// A screenshot of a game says little about how it plays. record_video records a few seconds of a window or a part of the screen,
// plays keys and clicks into it meanwhile when asked to, and also takes a video the work made itself. The user gets the clip in the
// chat; the model gets frames of it (ClipFrames), never the video: no model server here takes one, so a clip travels as a file beside
// the pictures and can't end up in a request. This is the platform-neutral half: the tool's description, reading a call, the clip's
// name, and what a stored result says. Recording and decoding are Windows' (Vision.Windows.RecordVideoTool). The same rules and words
// as Vision for macOS (RecordVideoTool.swift, 0.26), without its simulators and phones.

/// <summary>A video the user is shown in the chat, kept on disk. <paramref name="Name"/>: what it is of ("Godot.mp4");
/// <paramref name="IsWorkFile"/>: the work itself made it (a render, a trailer), rather than a recording of the work.</summary>
public sealed record RecordedClip(string Name, string Path, double Seconds, bool IsWorkFile = false, long Bytes = 0)
{
    /// <summary>A video that can be played where it is shown.</summary>
    public static bool IsClipName(string name) => RecordVideo.Playable.Contains(VisualWork.Extension(name));
}

public static class RecordVideo
{
    public const string ToolName = "record_video";

    /// <summary>The longest clip, in seconds.</summary>
    public const double Longest = 20;

    /// <summary>The kinds of file a clip is kept and played as.</summary>
    public static readonly IReadOnlySet<string> Playable = new HashSet<string>(StringComparer.Ordinal) { "mp4", "mov", "m4v" };

    /// <summary>Kinds of video Windows doesn't play in the chat, which ffmpeg turns into one it does.</summary>
    public static readonly IReadOnlySet<string> Convertible = new HashSet<string>(StringComparer.Ordinal)
    {
        "avi", "webm", "mkv", "ogv", "mpg", "mpeg", "wmv", "flv",
    };

    /// <summary>The most a file may take in the chat's store.</summary>
    public const long LargestFile = 250L * 1024 * 1024;

    // MARK: What the model is told

    /// <summary>The tool's description, offering only what this chat can record (the screen, when the computer tools are on).</summary>
    public static ToolSpec Spec(bool screen)
    {
        var sources = new List<string>();
        var properties = new List<string>();
        if (screen)
        {
            sources.Add("`window` (app or title, as in screenshot)");
            sources.Add("`area` (x,y,width,height in screen pixels)");
            properties.Add("\"window\":{\"type\":\"string\",\"description\":\"Record the window whose app or title contains this text\"}");
            properties.Add("\"area\":{\"type\":\"string\",\"description\":\"Record this part of the screen: x,y,width,height (screen pixels)\"}");
        }
        sources.Add("`file` (a video the work made)");
        properties.Add("\"file\":{\"type\":\"string\",\"description\":\"A video or GIF file to show instead of recording: .mp4, .mov, .m4v, .gif, or .avi and .webm when ffmpeg is installed\"}");
        if (screen)
        {
            properties.Add("\"seconds\":{\"type\":\"number\",\"description\":\"How long to record, 1-20 (default 5)\"}");
            properties.Add("\"actions\":{\"type\":\"array\",\"description\":\"Played while it records. Each: at (seconds from the start) and key (held for hold seconds), or x and y to click, with to_x and to_y to drag\",\"items\":{\"type\":\"object\",\"properties\":{\"at\":{\"type\":\"number\"},\"key\":{\"type\":\"string\",\"description\":\"A key or combo as in keyboard: w, space, up, shift, ctrl+s\"},\"hold\":{\"type\":\"number\",\"description\":\"Seconds to hold it\"},\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"to_x\":{\"type\":\"number\"},\"to_y\":{\"type\":\"number\"},\"coordinates\":{\"type\":\"string\",\"enum\":[\"screen\",\"picture\",\"normalized\"],\"description\":\"How x and y are measured, as in mouse\"}}}}");
        }
        properties.Add("\"question\":{\"type\":\"string\",\"description\":\"A question about the clip, answered by a separate look that sees only its frames\"}");

        var text = "Make a short video for work where movement matters: a game, an animation, a transition, a drag. The user " +
                   "gets the clip in the chat; you get frames of it, in order, in one picture, and whether anything moved. " +
                   $"Give one of: {string.Join(", ", sources)}.";
        if (screen)
            text += " `actions` press keys and click while it records, for example " +
                    "[{\"at\":0.5,\"key\":\"w\",\"hold\":2},{\"at\":1,\"key\":\"space\"},{\"at\":3,\"x\":400,\"y\":300}]; without them it only " +
                    "watches. Start the app or game first.";
        text += " Godot can also write a video itself (--write-movie out.avi): pass that as `file`. For something that " +
                "stands still, use a screenshot.";
        return new ToolSpec(ToolName, text, "{\"type\":\"object\",\"properties\":{" + string.Join(",", properties) + "},\"required\":[]}");
    }

    // MARK: What a call asks for

    /// <summary>What a call records.</summary>
    public abstract record Source
    {
        public sealed record Window(string Name) : Source;
        public sealed record Area(string Text) : Source;
        /// <summary>A device (a simulator or a phone): Vision for Windows has none to record, but a call may still ask.</summary>
        public sealed record Device(string? Name) : Source;
        public sealed record File(string Path) : Source;
    }

    public static Source? SourceOf(string arguments) => SourceOf(JsonArgs.Object(arguments));

    public static Source? SourceOf(JsonObject fields)
    {
        string? Text(params string[] names)
        {
            foreach (var name in names)
            {
                if (JsonArgs.String(fields, name)?.Trim() is { Length: > 0 } value) return value;
            }
            return null;
        }
        if (Text("file", "file_path", "path") is { } path) return new Source.File(path);
        if (Text("device") is { } device)
            return new Source.Device(device.ToLowerInvariant() is "current" or "booted" or "default" or "true" ? null : device);
        if (fields.TryGetPropertyValue("device", out var flag) && flag is JsonValue v && v.GetValueKind() == JsonValueKind.True)
            return new Source.Device(null);
        if (Text("window", "app") is { } window) return new Source.Window(window);
        if (Text("area") is { } area) return new Source.Area(area);
        return null;
    }

    /// <summary>The actions a call plays, or what is wrong with them.</summary>
    public static (ClipScript? Script, string? Problem) ScriptOf(string arguments) =>
        ClipScript.Parse(JsonArgs.Object(arguments)["actions"]);

    /// <summary>Whether the call plays something into what it records. (A list that can't be read plays nothing: the call fails.)</summary>
    public static bool HasActions(string arguments) => ScriptOf(arguments).Script is { IsEmpty: false };

    /// <summary>What the clip is of, for the tool's card and for telling one view from another.</summary>
    public static string? Target(string arguments) => SourceOf(arguments) switch
    {
        Source.Window w => w.Name,
        Source.Area a => a.Text,
        Source.File f => f.Path,
        Source.Device d => d.Name ?? "the device",
        _ => null,
    };

    /// <summary>How long to record: what was asked (default 5), at least long enough to see what the last action did, 1 to 20 s.</summary>
    public static double Seconds(string arguments, ClipScript script)
    {
        var fields = JsonArgs.Object(arguments);
        double? asked = null;
        foreach (var name in new[] { "seconds", "duration", "length" })
        {
            if (ClipScript.Amount(fields[name]) is { } given)
            {
                asked = given;
                break;
            }
        }
        // Long enough to see what the last action did.
        var needed = script.IsEmpty ? 0 : script.End + 0.5;
        return Math.Min(ClipScript.Longest, Math.Max(1, Math.Max(asked ?? 5, needed)));
    }

    // MARK: Handing it over

    /// <summary>The clip's name as the user meets it (when they save it): what it is of.</summary>
    public static string ClipName(string label, string extension)
    {
        var isFile = RecordedClip.IsClipName(label) || Convertible.Contains(VisualWork.Extension(label));
        var plain = isFile ? Path.GetFileNameWithoutExtension(label) : label;
        var cleaned = new string(plain.Take(60).Select(c => c is '/' or ':' or '\\' or '\n' or '*' or '?' or '"' or '<' or '>' or '|' ? '-' : c).ToArray()).Trim();
        return (cleaned.Length == 0 ? "Clip" : cleaned) + "." + extension;
    }

    /// <summary>"(Kept at …)", the line a result names the clip in, so the tool's card still plays it when the chat is opened
    /// again.</summary>
    public static string KeptLine(string path) => $"(Kept at {path}.)";

    /// <summary>The clip a stored result names, so the tool's card still plays it when the chat is opened again.</summary>
    public static RecordedClip? KeptClip(string? output)
    {
        if (output is null) return null;
        var start = output.IndexOf("(Kept at ", StringComparison.Ordinal);
        if (start < 0) return null;
        start += "(Kept at ".Length;
        var end = output.IndexOf(".)", start, StringComparison.Ordinal);
        if (end < start) return null;
        var path = output[start..end];
        var file = Path.GetFileName(path.Replace('/', Path.DirectorySeparatorChar));
        // (The store's names begin with 16 digits and a dash.)
        var name = file.Length > 17 && file[16] == '-' ? file[17..] : file;
        return RecordedClip.IsClipName(name) ? new RecordedClip(name, path, 0) : null;
    }

    /// <summary>The lines a result says about a clip before its frames: what it is, how long and how large, whether it was kept, what
    /// was played, and what moved.</summary>
    public static string Report(string label, bool isWorkFile, ClipInfo info, string kept, ClipScript script, IReadOnlyList<string> notes,
                                IReadOnlyList<bool> changes, int frames)
    {
        var what = isWorkFile ? $"Loaded {label}" : $"Recorded {label}";
        var lines = new List<string> { $"{what}: {info.Length}, {info.Width}×{info.Height}.{kept}" };
        if (!script.IsEmpty && !isWorkFile) lines.Add($"Played: {script.Line}.");
        lines.AddRange(notes);
        var movement = ClipFrames.Movement(changes);
        if (movement.Length > 0) lines.Add(movement);
        lines.Add($"Below: {frames} frames of it in one picture, in order, left to right and top to bottom, each under its number and time. Say what moves and whether it looks right before the next step.");
        return string.Join("\n", lines);
    }

    /// <summary>What the separate look at the frames is asked, told what they are.</summary>
    public static string Question(string question, int frames) =>
        $"{question} (The picture is {frames} frames of one short video in order, left to right and top to bottom, each under its number and time.)";

    internal static string Number(double value, int places = 0)
    {
        if (places == 0 || value == Math.Round(value)) return ((long)Math.Round(value)).ToString(CultureInfo.InvariantCulture);
        return value.ToString("0." + new string('#', places), CultureInfo.InvariantCulture);
    }
}
