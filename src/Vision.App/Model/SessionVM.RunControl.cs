using CommunityToolkit.Mvvm.ComponentModel;

namespace Vision.App.Model;

// MARK: - Run control: the run token, Force Stop, and whether the chat needs the user

public sealed partial class SessionVM
{
    /// <summary>The token of the chat's current run (see <see cref="AgentHost.IsCurrentRun"/>): bumped when a run begins, and
    /// when Force Stop or deleting the chat lets one go, so a run that was let go can't clear or write into what comes after
    /// it. Not observed: nothing draws it.</summary>
    public int RunGeneration { get; set; }

    /// <summary>When Stop was first pressed on the run that is stopping now (Force Stop is offered a while after).</summary>
    public DateTimeOffset? StopRequestedAt { get; set; }

    /// <summary>A turn here ended in an error the user hasn't seen yet (the chat wasn't open in front of them). Cleared when the
    /// chat is opened or sent to. Not kept across launches.</summary>
    [ObservableProperty] private bool _unseenError;
}
