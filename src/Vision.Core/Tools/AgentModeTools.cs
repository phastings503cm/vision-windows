using System.Globalization;
using System.Text;

namespace Vision.Core;

// MARK: - Tools for the persistent agent (Agent mode)
//
// Agent mode is one long-running conversation that isn't tied to a project: it saves what it learns, writes reusable
// procedures, and puts work on the calendar. These are the two tools it gets on top of everything else, and the clock
// they share. The same names, arguments and words as Vision for macOS (AgentTools.swift).

/// <summary>
/// `create_skill`: saves a skill the agent wrote straight into the user's skills — active on the next turn, no approval
/// step. Agent mode only, and only while Settings › Agent mode › "Save skills without asking" is on (otherwise the agent
/// gets `propose_skill`, whose draft has to be approved).
/// </summary>
public sealed class CreateSkillTool(SkillLocations? locations = null, Action<string>? onSaved = null) : IToolExecutor
{
    /// <summary>Told the skill's slug once it is live (the app refreshes the prompt's catalog).</summary>
    public Action<string>? OnSaved { get; } = onSaved;

    public const string ToolName = "create_skill";
    public string Name => ToolName;
    public ToolSpec Spec { get; } = new(ToolName,
        "Save a reusable skill now. It's active from the next turn, in every chat. Use it after finishing a multi-step " +
        "procedure you'd want to repeat, or when the user corrects how something should be done. Saving under an existing " +
        "name replaces that skill, so use this to improve one. Tell the user in one line what you saved.",
        """
        {"type":"object","properties":{
            "name":{"type":"string","description":"lowercase-hyphen name, e.g. weekly-ticket-sweep"},
            "description":{"type":"string","description":"One or two sentences: when to use this skill, with trigger words"},
            "instructions":{"type":"string","description":"The skill body in Markdown: goal, numbered steps, exact commands, gotchas"}
        },"required":["name","description","instructions"]}
        """);

    public SkillLocations Locations { get; } = locations ?? SkillLocations.Standard;

    public Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken) =>
        Task.FromResult<ToolResult>(Execute(arguments));

    private string Execute(string arguments)
    {
        var args = JsonArgs.Object(arguments);
        var slug = SkillNaming.Slug(JsonArgs.String(args, "name") ?? "");
        var description = (JsonArgs.String(args, "description") ?? "").Trim();
        var instructions = (JsonArgs.String(args, "instructions") ?? "").Trim();
        if (slug.Length == 0) return "Error: give the skill a lowercase-hyphen name.";
        if (description.Length == 0) return "Error: the description must say when to use the skill.";
        if (instructions.Length < 20) return "Error: the instructions are empty or too short to be useful.";
        if (instructions.Length > 60_000)
            return "Error: the instructions are too long (max 60,000 characters). Split it, or keep reference material in a file.";
        var text = $"---\nname: {slug}\ndescription: {SkillDocument.Scalar(description)}\n---\n\n{instructions}\n";
        try
        {
            // Stage it, then land it in the user's own skills (every project) — replacing a skill of the same name, which is
            // how the agent improves one rather than adding a near-duplicate.
            var draft = SkillDrafts.Create(text, SkillScope.User, null, "agent", locations: Locations);
            var path = SkillDrafts.Approve(draft, null, ConflictPolicy.Replace, Locations);
            var issues = SkillLint.Check(text).Where(i => i.Severity >= SkillIssueSeverity.Warning).ToList();
            OnSaved?.Invoke(slug);
            var output = new StringBuilder($"Saved skill “{slug}” to {path}. It is active from the next turn, in every chat.");
            if (issues.Count > 0) output.Append("\nNotes: ").Append(string.Join(" ", issues.Select(i => i.Message)));
            return output.ToString();
        }
        catch (Exception error) when (error is SkillException or IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException)
        {
            return "Error: " + error.Message;
        }
    }
}

/// <summary>Turns the arguments of `schedule_task` into a schedule, so the error wording is in one place.</summary>
public static class ScheduleRequest
{
    public sealed record ScheduleProblem(string Message);

    /// <summary>Exactly one of at / cron / every_minutes → a schedule.</summary>
    public static (AutomationSchedule? Schedule, string? Error) Parse(string? at, string? cron, int? everyMinutes,
                                                                     DateTimeOffset now)
    {
        var given = (at is not null ? 1 : 0) + (cron is not null ? 1 : 0) + (everyMinutes is not null ? 1 : 0);
        if (given != 1) return (null, "Give exactly one of `at`, `cron` or `every_minutes`.");
        if (at is not null)
        {
            if (!DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeLocal, out var when))
                return (null, "`at` must be ISO-8601 with an offset, like 2026-11-05T09:00:00-08:00.");
            if (when <= now) return (null, "That time has already passed.");
            return (new AutomationSchedule.Once(when), null);
        }
        if (cron is not null)
        {
            var expression = cron.Trim();
            if (expression.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length != 5
                || !CronParser.IsValid(expression)
                || AutomationNext.Next(new AutomationSchedule.Cron(expression, TimeZoneInfo.Local.Id), now) is null)
                return (null, "`cron` must be a valid 5-field expression, like 30 8 * * 1-5.");
            return (new AutomationSchedule.Cron(expression, TimeZoneInfo.Local.Id), null);
        }
        if (everyMinutes is not { } minutes || minutes < 1) return (null, "`every_minutes` must be at least 1.");
        return (new AutomationSchedule.Interval(minutes * 60, now), null);
    }
}

/// <summary>`schedule_task`: puts a prompt on the user's calendar (the Automations mode), when the user asks. Nothing is
/// scheduled that they didn't ask for.</summary>
public sealed class ScheduleTaskTool(Func<Automation, string> add, SkillLocations? locations = null) : IToolExecutor
{
    public const string ToolName = "schedule_task";
    public string Name => ToolName;
    public ToolSpec Spec { get; } = new(ToolName,
        "Schedule a prompt to run unattended later in its own chat, when the user asks for a reminder or recurring or " +
        "future work. It shows on the calendar in Automations. Don't schedule anything the user didn't ask for. Give " +
        "exactly one of at, cron or every_minutes.",
        """
        {"type":"object","properties":{
            "name":{"type":"string","description":"Short name shown on the calendar"},
            "prompt":{"type":"string","description":"The full instructions the run gets; it has no memory of this chat, so include everything it needs"},
            "at":{"type":"string","description":"One run: ISO-8601 with offset, e.g. 2026-11-05T09:00:00-08:00"},
            "cron":{"type":"string","description":"Recurring: 5-field cron in the user's time zone, e.g. 30 8 * * 1-5"},
            "every_minutes":{"type":"integer","description":"Recurring: run every N minutes"}
        },"required":["name","prompt"]}
        """);

    public Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var args = JsonArgs.Object(arguments);
        var name = (JsonArgs.String(args, "name") ?? "").Trim();
        var prompt = (JsonArgs.String(args, "prompt") ?? "").Trim();
        if (name.Length == 0 || prompt.Length == 0) return Task.FromResult<ToolResult>("Error: name and prompt are required.");
        var every = args["every_minutes"] is { } node && node.GetValueKind() == System.Text.Json.JsonValueKind.Number
            ? node.GetValue<int>()
            : (int?)null;
        var (schedule, error) = ScheduleRequest.Parse(JsonArgs.String(args, "at"), JsonArgs.String(args, "cron"), every,
            DateTimeOffset.Now);
        if (schedule is null) return Task.FromResult<ToolResult>("Error: " + error);
        // A reminder belongs to the calendar, not to the chat's folder: the agent's own scratch folder would be deleted
        // with the thread. No project, so it runs in its own scratch folder.
        var automation = new Automation
        {
            Name = name,
            Prompt = prompt,
            Schedule = schedule,
            ProjectPath = context.WorkspaceIsScratch ? null : SafeProject(context.Workspace),
        };
        var result = add(automation);
        return Task.FromResult<ToolResult>(result);
    }

    /// <summary>The workspace path, unless it is the app's own scratch area (which is never a project).</summary>
    private static string? SafeProject(string workspace) =>
        workspace.Replace('\\', '/').Contains("/Chats/", StringComparison.OrdinalIgnoreCase)
        || workspace.Replace('\\', '/').Contains("/agent/", StringComparison.OrdinalIgnoreCase)
        || workspace.Replace('\\', '/').EndsWith("/Chats", StringComparison.OrdinalIgnoreCase)
        || workspace.Replace('\\', '/').EndsWith("/agent", StringComparison.OrdinalIgnoreCase)
            ? null
            : workspace;
}

/// <summary>`cancel_scheduled_task`: removes one from the calendar, by the id `list_scheduled_tasks` gave.</summary>
public sealed class CancelScheduledTaskTool(Func<string, bool> cancel) : IToolExecutor
{
    public const string ToolName = "cancel_scheduled_task";
    public string Name => ToolName;
    public ToolSpec Spec { get; } = new(ToolName,
        "Remove a scheduled task from Automations, by the id from list_scheduled_tasks. Only when the user asks.",
        """{"type":"object","properties":{"id":{"type":"string"}},"required":["id"]}""");

    public Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var id = JsonArgs.String(JsonArgs.Object(arguments), "id");
        if (id is null || !cancel(id)) return Task.FromResult<ToolResult>("Error: no scheduled task has that id.");
        return Task.FromResult<ToolResult>("Removed.");
    }
}

// MARK: - The prompt

/// <summary>The system prompt's Agent mode section — the habits that make a thread a personal agent rather than a one-off
/// coding session, in the Mac's words.</summary>
public static class AgentModePrompt
{
    public const string Section =
        "--- Agent mode ---\n" +
        "You are the user's persistent personal agent, not a one-off coding session. This conversation carries on " +
        "indefinitely: old turns get summarized, so anything worth keeping belongs in memory or a skill.\n" +
        "- Memory: you sit on top of the harness's general memory — durable facts about the user, the people they work " +
        "with, their projects and preferences — and it is yours in every conversation. Call `save_memory` without asking " +
        "whenever you learn a lasting fact. Before asking the user anything, check `read_memory` (all: true reaches further " +
        "back), and `chat_search` finds what other conversations already established. Assume the memory is there; use it.\n" +
        "- The harness itself: `harness_info` shows what it has (vault, automations, prompt history, data folder); " +
        "`vault_add`/`vault_update`/`vault_delete` manage credentials (the user may hand you a secret or a file of them to " +
        "import — never ask for one already stored); `import_memory` pulls memories in from other installs (OpenClaw, Vision " +
        "backups) into the general memory so they're available everywhere; `automation_run` fires a scheduled job now.\n" +
        "- Skills: after finishing a multi-step procedure you'd want to repeat, or when the user corrects how something " +
        "should be done, save it. Use `create_skill` if you have it, otherwise `propose_skill`. Improve an existing skill " +
        "rather than adding a near-duplicate. Mention what you saved in one line.\n" +
        "- Time: use `schedule_task` when the user asks for a reminder or for work later or on a schedule. It shows on their " +
        "calendar. Never schedule anything they didn't ask for.\n" +
        "- Be direct and take initiative on what they asked for. Your working folder is your own scratch space; the user can " +
        "add project folders to this thread.";

    /// <summary>The nudge after a turn that took many tool calls: the procedure may be worth keeping.</summary>
    public const string SkillNudge =
        "\n\n[Harness note, not from the user: your previous turn took many tool calls. If that procedure is likely to come " +
        "up again, capture it as a skill before or after answering this message.]";
}
