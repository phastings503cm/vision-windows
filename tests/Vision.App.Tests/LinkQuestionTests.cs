using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Vision.App.Views.Tray;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>A vision:// link's question comes up on top of whatever you were typing in, so nothing typed into it says yes.</summary>
public sealed class LinkQuestionTests
{
    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T found) yield return found;
            foreach (var inner in All<T>(child)) yield return inner;
        }
    }

    [Fact]
    public void NothingTypedIntoALinksQuestionSaysYes() => UiThread.Run(() =>
    {
        var request = new AgentLaunchRequest("fix the tests", null, AgentLaunchMode.Chat, false);
        var plan = AgentLaunchPlan.Make(request, null, "agent");
        var questions = new[]
        {
            LinkConfirmation.StartQuestion(request, plan, PermissionPreset.WorkspaceWrite),
            LinkConfirmation.StartQuestion(request with { AsGoal = true }, plan, PermissionPreset.WorkspaceWrite),
            new LinkQuestion("Stop all agents?", "A vision:// link asks to stop everything.", "Stop All", destructive: true),
        };
        Assert.Equal(new[] { "Start Agent", "Run Goal", "Stop All" }, questions.Select(q => q.Accept.Content as string ?? "").ToArray());
        foreach (var question in questions)
        {
            // No access keys: WPF presses one for the bare letter typed into a window whose focus doesn't take text.
            Assert.All(All<Button>(question), button => Assert.DoesNotContain('_', Assert.IsType<string>(button.Content)));
            // Enter and Esc mean Cancel, and yes waits until the window has been in front a moment.
            Assert.False(question.Accept.IsDefault);
            Assert.True(question.Cancel.IsDefault);
            Assert.True(question.Cancel.IsCancel);
            Assert.False(question.Accept.IsEnabled);
            // A letter typed into it (into the read-only task, when there is one) is taken before anything can match it.
            var target = (IInputElement?)All<TextBox>(question).FirstOrDefault() ?? question.Cancel;
            var typed = new TextCompositionEventArgs(Keyboard.PrimaryDevice, new TextComposition(InputManager.Current, target, "s"))
            {
                RoutedEvent = TextCompositionManager.PreviewTextInputEvent,
            };
            target.RaiseEvent(typed);
            Assert.True(typed.Handled);
            Assert.False(question.Accepted);
            question.Close();
        }
        return Task.CompletedTask;
    });

    [Fact]
    public void TheStartQuestionShowsTheWholeTaskAndHowLongItIs() => UiThread.Run(() =>
    {
        var prompt = "Summarize the README\n\nthen fix the tests";
        var request = new AgentLaunchRequest(prompt, null, null, false);
        var question = LinkConfirmation.StartQuestion(request, AgentLaunchPlan.Make(request, null, "agent"), PermissionPreset.WorkspaceWrite);
        var task = Assert.Single(All<TextBox>(question));
        Assert.Equal(prompt, task.Text);
        Assert.True(task.IsReadOnly);
        Assert.Contains(All<TextBlock>(question), block => block.Text == "The task — 3 lines, 40 characters");
        Assert.Contains(All<TextBlock>(question), block => block.Text.Contains("without a project", StringComparison.Ordinal));
        question.Close();
        return Task.CompletedTask;
    });
}
