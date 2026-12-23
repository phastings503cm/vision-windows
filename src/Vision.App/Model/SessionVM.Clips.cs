using System.Collections.ObjectModel;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - Clips on a tool's card (Vision for macOS 0.26)
//
// A clip record_video made shows on its call's card as its first frame, with a play mark and its length; a click plays it in a popup
// that goes round (Views/ClipWindow.cs). The file stays where the chat keeps it and is read from there: nothing of it is held in memory
// by the transcript. The result names the file it was kept in ("Kept at …"), so a card read back from the chat's timeline after a
// relaunch still plays it.

public sealed partial class ToolEntryVM
{
    /// <summary>The clips the call made, kept on disk: the card plays them.</summary>
    public ObservableCollection<ShotThumbnailVM> Clips { get; } = [];

    /// <summary>A clip on the card, by where it is kept.</summary>
    internal void AddClip(string name, string path)
    {
        if (Clips.Any(c => string.Equals(c.Path, path, StringComparison.OrdinalIgnoreCase))) return;
        Clips.Add(new ShotThumbnailVM(System.IO.Path.GetFileNameWithoutExtension(name), path, 150) { IsClip = true });
    }

    /// <summary>The clip a stored result names (a call read back from the timeline: its pictures weren't kept, a clip it made was).</summary>
    internal void AttachKeptClip()
    {
        if (Name == RecordVideo.ToolName && RecordVideo.KeptClip(Output) is { } clip) AddClip(clip.Name, clip.Path);
    }
}

public sealed partial class SessionVM
{
    /// <summary>Show the clips a tool made on its card. (They are files: nothing of them is held here.)</summary>
    public void AttachClips(string id, IReadOnlyList<RecordedClip> clips)
    {
        if (Entries.LastOrDefault(e => e.Id == id) is not ToolEntryVM tool) return;
        foreach (var clip in clips) tool.AddClip(clip.Name, clip.Path);
        TouchWhileStreaming();
        ContentChanged?.Invoke();
    }
}
