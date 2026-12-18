using CommunityToolkit.Mvvm.ComponentModel;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - The chat's unfinished goal (the Resume Goal bar and the plan panel's "Not finished" card)

public sealed partial class SessionVM
{
    /// <summary>The chat's last /goal that did not finish, with how far it got — read from the chat's own timeline when the
    /// chat is opened and whenever a run ends (see <see cref="AgentHost.RefreshResumableGoal"/>). Null while a goal runs, once it
    /// completes, or after the person forgets it. Not kept on its own: the timeline is what survives a restart.</summary>
    [ObservableProperty] private GoalProgress? _resumableGoal;

    /// <summary>Whether the Resume Goal bar and the plan panel's card offer <see cref="ResumableGoal"/> right now: nothing is
    /// running, and the goal was not dropped on purpose with <c>/goal stop</c> (that one still comes back with /goal-resume, but
    /// nothing nags about it).</summary>
    public GoalProgress? OfferedGoal =>
        ResumableGoal is { End: not GoalEnd.Dropped } progress && Goal is null && !Running ? progress : null;
}
