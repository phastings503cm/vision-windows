using CommunityToolkit.Mvvm.ComponentModel;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - Settings › General › How the agent answers › Planning

public sealed partial class AppConfig
{
    /// <summary>Settings › General › Planning: whether a turn shows the Planning → Execution → Validation → Results card —
    /// Automatic (the default: only planned work), Always plan, or Just talk. Stored as "turnStyle" (the Mac's raw values) only
    /// when it isn't the default.</summary>
    [ObservableProperty] private TurnStyle _turnStyle = TurnStyles.Default;

    /// <summary>A stored Planning value as this build reads it: one it knows, else the default.</summary>
    private static TurnStyle StoredTurnStyle(string? raw) => TurnStyles.FromRaw(raw) ?? TurnStyles.Default;

    /// <summary>What Planning writes: nothing for the default, so a settings file only says it when it was changed.</summary>
    private string? TurnStyleToStore => TurnStyle == TurnStyles.Default ? null : TurnStyle.Raw();
}
