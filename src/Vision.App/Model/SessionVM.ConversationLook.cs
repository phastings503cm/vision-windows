using CommunityToolkit.Mvvm.ComponentModel;

namespace Vision.App.Model;

// MARK: - How a conversation looks (Vision for macOS 0.23)
//
// The transcript folds runs of finished tool calls into one line (Views/Chat/ToolRunFolder.cs): a call standing on its own (a
// skill, one with pictures) sits close to the tool rows around it.

public sealed partial class ToolEntryVM
{
    /// <summary>The space under a tool row followed by a turn of the conversation (a message, the working line); one followed by
    /// another tool row of the same run of work sits <see cref="Vision.Core.TranscriptFolding.ToolGap"/> above it.</summary>
    public const double TurnGap = 14;

    /// <summary>The space under this call's row when it stands on its own in the transcript (set by the folding).</summary>
    [ObservableProperty] private double _gapBelow = TurnGap;
}
