using System.IO;
using System.Windows;
using Vision.App.Model;
using Vision.App.Views;
using Vision.Core;

namespace Vision.App;

public sealed partial class SelfTest
{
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
