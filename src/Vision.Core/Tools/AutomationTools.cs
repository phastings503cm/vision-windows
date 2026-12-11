namespace Vision.Core;

// MARK: - automation_run: fire a scheduled automation now

/// <summary>`automation_run`: fire a scheduled automation right now, by id or name — the same as pressing Run in the
/// Automations calendar. It still runs in its own unattended chat, as usual.</summary>
public sealed class AutomationRunTool(Func<string, string, bool> run) : IToolExecutor
{
    public const string ToolName = "automation_run";
    public string Name => ToolName;
    public ToolSpec Spec { get; } = new(ToolName,
        "Run a scheduled automation now (it still runs in its own unattended chat, as usual). Pass id or name from the " +
        "automations list. Only when the user asks.",
        """{"type":"object","properties":{"id":{"type":"string"},"name":{"type":"string"}},"required":[]}""");

    public Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var args = JsonArgs.Object(arguments);
        var id = JsonArgs.String(args, "id") ?? "";
        var name = JsonArgs.String(args, "name") ?? "";
        if (id.Length == 0 && name.Length == 0)
            return Task.FromResult<ToolResult>("Error: pass id or name (the automations list shows both).");
        if (!run(id, name)) return Task.FromResult<ToolResult>("Error: no automation has that id or name.");
        return Task.FromResult<ToolResult>("Running — it works in its own chat; its history lands in Automations.");
    }
}

/// <summary>`list_scheduled_tasks`: what the harness has scheduled, with each one's next run — the automations the calendar
/// shows. The Mac lists them in harness_info; here they get their own tool, because a library can be long.</summary>
public sealed class ListScheduledTasksTool(Func<IReadOnlyList<(Automation Automation, DateTimeOffset? Next)>> list) : IToolExecutor
{
    public const string ToolName = "list_scheduled_tasks";
    public string Name => ToolName;
    public ToolSpec Spec { get; } = new(ToolName,
        "List the scheduled automations: name, id, schedule, whether it is on, and when it next runs. Use it before " +
        "automation_run, or to answer \"what runs on Mondays?\".",
        """{"type":"object","properties":{}}""");

    public Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var tasks = list();
        if (tasks.Count == 0)
            return Task.FromResult<ToolResult>("No automations are scheduled. Add one in the Automations mode.");
        var lines = new List<string> { $"{tasks.Count} automation{(tasks.Count == 1 ? "" : "s")}:" };
        foreach (var (automation, next) in tasks)
        {
            var when = next is { } at ? at.LocalDateTime.ToString("yyyy-MM-dd HH:mm") : "never";
            lines.Add($"- {automation.Name} ({automation.Id[..Math.Min(8, automation.Id.Length)]}) · {automation.Schedule.Label} · " +
                      $"{(automation.Enabled ? "on" : "off")} · next {when}" +
                      (automation.LastRunAt is { } last ? $" · last run {last.LocalDateTime:yyyy-MM-dd HH:mm} {automation.LastStatus}" : ""));
        }
        return Task.FromResult<ToolResult>(string.Join("\n", lines));
    }
}
