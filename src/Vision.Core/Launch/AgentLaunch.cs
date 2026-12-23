using System.Text;

namespace Vision.Core;

// MARK: - Starting an agent from outside the window
//
// The tray launcher, a vision:// link and the taskbar's Jump List all start agents the same way: a new chat in the background,
// sent one prompt, under the permissions new chats of its kind start with — exactly as if the prompt had been typed. What they
// ask for is checked here, so nothing from outside can point an agent at an arbitrary folder or run a slash command. The same
// rules as Vision for macOS (URLCommands.swift, AgentLauncher.swift).

/// <summary>What kind of conversation an agent started from outside the window runs in.</summary>
public enum AgentLaunchMode { Chat, Code, Agent }

public static class AgentLaunchModes
{
    public static IReadOnlyList<AgentLaunchMode> All { get; } = [AgentLaunchMode.Chat, AgentLaunchMode.Code, AgentLaunchMode.Agent];

    public static string Label(this AgentLaunchMode mode) => mode switch
    {
        AgentLaunchMode.Code => "Code",
        AgentLaunchMode.Agent => "Agent",
        _ => "Chat",
    };

    public static string RawValue(this AgentLaunchMode mode) => mode switch
    {
        AgentLaunchMode.Code => "code",
        AgentLaunchMode.Agent => "agent",
        _ => "chat",
    };

    /// <summary>"code", "Code", "coding" all mean code mode; anything else is null.</summary>
    public static AgentLaunchMode? Parse(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "chat" or "conversation" => AgentLaunchMode.Chat,
        "code" or "coding" or "project" => AgentLaunchMode.Code,
        "agent" or "thread" => AgentLaunchMode.Agent,
        _ => null,
    };
}

/// <summary>Why a launch from outside was refused.</summary>
public enum LaunchInputError { EmptyPrompt, PromptTooLong, SlashCommand, UnknownProject, UnknownMode, UnknownCommand, NotVisionLink, LinkTooLong }

/// <summary>A launch refused, with words fit for a banner or the launcher's status line.</summary>
public sealed class LaunchInputException(LaunchInputError error, string? detail = null) : Exception(Describe(error, detail))
{
    public LaunchInputError Error { get; } = error;

    private static string Describe(LaunchInputError error, string? detail)
    {
        var app = AppPaths.FolderName;
        var what = AgentLaunchRequest.Shorten(AgentLaunchRequest.Clean(detail ?? ""), 40);
        return error switch
        {
            LaunchInputError.EmptyPrompt => "There was no task to give the agent.",
            LaunchInputError.PromptTooLong => $"The task is too long (over {AgentLaunchRequest.MaxPromptLength.ToString(System.Globalization.CultureInfo.InvariantCulture)} characters).",
            LaunchInputError.SlashCommand => $"Only a plain task or /goal can be started from outside {app}.",
            LaunchInputError.UnknownProject => $"“{what}” isn't one of your recent projects in {app}.",
            LaunchInputError.UnknownMode => $"“{what}” isn't a mode — use chat, code or agent.",
            LaunchInputError.UnknownCommand => $"{app} doesn't know the link command “{what}”.",
            LaunchInputError.LinkTooLong => $"The link is too long (over {VisionLink.MaxLength:N0} characters).",
            _ => "That isn't a vision:// link.",
        };
    }
}

/// <summary>A request from outside the window to start an agent with a prompt. It only ever creates a chat and sends it one
/// prompt: everything the agent then does is governed by the permission preset new chats start with.</summary>
/// <param name="Prompt">The prompt, cleaned: trimmed, no control characters but newlines and tabs.</param>
/// <param name="ProjectPath">A recent project's path, or null (the open project in code mode, no project in chat mode).</param>
/// <param name="Mode">Null: code mode when there is a project to work in, chat otherwise.</param>
/// <param name="AsGoal">Run it as /goal: the agent keeps working, round after round, until it declares the goal done.</param>
public sealed record AgentLaunchRequest(string Prompt, string? ProjectPath, AgentLaunchMode? Mode, bool AsGoal)
{
    /// <summary>The longest prompt accepted from outside (a little over a long page of text).</summary>
    public const int MaxPromptLength = 20_000;

    /// <summary>What is sent: the prompt, or <c>/goal &lt;prompt&gt;</c>.</summary>
    public string Text => AsGoal ? "/goal " + Prompt : Prompt;

    /// <summary>The prompt shortened for a one-line confirmation ("fix the failing tests in…").</summary>
    public string ShortPrompt => Shorten(Prompt);

    /// <summary>A request from loosely typed input, checked: a non-empty prompt that isn't a slash command (other than
    /// <c>/goal</c>), a project that is one of <paramref name="recentProjects"/> (by path or folder name), and a mode Vision
    /// knows. Throws <see cref="LaunchInputException"/> otherwise.</summary>
    public static AgentLaunchRequest Validated(string? prompt, string? project, string? mode, bool goal, IReadOnlyList<string> recentProjects)
    {
        var text = Clean(prompt ?? "");
        var asGoal = goal;
        // "/goal fix the tests" typed into the prompt means the same as asking for a goal.
        foreach (var prefix in new[] { "/goal ", "/goal\n", "/goal\t" })
        {
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            text = text[prefix.Length..].Trim();
            asGoal = true;
            break;
        }
        if (text.Length == 0 || text.Equals("/goal", StringComparison.OrdinalIgnoreCase)) throw new LaunchInputException(LaunchInputError.EmptyPrompt);
        if (text.Length > MaxPromptLength) throw new LaunchInputException(LaunchInputError.PromptTooLong);
        // Slash commands (/clear, a skill's /deploy) are for the chat's own composer, not a link.
        if (text.StartsWith('/')) throw new LaunchInputException(LaunchInputError.SlashCommand);
        return new AgentLaunchRequest(text, ProjectNamed(project, recentProjects), ModeNamed(mode), asGoal);
    }

    /// <summary>The recent project <paramref name="raw"/> names, null when it names none; throws when it names one that isn't
    /// recent.</summary>
    public static string? ProjectNamed(string? raw, IReadOnlyList<string> recentProjects)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return MatchProject(raw, recentProjects) ?? throw new LaunchInputException(LaunchInputError.UnknownProject, raw);
    }

    /// <summary>The mode <paramref name="raw"/> names, null when it names none; throws for a word that isn't a mode.</summary>
    public static AgentLaunchMode? ModeNamed(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return AgentLaunchModes.Parse(raw) ?? throw new LaunchInputException(LaunchInputError.UnknownMode, raw);
    }

    /// <summary>Trimmed, with control characters other than newline and tab removed (a carriage return goes too), the
    /// characters that change what is shown without showing themselves removed (<see cref="IsHidden"/>), and no more than two
    /// blank lines in a row. What a link's confirmation shows is then what the model reads: nothing out of order, nothing
    /// invisible, nothing pushed out of sight below a screenful of empty lines.</summary>
    public static string Clean(string text)
    {
        var kept = new StringBuilder(text.Length);
        Span<char> units = stackalloc char[2];
        foreach (var rune in text.EnumerateRunes())
        {
            // Line and paragraph separators are line breaks: counted and shown as such.
            if (rune.Value is 0x2028 or 0x2029)
            {
                kept.Append('\n');
                continue;
            }
            if (rune.Value is not ('\n' or '\t') && (Rune.IsControl(rune) || IsHidden(rune))) continue;
            kept.Append(units[..rune.EncodeToUtf16(units)]);
        }
        return WithoutLongGaps(kept.ToString()).Trim();
    }

    /// <summary>Bidi embeddings, overrides and isolates (they can reorder what is shown), zero-width spaces, the word joiner and
    /// the byte-order mark, and tag characters (invisible, but a model reads them as text). Zero-width joiners and
    /// non-joiners, and the left-to-right and right-to-left marks, stay: emoji and right-to-left writing need them, and they
    /// hide nothing.</summary>
    public static bool IsHidden(Rune rune) => rune.Value is (>= 0x202A and <= 0x202E) or (>= 0x2066 and <= 0x2069)
        or 0x200B or 0x2060 or 0xFEFF or (>= 0xE0000 and <= 0xE007F);

    /// <summary>At most two blank lines in a row (a line of spaces is blank).</summary>
    private static string WithoutLongGaps(string text)
    {
        if (!text.Contains('\n')) return text;
        var lines = new List<string>();
        var blank = 0;
        foreach (var line in text.Split('\n'))
        {
            if (line.Trim().Length > 0)
            {
                blank = 0;
                lines.Add(line);
            }
            else if (++blank <= 2)
            {
                lines.Add("");
            }
        }
        return string.Join('\n', lines);
    }

    /// <summary>The recent project <paramref name="raw"/> names: its full path (any case, trailing slash or not), or its folder
    /// name. Nothing outside the recent projects — a link can't point the agent at an arbitrary folder.</summary>
    public static string? MatchProject(string raw, IReadOnlyList<string> recentProjects)
    {
        var wanted = Clean(raw);
        if (wanted.Length == 0) return null;
        if (wanted.StartsWith('~'))
            wanted = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + wanted[1..];
        if (Path.IsPathFullyQualified(wanted))
        {
            var full = Normalize(wanted);
            return full is null ? null : recentProjects.FirstOrDefault(p => string.Equals(Normalize(p), full, StringComparison.OrdinalIgnoreCase));
        }
        // A folder name only: a relative path ("..\x") names nothing.
        if (wanted.IndexOfAny(['/', '\\']) >= 0) return null;
        return recentProjects.FirstOrDefault(p => string.Equals(FolderName(p), wanted, StringComparison.OrdinalIgnoreCase));
    }

    public static string FolderName(string path) => Path.GetFileName(path.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : path;

    private static string? Normalize(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd('\\', '/');
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>The first line of <paramref name="text"/>, cut to <paramref name="limit"/> characters with an ellipsis. Characters
    /// as you see them, as Vision for macOS counts them: an emoji or an accented letter is one, and is never cut in half.</summary>
    public static string Shorten(string text, int limit = 48)
    {
        var line = text.Split('\n', 2)[0].TrimEnd('\r');
        var characters = new System.Globalization.StringInfo(line);
        return characters.LengthInTextElements <= limit ? line : characters.SubstringByTextElements(0, limit - 1).TrimEnd() + "…";
    }

    /// <summary>This request, sent where <paramref name="plan"/> says it runs, as what it runs in: a confirmation shows the
    /// kind of chat and its folder (or none), and the open project can change while it waits for an answer — what was shown is
    /// what starts.</summary>
    public AgentLaunchRequest PinnedTo(AgentLaunchPlan plan) =>
        this with { Mode = plan.Mode, ProjectPath = plan.Mode == AgentLaunchMode.Agent ? null : plan.Folder };
}

/// <summary>Where a launched agent's chat lives, worked out from the request alone (no app state), so it can be tested.</summary>
/// <param name="Folder">The chat's folder: a project, the agent's own folder, or null (a chat without a project).</param>
/// <param name="Mode">The kind of chat: a code chat always has a folder.</param>
/// <param name="Text">What is sent.</param>
public sealed record AgentLaunchPlan(string? Folder, AgentLaunchMode Mode, string Text)
{
    public static AgentLaunchPlan Make(AgentLaunchRequest request, string? currentProject, string agentFolder)
    {
        // No mode named: code when there is a project to work in (the one asked for, else the open one).
        var mode = request.Mode ?? ((request.ProjectPath ?? currentProject) is not null ? AgentLaunchMode.Code : AgentLaunchMode.Chat);
        return mode switch
        {
            AgentLaunchMode.Agent => new AgentLaunchPlan(agentFolder, AgentLaunchMode.Agent, request.Text),
            // Code mode with no project to work in is a chat without one.
            AgentLaunchMode.Code when (request.ProjectPath ?? currentProject) is { } folder => new AgentLaunchPlan(folder, AgentLaunchMode.Code, request.Text),
            AgentLaunchMode.Code => new AgentLaunchPlan(null, AgentLaunchMode.Chat, request.Text),
            _ => new AgentLaunchPlan(request.ProjectPath, AgentLaunchMode.Chat, request.Text),
        };
    }

    /// <summary>Where it runs, for a confirmation: "in an Agent thread (its own folder)", "in web (C:\src\web)", "without a
    /// project".</summary>
    public string Place => Mode == AgentLaunchMode.Agent ? "in an Agent thread (its own folder)"
        : Folder is { } folder ? $"in {AgentLaunchRequest.FolderName(folder)} ({folder})"
        : "without a project";
}

/// <summary>What the tray launcher offers and sends.</summary>
public static class LauncherChoices
{
    /// <summary>The projects to offer: the open one first (a worktree isn't in the recents), then the recent ones.</summary>
    public static IReadOnlyList<string> Projects(string? current, IEnumerable<string> recent)
    {
        var list = recent.Where(p => !string.Equals(p, current, StringComparison.OrdinalIgnoreCase)).ToList();
        if (current is not null) list.Insert(0, current);
        return list;
    }

    /// <summary>What Start sends: the project only where the mode uses one, and code mode with no project is a plain chat.</summary>
    public static AgentLaunchRequest Request(string prompt, string? project, AgentLaunchMode mode, bool goal, IReadOnlyList<string> projects)
    {
        var effective = mode == AgentLaunchMode.Code && project is null ? AgentLaunchMode.Chat : mode;
        return AgentLaunchRequest.Validated(prompt, effective == AgentLaunchMode.Agent ? null : project, effective.RawValue(), goal, projects);
    }
}

/// <summary>What the launcher, the tray and a link say back: short, in the app's voice.</summary>
public static class LaunchReplies
{
    private static string App => AppPaths.FolderName;

    /// <summary>"Started ‘fix tests’ on vision in Vision." / "Started the goal ‘ship’ in Vision."</summary>
    public static string Started(AgentLaunchRequest request, string? projectName)
    {
        var kind = request.AsGoal ? "the goal " : "";
        var place = projectName is null ? "" : $" on {projectName}";
        return $"Started {kind}‘{request.ShortPrompt}’{place} in {App}.";
    }

    /// <summary>How long a task is, beside a confirmation's box that may not show it all at once: "1 line, 12 characters",
    /// "40 lines, 2,310 characters".</summary>
    public static string TaskSize(string prompt)
    {
        var lines = prompt.Length == 0 ? 0 : prompt.Count(c => c == '\n') + 1;
        var characters = new System.Globalization.StringInfo(prompt).LengthInTextElements;
        return $"{lines:N0} {(lines == 1 ? "line" : "lines")}, {characters:N0} {(characters == 1 ? "character" : "characters")}";
    }

    /// <summary>"Nothing is working in Vision right now." / "3 agents are working: ‘Fix tests’ (Execution), ‘Docs’ (waiting for
    /// you), and 1 more." — the rows of the sidebar's Active Agents, in its order.</summary>
    public static string Active(IReadOnlyList<ActiveAgent> agents, int limit = 5)
    {
        if (agents.Count == 0) return $"Nothing is working in {App} right now.";
        var head = agents.Count == 1 ? "1 agent is working" : $"{agents.Count} agents are working";
        var names = agents.Take(limit).Select(agent =>
        {
            var title = $"‘{AgentLaunchRequest.Shorten(agent.Title, 40)}’";
            if (agent.NeedsAttention) return title + " (waiting for you)";
            return agent.Phase is { Length: > 0 } phase ? $"{title} ({phase})" : title;
        }).ToList();
        if (agents.Count > limit) names.Add($"and {agents.Count - limit} more");
        return head + ": " + string.Join(", ", names) + ".";
    }

    /// <summary>The tray icon's tooltip: "Vision", "Vision — 2 agents working", "Vision — 2 agents working · 1 needs you"
    /// (Windows keeps 127 characters).</summary>
    public static string Tooltip(int working, int needYou = 0)
    {
        var parts = new List<string>();
        if (working > 0) parts.Add(working == 1 ? "1 agent working" : $"{working} agents working");
        if (needYou > 0) parts.Add($"{needYou} need{(needYou == 1 ? "s" : "")} you");
        return parts.Count == 0 ? App : $"{App} — {string.Join(" · ", parts)}";
    }

    /// <summary>The title over <see cref="StopQuestion"/>.</summary>
    public const string StopTitle = "Stop all agents?";

    /// <summary>The question Stop All asks first: everything stops at once and work in progress is lost.</summary>
    public static string StopQuestion(int count)
    {
        var what = count switch
        {
            1 => "the agent that is working",
            > 1 => $"all {count} agents",
            _ => "everything that is working",
        };
        return $"Stop {what} in {App}, the task lists included? Work in progress is lost.";
    }

    public static string Stopped(int count) => count switch
    {
        0 => $"Nothing was working in {App}.",
        1 => "Stopped the agent that was working.",
        _ => $"Stopped all {count} agents.",
    };
}
