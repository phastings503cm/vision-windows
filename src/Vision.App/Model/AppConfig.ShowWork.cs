using CommunityToolkit.Mvvm.ComponentModel;

namespace Vision.App.Model;

// MARK: - Settings › General › Show the work after each iteration (Vision for macOS 0.26)
//
// Automatically (the default): after a message or a round of a goal that changed something you can see, the chat shows a picture of
// it, or a short video when it moves, with what the chat may do already; what would need your permission is offered instead. Ask: only
// the offer. Off: neither. It replaces 0.25's switch for the offer after a goal, and keeps its meaning: an offer switched off is Off.

/// <summary>Settings › General › Show the work after each iteration.</summary>
public enum WorkPictures
{
    /// <summary>The agent shows it by itself, with what the chat may do already. What needs more is offered.</summary>
    Automatic,
    /// <summary>It is offered, and shown after a click.</summary>
    Ask,
    Off,
}

public static class WorkPicturesModes
{
    public static IReadOnlyList<WorkPictures> All { get; } = [WorkPictures.Automatic, WorkPictures.Ask, WorkPictures.Off];

    public static string Label(this WorkPictures mode) => mode switch
    {
        WorkPictures.Ask => "Ask",
        WorkPictures.Off => "Off",
        _ => "Automatically",
    };

    public static string Detail(this WorkPictures mode) => mode switch
    {
        WorkPictures.Ask => "The chat offers a picture or a short video above the message box. Taking one uses the chat's model.",
        WorkPictures.Off => "No pictures and no offers.",
        _ => "The chat shows a picture of what changed, or a short video when it moves. It uses the chat's model and may add a few steps. If a picture needs your permission, the chat offers it instead.",
    };

    /// <summary>The stored value (the Mac's raw values: "automatic", "ask", "off").</summary>
    public static string Raw(this WorkPictures mode) => mode switch
    {
        WorkPictures.Ask => "ask",
        WorkPictures.Off => "off",
        _ => "automatic",
    };

    public static WorkPictures? FromRaw(string? raw) => raw switch
    {
        "automatic" => WorkPictures.Automatic,
        "ask" => WorkPictures.Ask,
        "off" => WorkPictures.Off,
        _ => null,
    };
}

public sealed partial class AppConfig
{
    /// <summary>Settings › General › Show the work after each iteration. Stored as "workPictures" when it isn't the default; a settings
    /// file from before it has only "offersGoalScreenshots", and an offer switched off there is Off here.</summary>
    [ObservableProperty] private WorkPictures _workPictures = WorkPictures.Automatic;

    /// <summary>(The two settings follow each other: an older build still reads the offer's switch.)</summary>
    private bool _syncingPictures;

    partial void OnWorkPicturesChanged(WorkPictures value)
    {
        if (_syncingPictures) return;
        _syncingPictures = true;
        OffersGoalScreenshots = value != WorkPictures.Off;
        _syncingPictures = false;
    }

    partial void OnOffersGoalScreenshotsChanged(bool value)
    {
        if (_syncingPictures) return;
        _syncingPictures = true;
        WorkPictures = value ? WorkPictures == WorkPictures.Off ? WorkPictures.Automatic : WorkPictures : WorkPictures.Off;
        _syncingPictures = false;
    }

    /// <summary>A stored value as this build reads it: one it knows, else what the older switch said (on: Automatically).</summary>
    internal static WorkPictures StoredWorkPictures(string? raw, bool offered) =>
        WorkPicturesModes.FromRaw(raw) ?? (offered ? WorkPictures.Automatic : WorkPictures.Off);

    /// <summary>What is written: nothing for the default.</summary>
    private string? WorkPicturesToStore => WorkPictures == WorkPictures.Automatic ? null : WorkPictures.Raw();
}
