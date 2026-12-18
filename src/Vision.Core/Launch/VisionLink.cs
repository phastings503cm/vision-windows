using System.Text;

namespace Vision.Core;

/// <summary>What a <c>vision://</c> link asks for.</summary>
public abstract record VisionLinkCommand
{
    /// <summary>Start an agent with this prompt (after asking: see <see cref="VisionLink"/>).</summary>
    public sealed record StartAgent(AgentLaunchRequest Request) : VisionLinkCommand;

    /// <summary>A link with no prompt: open the launcher with these choices made, and nothing started.</summary>
    public sealed record OpenLauncher(string? ProjectPath, AgentLaunchMode? Mode, bool AsGoal) : VisionLinkCommand;

    /// <summary>Show what is working (the activity menu).</summary>
    public sealed record Status : VisionLinkCommand;

    /// <summary>Bring the window forward with the sidebar's Active Agents list unfolded.</summary>
    public sealed record ShowAgents : VisionLinkCommand;

    /// <summary>Stop everything (after asking).</summary>
    public sealed record StopAll : VisionLinkCommand;

    /// <summary>Bring the window forward.</summary>
    public sealed record Open : VisionLinkCommand;
}

/// <summary><c>vision://</c> links, which Windows hands to <c>Vision.exe --link "&lt;link&gt;"</c> (registered per user under
/// HKCU\Software\Classes\vision, and by the installer):
/// <list type="bullet">
/// <item><c>vision://agent?prompt=…&amp;project=…&amp;mode=chat|code|agent&amp;goal=1</c> starts an agent (<c>new</c> and
/// <c>start</c> work too; <c>text</c> or <c>q</c> instead of <c>prompt</c>). Without a prompt it opens the launcher.</item>
/// <item><c>vision://goal?prompt=…&amp;project=…</c> starts one as /goal (the launcher, set for a goal, without a prompt).</item>
/// <item><c>vision://agents</c> (or <c>vision://active</c>) opens the window with the sidebar's Active Agents list unfolded;
/// <c>vision://status</c> shows what is working in the activity menu; <c>vision://stop-all</c> stops it, after asking.</item>
/// <item><c>vision://</c> or <c>vision://open</c> opens the window.</item>
/// </list>
/// Windows doesn't say which app opened a link, and a web page, another app, or a reply the model wrote can all open one — so a
/// link that would start an agent always asks first, showing the whole prompt and where it would run. A link only ever names a
/// recent project and a prompt: it never names a file to open or a program to run.</summary>
public static class VisionLink
{
    public const string Scheme = "vision";

    /// <summary>The argument Windows puts before the link (the protocol's command is <c>"Vision.exe" --link "%1"</c>).</summary>
    public const string ArgumentFlag = "--link";

    /// <summary>The longest link taken: Windows' own limit on a command line.</summary>
    public const int MaxLength = 32_767;

    /// <summary>The links the Jump List's tasks open: the launcher, for an agent or a goal.</summary>
    public const string NewAgent = "vision://agent";
    public const string RunGoal = "vision://goal";

    /// <summary>The command line Windows runs for a link: everything after <c>--link</c> is the link, and nothing in it is read
    /// as another option.</summary>
    public static string ProtocolCommand(string exe) => $"\"{exe}\" {ArgumentFlag} \"%1\"";

    /// <summary>The link this process was started with, or null. <c>--link</c> first means everything after it is the link
    /// (rejoined, should a quote in it have split it), and the rest of the command line is never read as options; a lone
    /// <c>vision:</c> argument is a link too.</summary>
    public static string? FromArguments(IReadOnlyList<string> args)
    {
        if (args.Count == 0) return null;
        if (string.Equals(args[0], ArgumentFlag, StringComparison.OrdinalIgnoreCase))
            return WithoutControls(string.Join(' ', args.Skip(1)));
        if (args.Count == 1 && args[0].TrimStart().StartsWith(Scheme + ":", StringComparison.OrdinalIgnoreCase))
            return WithoutControls(args[0]);
        return null;
    }

    /// <summary>A link on one line: a raw line break has no place in one (an encoded %0A does), and the running instance is
    /// handed its arguments one per line.</summary>
    private static string WithoutControls(string text) => new string(text.Where(c => !char.IsControl(c)).ToArray()).Trim();

    /// <summary>What <paramref name="link"/> asks for, checked against <paramref name="recentProjects"/>. Throws
    /// <see cref="LaunchInputException"/> for anything that isn't a well-formed request.</summary>
    public static VisionLinkCommand Parse(string link, IReadOnlyList<string> recentProjects)
    {
        var text = link.Trim();
        if (text.Length > MaxLength) throw new LaunchInputException(LaunchInputError.LinkTooLong);
        if (!text.StartsWith(Scheme + ":", StringComparison.OrdinalIgnoreCase)) throw new LaunchInputException(LaunchInputError.NotVisionLink);
        var rest = text[(Scheme.Length + 1)..];
        if (rest.IndexOf('#') is var hash and >= 0) rest = rest[..hash];
        var question = rest.IndexOf('?');
        var path = question >= 0 ? rest[..question] : rest;
        var query = Query(question >= 0 ? rest[(question + 1)..] : "");
        // vision://agent?… has the command as its host; vision:agent?… as its path. Anything after it is ignored.
        var command = Uri.UnescapeDataString(path.TrimStart('/').Split('/', 2)[0]).Trim().ToLowerInvariant();

        string? Value(params string[] names) => names.Select(n => query.GetValueOrDefault(n)).FirstOrDefault(v => v is not null);
        var prompt = Value("prompt", "text", "q");
        var goal = Value("goal")?.Trim().ToLowerInvariant() is "1" or "true" or "yes";

        switch (command)
        {
            case "" or "open":
                return new VisionLinkCommand.Open();
            case "agents" or "active":
                return new VisionLinkCommand.ShowAgents();
            case "status":
                return new VisionLinkCommand.Status();
            case "stop-all" or "stopall" or "stop_all":
                return new VisionLinkCommand.StopAll();
            case "agent" or "new" or "start" or "goal":
                goal |= command == "goal";
                if (string.IsNullOrWhiteSpace(AgentLaunchRequest.Clean(prompt ?? "")))
                {
                    return new VisionLinkCommand.OpenLauncher(AgentLaunchRequest.ProjectNamed(Value("project"), recentProjects),
                        AgentLaunchRequest.ModeNamed(Value("mode")), goal);
                }
                return new VisionLinkCommand.StartAgent(AgentLaunchRequest.Validated(prompt, Value("project"), Value("mode"), goal, recentProjects));
            default:
                throw new LaunchInputException(LaunchInputError.UnknownCommand, command);
        }
    }

    /// <summary>A link for <paramref name="command"/> with these values (empty ones left out), percent-encoded.</summary>
    public static string Build(string command, params (string Name, string? Value)[] values)
    {
        var link = new StringBuilder($"{Scheme}://{command}");
        var first = true;
        foreach (var (name, value) in values)
        {
            if (string.IsNullOrEmpty(value)) continue;
            link.Append(first ? '?' : '&').Append(Uri.EscapeDataString(name)).Append('=').Append(Uri.EscapeDataString(value));
            first = false;
        }
        return link.ToString();
    }

    /// <summary>The query's values by lower-cased name; the first value of each name wins. Only percent-escapes are decoded
    /// ("+" stays a plus, as in a Shortcut's links on the Mac).</summary>
    private static Dictionary<string, string> Query(string query)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=');
            var name = Uri.UnescapeDataString(equals >= 0 ? pair[..equals] : pair).Trim().ToLowerInvariant();
            var value = equals >= 0 ? Uri.UnescapeDataString(pair[(equals + 1)..]) : "";
            values.TryAdd(name, value);
        }
        return values;
    }
}
