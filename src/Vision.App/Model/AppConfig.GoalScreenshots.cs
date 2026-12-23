using CommunityToolkit.Mvvm.ComponentModel;

namespace Vision.App.Model;

// MARK: - Settings › General: how far one turn goes, and the picture of a finished goal

public sealed partial class AppConfig
{
    /// <summary>Settings › General › Cap how long a turn can run: the most steps (a model call and the tools it asks for) one turn
    /// of a chat takes before it pauses for the user. Null, the default: no cap — it works until it is done, the user stops it or
    /// an error ends it, as a /goal does. A /goal or a task-list task isn't held to it (see AgentHost.TurnCap.cs). Applies from
    /// the next message. Stored as "turnStepCap" only while it is on; older builds ignore it.</summary>
    [ObservableProperty] private int? _turnStepCap;

    /// <summary>What the cap starts at when it is switched on. (Work on the screen takes two steps an action — act, then look — so a
    /// much smaller one pauses a GUI task after a few clicks.)</summary>
    public const int SuggestedTurnStepCap = 100;
    public const int TurnStepCapMin = 5;
    public const int TurnStepCapMax = 10_000;

    /// <summary>Settings › General › Offer a screenshot when a goal is done: when a /goal or a task-list task finishes with something
    /// you can see, the chat offers to take a picture of it. On by default; stored as "offersGoalScreenshots" only when off.</summary>
    [ObservableProperty] private bool _offersGoalScreenshots = true;

    /// <summary>A cap as this build keeps it: inside its range, or none.</summary>
    public static int? ClampTurnStepCap(int? cap) => cap is { } steps ? Math.Clamp(steps, TurnStepCapMin, TurnStepCapMax) : null;

    partial void OnTurnStepCapChanged(int? value)
    {
        if (ClampTurnStepCap(value) is var clamped && clamped != value) TurnStepCap = clamped;
    }
}
