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

/// <summary>The offer above the prompt box after a goal that finished with something to look at. Gone when the user answers it or
/// asks the chat for something else; it stays while the chat only carries on by itself. Not kept across launches.</summary>
public sealed record ScreenshotOffer(string Goal, VisualWork.Reason Reason)
{
    /// <summary>Why there is something to see, as one line ("This goal changed index.html.").</summary>
    public string Line => Reason.Line;
}

/// <summary>One picture of finished work: its name, and where it is kept, relative to the chat's folder
/// (<see cref="AttachmentStore.ImagesFolder"/>/&lt;hash&gt;/&lt;name&gt;, forward slashes).</summary>
public sealed record ShotPicture(string Name, string Path)
{
    /// <summary>"image" (the only kind so far; a later kind, such as a clip, is shown only by a build that knows it).</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; init; } = "image";
}

/// <summary>Pictures of a goal's finished work, taken when the user asked to see it (see <see cref="GoalScreenshot"/>). Kept on a
/// "shots" row of the chat's log: the goal is the row's text, the pictures its output (as JSON).</summary>
public sealed record WorkShots(string Goal, IReadOnlyList<ShotPicture> Pictures)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>The pictures as they are kept in the chat's log.</summary>
    public string Stored => JsonSerializer.Serialize(Pictures, Json);

    /// <summary>Read back from a log row; null when it holds no pictures this build can show.</summary>
    public static WorkShots? FromStored(string? goal, string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return null;
        try
        {
            var pictures = (JsonSerializer.Deserialize<List<ShotPicture>>(stored, Json) ?? [])
                .Where(p => p.Kind == "image" && p.Path.Length > 0).ToList();
            return pictures.Count == 0 ? null : new WorkShots(goal ?? "", pictures);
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
            Pictures.Add(new ShotThumbnailVM(one ? "Finished work" : $"Finished work {index}", resolve(picture.Path), one ? 300 : 200));
        }
    }

    public WorkShots Shots { get; }

    /// <summary>The goal they show the result of (the card's tooltip).</summary>
    public string Goal => Shots.Goal;

    /// <summary>"Screenshot of the finished work", or "Screenshots …" for several.</summary>
    public string Title => Shots.Pictures.Count == 1 ? "Screenshot of the finished work" : "Screenshots of the finished work";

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
    public string MissingText => "This picture is no longer on this PC.";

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
        var image = await ImageThumbnails.LoadAsync(Path, (int)(Height * 2 * 2));
        Thumbnail = image;
        Missing = image is null;
    }
}

public sealed partial class SessionVM
{
    /// <summary>After a goal that finished with something to look at: the offer above the prompt box to take a picture of it
    /// (see <see cref="AgentHost.OfferGoalScreenshot"/>).</summary>
    [ObservableProperty] private ScreenshotOffer? _screenshotOffer;

    /// <summary>Show the pictures of a goal's finished work.</summary>
    public ShotsEntryVM AppendShots(WorkShots shots, Func<string, string?> resolve)
    {
        var entry = new ShotsEntryVM(shots, resolve);
        Entries.Add(entry);
        UpdatedAt = DateTimeOffset.Now;
        ContentChanged?.Invoke();
        return entry;
    }

    /// <summary>Files changed with no tool call of the chat's own to put them on: a background agent's, known once it ended. (They
    /// aren't on a row of the timeline, so they are gone when it is read back from disk.)</summary>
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
