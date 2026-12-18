using System.Windows;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Chat;

// MARK: - The Resume Goal bar
//
// Above the prompt box when the chat's last /goal didn't finish and nothing is running: "Goal not finished · stopped after 4
// rounds · 3 of 5 steps done", the goal on one line, Resume Goal (which sends /goal-resume) and a ✕ that forgets the goal.
// A goal dropped on purpose with /goal stop isn't offered (it still comes back with /goal-resume).

public partial class ChatView
{
    /// <summary>The bar's state follows the open chat's unfinished goal, its running goal and whether it is working.</summary>
    private void OnGoalResumeChanged(string? property)
    {
        if (property is nameof(SessionVM.ResumableGoal) or nameof(SessionVM.Goal) or nameof(SessionVM.Running)) UpdateGoalResume();
    }

    private void UpdateGoalResume()
    {
        var offered = _session?.OfferedGoal;
        GoalResumeBanner.Visibility = offered is null ? Visibility.Collapsed : Visibility.Visible;
        if (offered is null) return;
        GoalResumeTitle.Text = "Goal not finished · " + LowerFirst(GoalRecall.ProgressLine(offered));
        GoalResumeText.Text = offered.Goal.ReplaceLineEndings(" ");
        GoalResumeBanner.ToolTip = offered.Goal;
        ResumeGoalButton.ToolTip = AgentHost.ResumeGoalTooltip;
        ResumeGoalButton.IsEnabled = _session is { Running: false };
    }

    private void ResumeGoal_Click(object sender, RoutedEventArgs e)
    {
        if (_session is { Running: false } session) _model.Send("/goal-resume", session);
    }

    private void ForgetGoal_Click(object sender, RoutedEventArgs e)
    {
        if (_session is { } session) _model.Host.ForgetGoal(session);
    }

    private static string LowerFirst(string text) => text.Length == 0 ? text : char.ToLowerInvariant(text[0]) + text[1..];
}
