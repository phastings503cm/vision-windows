using System.Windows;
using System.Windows.Input;
using Vision.App.Model;

namespace Vision.App.Views.Chat;

// MARK: - The plan while a run works on it (Vision for macOS 0.26: PlanStrip)
//
// One line above the prompt box: "Step 3 of 6: Wire the flag", and how far the list has got ("3 of 6"). A click shows the whole plan
// (or hides it, as Ctrl+Shift+P does). It draws nothing unless the running turn has a plan with open steps; one item is a note, not a
// plan (SessionVM.PlanLine).

public partial class ChatView
{
    /// <summary>The line follows the open chat's plan and whether its turn runs.</summary>
    private void OnPlanStripChanged(string? property)
    {
        if (property is nameof(SessionVM.PlanLine) or nameof(SessionVM.Todos) or nameof(SessionVM.Running) or nameof(SessionVM.PlanIsCurrent))
            UpdatePlanStrip();
    }

    private void UpdatePlanStrip()
    {
        var line = _session?.PlanLine;
        PlanStrip.Visibility = line is null ? Visibility.Collapsed : Visibility.Visible;
        if (line is null || _session is not { } session) return;
        PlanStripText.Text = line;
        PlanStripCount.Text = session.PlanCount;
        PlanStripProgress.Maximum = Math.Max(1, session.Todos.Count);
        PlanStripProgress.Value = session.PlanStepsDone;
        PlanStrip.ToolTip = _model.PlanPanelVisible ? "Hide the plan (Ctrl+Shift+P)" : "Show the plan (Ctrl+Shift+P)";
    }

    private void PlanStrip_Click(object sender, MouseButtonEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow main) main.ShowPlanPanel(!_model.PlanPanelVisible);
        UpdatePlanStrip();
        e.Handled = true;
    }
}
