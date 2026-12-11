using System.IO;
using System.Windows;
using Vision.App.Model;
using Vision.App.Views;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App;

public sealed partial class SelfTest
{
    /// <summary>Agent mode (Ctrl+3): the persistent thread, with what it remembers and the skill it kept — against demo data,
    /// with nothing sent anywhere.</summary>
    private async Task PrepareAgentMode(AppModel model, Window window)
    {
        try
        {
            model.Mode = WorkspaceMode.Agent;
            var thread = model.Host.EnterAgentMode();
            thread.AppendMessage(MessageRole.User, "Remember that the staging server is called orion, and keep the weekly sweep procedure as a skill.");
            thread.AppendMessage(MessageRole.Assistant,
                "Saved to memory: the staging server is called orion.\n\n" +
                "And the sweep is a skill now — **weekly-ticket-sweep** — active from the next turn in every chat:\n\n" +
                "1. Open the 503cm-help queue and filter to New.\n2. Route each ticket to its group.\n3. Post the count here.");
            thread.AddFinishedTool("t1", "save_memory", "the staging server is called orion", "Saved", "Remembered.", true, DateTimeOffset.Now);
            thread.AddFinishedTool("t2", "create_skill", "weekly-ticket-sweep", "Saved skill", "Saved skill “weekly-ticket-sweep”.", true, DateTimeOffset.Now.AddSeconds(1));
            await Settle();
            Capture(window, "agent-mode");
        }
        catch (Exception error)
        {
            Fail("agent mode", error);
        }
    }

    /// <summary>The Automations mode's picture (10-19 #20): a calendar with what is coming, the list, and one automation's
    /// history — against built-in demo data, no timer running, nothing sent anywhere.</summary>
    private async Task PrepareAutomations(AppModel model, Window window)
    {
        try
        {
            var now = DateTimeOffset.Now;
            var store = model.Host.Automations;
            store.Add(new Automation
            {
                Name = "Ticket sync",
                Prompt = "Read the new tickets in the 503cm-help queue and route each one to the right group.",
                Schedule = new AutomationSchedule.Cron("30 8 * * 1-5", TimeZoneInfo.Local.Id),
                ProjectPath = Project,
                LastRunAt = now.AddHours(-3), LastStatus = "completed", LastDuration = 74, RunCount = 12,
                History =
                [
                    new AutomationRun(now.AddDays(-2).Date.AddHours(8.5), "completed", 61, null, "Routed 4 tickets."),
                    new AutomationRun(now.AddDays(-1).Date.AddHours(8.5), "completed", 58, null, "Routed 2 tickets."),
                    new AutomationRun(now.AddHours(-3), "completed", 74, null, "Routed 5 tickets; 1 needs a person."),
                ],
            });
            store.Add(new Automation
            {
                Name = "Check the build",
                Prompt = "Run the test suite on the default branch and report anything that failed.",
                Schedule = new AutomationSchedule.Cron("0 9 * * 1", TimeZoneInfo.Local.Id),
                LastRunAt = now.AddDays(-6), LastStatus = "failed", LastDuration = 12, RunCount = 4,
                History = [new AutomationRun(now.AddDays(-6), "failed", 12, null, "dotnet test exited 1.")],
            });
            store.Add(new Automation
            {
                Name = "Nightly backup",
                Prompt = "Export everything and check the archive reads back.",
                Schedule = new AutomationSchedule.Interval(6 * 3600, null),
                Enabled = false, RunCount = 0,
            });
            await Settle();
            model.Mode = WorkspaceMode.Automations;
            await Settle(600);
            Capture(window, "automations");
            model.Mode = WorkspaceMode.Chat;
        }
        catch (Exception error)
        {
            Fail("automations", error);
        }
    }
}
