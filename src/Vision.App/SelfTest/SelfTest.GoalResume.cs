using System.Windows;
using Vision.App.Model;
using Vision.App.Views;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App;

// MARK: - An unfinished goal: the Resume Goal bar and the plan panel's card

public sealed partial class SelfTest
{
    /// <summary>A goal Stop left after four rounds with three of its five steps done: the bar above the prompt box reads "Goal not
    /// finished · stopped after 4 rounds · 3 of 5 steps done" with Resume Goal and ✕, and the plan panel shows the "Not finished"
    /// card. Reported under "goal-resume".</summary>
    private async Task CaptureGoalResume(MainWindow window, AppModel model)
    {
        try
        {
            var chat = model.NewChat();
            chat.Title = "Release notes";
            model.Mode = WorkspaceMode.Chat;
            model.Select(chat.Id);
            var at = DateTimeOffset.Now.AddMinutes(-20);
            chat.AppendMessage(MessageRole.User, GoalRecall.KickoffPrefix + "write the release notes for 0.23 and check every link", at);
            chat.AppendMessage(MessageRole.Assistant, "Listing what changed since 0.22.", at.AddMinutes(1));
            chat.AddFinishedTool("selftest-goal-todos", TodoWriteTool.ToolName, "5 steps", "Task list updated",
                "Task list updated:\n✓ list the changes\n✓ group them by area\n✓ write the draft\n◐ check every link\n☐ proofread", true, at.AddMinutes(2));
            for (var round = 2; round <= 4; round++)
                chat.AppendMessage(MessageRole.User, $"↻ round {round}: keep going", at.AddMinutes(round * 3));
            chat.AppendMessage(MessageRole.Assistant, "Checking the links in the Windows section.", at.AddMinutes(13));
            chat.Note("Stopped. The goal was not finished — send `/goal-resume` (or press Resume Goal) to carry on from where it stopped.");
            model.Host.RefreshResumableGoal(chat);
            await Settle();

            var view = window.SelfTestChatView;
            const string expected = "Goal not finished · stopped after 4 rounds · 3 of 5 steps done";
            if (view.GoalResumeBanner.Visibility != Visibility.Visible)
                throw new InvalidOperationException("the Resume Goal bar is not showing");
            if (view.GoalResumeTitle.Text != expected)
                throw new InvalidOperationException($"the bar reads \"{view.GoalResumeTitle.Text}\"");
            if (!view.ResumeGoalButton.IsEnabled) throw new InvalidOperationException("Resume Goal is disabled in an idle chat");
            Note($"goal-resume: {view.GoalResumeTitle.Text}");
            Capture(window, "goal-resume");

            window.ShowPlanPanel(true);
            await Settle(1000);
            Capture(window, "plan-goal-resume");
            window.ShowPlanPanel(false);

            // Working on something else: the bar steps aside.
            chat.Running = true;
            await Settle(200);
            if (view.GoalResumeBanner.Visibility == Visibility.Visible) throw new InvalidOperationException("the bar shows while the chat works");
            chat.Running = false;
        }
        catch (Exception error)
        {
            Fail("goal-resume", error);
        }
    }
}
