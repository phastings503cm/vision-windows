using System.IO;
using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - A picture of a finished goal, on the chat
//
// After a /goal or a task-list task that finished with something to look at (VisualWork), the bar above the prompt box offers
// "Want to see the result?" with Take Screenshot (SessionVM.ScreenshotOffer, AgentHost.GoalScreenshot.cs). What the agent then
// captured is one card in the transcript (ShotsEntryVM): the pictures, kept in the chat's folder at the size they were captured
// (AttachmentStore images\<hash>\<name>), so the popup shows the real thing and the chat still has them after a relaunch. A click
// on one opens it as large as the picture and the screen allow (ImageViewerWindow). Vision for macOS: WorkShots, WorkShotsCard.

/// <summary>The offer above the prompt box after a goal or a turn that left something to look at and no picture of it. Gone when the
/// user answers it or asks the chat for something else; it stays while the chat only carries on by itself. Not kept across launches.
/// <paramref name="Goal"/>: what was asked for, the goal or the message; <paramref name="Moves"/>: it has to be seen moving, so the
/// offer is a video (Vision for macOS 0.26).</summary>
public sealed record ScreenshotOffer(string Goal, VisualWork.Reason Reason, bool Moves = false)
{
    /// <summary>Why there is something to see, as one line ("The agent changed index.html.").</summary>
    public string Line => Reason.Line;

    /// <summary>What its button says.</summary>
    public string Button => Moves ? "Record Video" : "Take Screenshot";

    /// <summary>What the button does, when hovered.</summary>
    public string ButtonHelp => Moves
        ? "The agent opens the work, records a few seconds of it and shows the video here. Some frames of it go to the chat's model."
        : "The agent opens the work, takes a picture of it and shows it here. The picture goes to the chat's model.";
}

/// <summary>One picture of finished work: its name, and where it is kept, relative to the chat's folder
/// (<see cref="AttachmentStore.ImagesFolder"/>/&lt;hash&gt;/&lt;name&gt;, or clips/&lt;file&gt; for a clip, forward slashes).</summary>
public sealed record ShotPicture(string Name, string Path)
{
    /// <summary>"image", or "clip" for a video (Vision for macOS 0.26); a kind a build doesn't know isn't shown by it.</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; init; } = "image";

    public const string ClipKind = "clip";

    public bool IsClip => Kind == ClipKind;
}

/// <summary>Pictures of the work: how it looked after a turn or a round of a goal, or when the user asked to see it (see
/// <see cref="GoalScreenshot"/>). Kept on a "shots" row of the chat's log: the goal (or message) is the row's text, what they are of its
/// summary, the pictures its output (as JSON). A clip is one of them (<see cref="ShotPicture.IsClip"/>).</summary>
public sealed record WorkShots(string Goal, IReadOnlyList<ShotPicture> Pictures)
{
    /// <summary>What they are of: a page's address, a window, a file. (Null on cards from before 0.26.)</summary>
    public string? Subject { get; init; }

    /// <summary>What they are of, for the end of "Screenshot of …".</summary>
    public string What => Subject ?? "the finished work";

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>The pictures as they are kept in the chat's log.</summary>
    public string Stored => JsonSerializer.Serialize(Pictures, Json);

    /// <summary>Read back from a log row; null when it holds no pictures this build can show.</summary>
    public static WorkShots? FromStored(string? goal, string? stored, string? subject = null)
    {
        if (string.IsNullOrWhiteSpace(stored)) return null;
        try
        {
            var pictures = (JsonSerializer.Deserialize<List<ShotPicture>>(stored, Json) ?? [])
                .Where(p => p.Kind is "image" or ShotPicture.ClipKind && p.Path.Length > 0).ToList();
            return pictures.Count == 0 ? null : new WorkShots(goal ?? "", pictures) { Subject = string.IsNullOrWhiteSpace(subject) ? null : subject };
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>The pictures of a goal's finished work, in the transcript. A click opens one full size in a popup.</summary>
public sealed partial class ShotsEntryVM : ChatEntryVM
{
    /// <param name="resolve">Where a picture's kept path is on this PC (null when it would point outside the chat's folder).</param>
    public ShotsEntryVM(WorkShots shots, Func<string, string?> resolve, DateTimeOffset? at = null) : base(null, at)
    {
        Shots = shots;
        var one = shots.Pictures.Count == 1;
        var index = 0;
        foreach (var picture in shots.Pictures)
        {
            index++;
            Pictures.Add(new ShotThumbnailVM(one ? "Finished work" : $"Finished work {index}", resolve(picture.Path), one ? 300 : 200) { IsClip = picture.IsClip });
        }
    }

    public WorkShots Shots { get; }

    /// <summary>The goal they show the result of (the card's tooltip).</summary>
    public string Goal => Shots.Goal;

    private int Clips => Shots.Pictures.Count(p => p.IsClip);

    /// <summary>What the card holds: "Screenshot of localhost:3000", "Videos of …", "Screenshots and video of …".</summary>
    public string Title => TitleFor(Shots.Pictures.Count - Clips, Clips, Shots.What);

    public static string TitleFor(int pictures, int clips, string what)
    {
        var parts = new List<string>();
        if (pictures > 0) parts.Add(pictures == 1 ? "Screenshot" : "Screenshots");
        if (clips > 0)
        {
            var word = clips == 1 ? "video" : "videos";
            parts.Add(parts.Count == 0 ? char.ToUpperInvariant(word[0]) + word[1..] : word);
        }
        return string.Join(" and ", parts) + " of " + what;
    }

    /// <summary>What a click does.</summary>
    public string Hint => Clips == 0 ? "Click to enlarge" : Clips == Shots.Pictures.Count ? "Click to play" : "Click to enlarge or play";

    /// <summary>A camera, or a film when the card holds only clips.</summary>
    public string Glyph => Clips > 0 && Clips == Shots.Pictures.Count ? Infrastructure.Icons.Video : Infrastructure.Icons.Camera;

    public ObservableCollection<ShotThumbnailVM> Pictures { get; } = [];
}

/// <summary>One of a card's pictures: read and decoded off the UI thread at the size it is shown, when it is first shown.</summary>
public sealed partial class ShotThumbnailVM(string name, string? path, double height) : ObservableObject
{
    /// <summary>"Finished work", "Finished work 2" (the popup's title, and the name Save… suggests).</summary>
    public string Name { get; } = name;
    /// <summary>The kept file; null when it can't be.</summary>
    public string? Path { get; } = path;
    /// <summary>How tall the picture shows: larger when it is the only one.</summary>
    public double Height { get; } = height;
    public double PlaceholderWidth => Height * 1.6;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasThumbnail))] private BitmapSource? _thumbnail;
    /// <summary>The kept file is gone (the app's data was moved or cleaned).</summary>
    [ObservableProperty] private bool _missing;

    public bool HasThumbnail => Thumbnail is not null;
    public string MissingText => IsClip ? "This video is no longer on this PC." : "This picture is no longer on this PC.";

    /// <summary>A video (record_video): its first frame shows, with a play mark and its length, and a click plays it.</summary>
    public bool IsClip { get; init; }

    /// <summary>"4.5 s", once the clip was read.</summary>
    [ObservableProperty] private string _length = "";

    /// <summary>A GIF: it plays in the popup.</summary>
    [ObservableProperty] private bool _plays;

    /// <summary>"Click to play, right-click to save" for a clip.</summary>
    public string ClickHelp => IsClip ? "Click to play, right-click to save" : "Click to enlarge, right-click to copy or save";

    private bool _loading;

    /// <summary>Decode the preview (twice the height, for a high-DPI screen, and wide enough for a wide window). From the UI
    /// thread, which the result comes back to.</summary>
    public async Task LoadAsync()
    {
        if (_loading || Thumbnail is not null) return;
        _loading = true;
        if (Path is null)
        {
            Missing = true;
            return;
        }
        if (IsClip)
        {
            // The first frame and the length, read off the UI thread (Media Foundation's reader: Vision.Windows.ClipReader).
            var edge = (int)(Height * 2 * 2);
            var path = Path;
            var poster = await Task.Run(() =>
            {
                try
                {
                    return Vision.Windows.ClipReader.Poster(path, edge) is { } read ? (Image: Vision.Windows.ClipReader.Bitmap(read.Frame), read.Info.Length) : default;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or IOException)
                {
                    return default;
                }
            });
            Thumbnail = poster.Image;
            Length = poster.Length ?? "";
            Missing = poster.Image is null;
            return;
        }
        var image = await ImageThumbnails.LoadAsync(Path, (int)(Height * 2 * 2));
        Thumbnail = image;
        Missing = image is null;
        Plays = image is not null && await Task.Run(() => ClipFiles.IsAnimatedGif(Path));
    }
}

public sealed partial class SessionVM
{
    /// <summary>After a goal that finished with something to look at: the offer above the prompt box to take a picture of it
    /// (see <see cref="AgentHost.OfferGoalScreenshot"/>).</summary>
    [ObservableProperty] private ScreenshotOffer? _screenshotOffer;

    /// <summary>Show pictures of the work.</summary>
    public ShotsEntryVM AppendShots(WorkShots shots, Func<string, string?> resolve)
    {
        var entry = new ShotsEntryVM(shots, resolve);
        Entries.Add(entry);
        UpdatedAt = DateTimeOffset.Now;
        ContentChanged?.Invoke();
        return entry;
    }

    /// <summary>Files changed with no tool call of the chat's own to put them on: a background agent's, known once it ended. (They
    /// aren't on a row of the timeline, so they are gone when it is read back from disk: then only its turn's checkpoint has them.)</summary>
    public void AddFileEdits(IReadOnlyList<FileChange> changes)
    {
        var edits = FileEdits.Edits(AgentTool.ToolName, null, "", changes, null);
        if (edits.Count == 0) return;
        var prompt = LatestPromptId;
        var at = DateTimeOffset.Now;
        EditRecords.AddRange(edits.Select(e => new FileEditRecord(e, prompt, at)));
        FileEditsChanged?.Invoke();
    }
}
