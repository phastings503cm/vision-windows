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

public sealed partial class SessionVM
{
    /// <summary>The current turn shows its plan card (Settings › General › Planning): from the start under Always plan, otherwise
    /// once the work turns out to be planned — the agent laid out a step list or proposed a plan, or it is a /goal or a task-list
    /// task (AgentHost.ConversationLook.cs). A question or a small task never gets it and is simply answered; the phases still run
    /// underneath (they time the turn and feed the Prompts timeline).</summary>
    [ObservableProperty] private bool _turnPlanned;
}
