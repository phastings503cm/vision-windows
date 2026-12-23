using System.Text.RegularExpressions;

namespace Vision.Core;

// MARK: - Looking at the screen, by a tool or by a command (Vision for macOS 0.26)
//
// A picture or a video in the project is a file like any other there, and record_video is more than one thing: watching a window is
// looking at the screen, playing keys and clicks into it is controlling the computer. And a command that captures the screen changes
// nothing, but it sees all of it, which the screenshot tool asks about: so it asks too (9113db1).

public sealed partial class PermissionPolicy
{
    /// <summary>Commands that capture the whole screen: ffmpeg's desktop grabbers (gdigrab, ddagrab, and avfoundation on a Mac),
    /// PowerShell's and .NET's CopyFromScreen, macOS's screencapture, NirCmd's savescreenshot.</summary>
    [GeneratedRegex(@"-f\s+(gdigrab|ddagrab|avfoundation)\b|\bCopyFromScreen\b|\bscreencapture\b|\bsavescreenshot(full)?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ScreenCaptureCommand();

    /// <summary>Whether a command captures the screen (see <see cref="ScreenCaptureCommand"/>).</summary>
    public static bool CapturesScreen(string command) => ScreenCaptureCommand().IsMatch(command);
}

public static partial class ComputerAccessInfo
{
    /// <summary>The access one call needs. The same as its tool's, but for a picture or a video in the project, which is a file like any
    /// other there, and for the rest of record_video: watching a window is looking at the screen, playing keys and clicks into it is
    /// controlling the computer.</summary>
    public static ComputerAccess? ForCall(ToolCall call, PermissionPolicy policy)
    {
        if (call.Name == "view_image" && JsonArgs.String(call.Arguments, "file_path") is { Length: > 0 } path && Inside(policy, path)) return null;
        if (call.Name != RecordVideo.ToolName) return ForTool(call.Name);
        return RecordVideo.SourceOf(call.Arguments) switch
        {
            // (Vision for Windows has no device to record: the tool says so, and asks nothing.)
            RecordVideo.Source.Device => null,
            RecordVideo.Source.File file => Inside(policy, file.Path) ? null : ComputerAccess.Observe,
            _ => RecordVideo.HasActions(call.Arguments) ? ComputerAccess.Control : ComputerAccess.Observe,
        };
    }

    private static bool Inside(PermissionPolicy policy, string path)
    {
        try
        {
            var resolved = policy.Resolve(path);
            return resolved.Inside || policy.IsInsideWorkspace(resolved.Path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
