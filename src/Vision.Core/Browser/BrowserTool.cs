using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vision.Core;

// MARK: - Where browser calls go
//
// The browser_* tools are the same whichever browser carries them out: today the user's own Ludworks Browser (over its
// local agent API, LudworksBrowser.cs). Results have the MCP shape it speaks: text and image parts, and whether the call
// failed.

/// <summary>A part of a result: text, or an image (its bytes and MIME type).</summary>
public sealed record BrowserPart(string Text, byte[]? Image = null, string MimeType = "")
{
    public bool IsImage => Image is not null;
    /// <summary>The address of the page the picture is of.</summary>
    public string? Page { get; init; }

    public static BrowserPart Picture(byte[] image, string mimeType) => new("", image, mimeType);
}

public sealed record BrowserResult(IReadOnlyList<BrowserPart> Content, bool IsError)
{
    /// <summary>A result of lines: the text is one part; null lines and leading empty ones are dropped.</summary>
    public static BrowserResult Ok(params string?[] lines)
    {
        var kept = lines.OfType<string>().SkipWhile(line => line.Length == 0).ToList();
        return new BrowserResult(kept.Count == 0 ? [] : [new BrowserPart(string.Join("\n", kept))], false);
    }

    public static BrowserResult Ok(string text) => Ok(new string?[] { text });

    public static BrowserResult Fail(string message) => new([new BrowserPart(message)], true);

    /// <summary>All the text, in order.</summary>
    public string Text => string.Join("\n", Content.Where(p => !p.IsImage).Select(p => p.Text));
}

/// <summary>A browser that can't do what was asked, or can't be reached; the message says what to do.</summary>
public sealed class BrowserFailure(string message) : Exception(message);

/// <summary>One call: the tool, its arguments (already coerced to the schema), and the chat making it.</summary>
public sealed record BrowserCall(string Tool, BrowserArgs Args, BrowserChat Chat);

public interface IBrowserBackend
{
    /// <summary>"Ludworks Browser": for messages.</summary>
    string Name { get; }
    /// <summary>The tools it carries out (browser_batch is split into its steps by <see cref="BrowserTool"/>).</summary>
    IReadOnlySet<string> Tools { get; }
    /// <summary>How much longer than a tool's own time limit a call may take: the browser may be starting, or asking the user
    /// whether Vision may use it.</summary>
    int ExtraSeconds => 0;
    /// <summary>Carries the call out. Failures come back as a failed result; only cancellation throws.</summary>
    Task<BrowserResult> CallAsync(BrowserCall call, CancellationToken cancellationToken);
    /// <summary>The address of the page a call would act on (the tab given, or the chat's current one); null when unknown.
    /// Throws <see cref="BrowserFailure"/> when the browser can't be asked.</summary>
    Task<string?> PageUrlAsync(BrowserChat chat, long? tab, CancellationToken cancellationToken);
}

/// <summary>One chat's use of the browser: its current tab, the tabs it opened, what it has read of each tab's console, and
/// the sites the user let it act on. Made once per chat, so it outlives the engine being rebuilt between turns; its
/// subagents share it. Thread-safe.</summary>
public sealed class BrowserChat(string id, string title = "")
{
    private readonly Lock _lock = new();
    private string _title = title;
    private long? _current;
    private readonly SortedSet<long> _opened = [];
    private readonly Dictionary<long, long> _seenConsole = new();

    public string Id { get; } = id;
    public BrowserGrants Grants { get; } = new();

    /// <summary>The chat's title (Ludworks Browser labels the chat's window with it).</summary>
    public string Title
    {
        get { lock (_lock) return _title; }
        set { lock (_lock) _title = value; }
    }

    /// <summary>The tab calls without a tab argument go to.</summary>
    public long? Current
    {
        get { lock (_lock) return _current; }
        set { lock (_lock) _current = value; }
    }

    /// <summary>Tabs this chat opened (browser_tabs action=close_all closes them), in order.</summary>
    public IReadOnlyList<long> Opened
    {
        get { lock (_lock) return [.. _opened]; }
    }

    public void AddOpened(long tab)
    {
        lock (_lock) _opened.Add(tab);
    }

    public void RemoveOpened(long tab)
    {
        lock (_lock) _opened.Remove(tab);
    }

    /// <summary>The number of the last console message of a tab this chat has been shown; sets the new one.</summary>
    public long SeenConsole(long tab, long now)
    {
        lock (_lock)
        {
            var seen = _seenConsole.GetValueOrDefault(tab);
            _seenConsole[tab] = now;
            return seen;
        }
    }
}

/// <summary>Sites the user let one chat act on in the browser (click, type, send forms). Thread-safe.</summary>
public sealed class BrowserGrants
{
    private readonly Lock _lock = new();
    private readonly HashSet<string> _sites = new(StringComparer.OrdinalIgnoreCase);

    public bool Has(string site)
    {
        lock (_lock) return _sites.Contains(site);
    }

    public void Grant(string site)
    {
        lock (_lock) _sites.Add(site);
    }
}

// MARK: - The browser_* tools as the engine runs them
//
// One executor per tool name, all sending their calls to the user's browser. Each call is checked here: a vault value is
// never typed into a web page, and acting on a page asks first where the permission preset says so (BrowserAccess).
// browser_batch is split into its steps here, so every step is checked the same way.

public sealed class BrowserTool(BrowserToolDef def, IBrowserBackend backend, BrowserChat chat) : IToolExecutor
{
    public const string VaultRefusal =
        "Error: vault values are never typed into web pages. Signing in is the user's: ask them to sign in in the browser, then carry on.";

    public BrowserToolDef Def { get; } = def;
    public IBrowserBackend Backend { get; } = backend;
    public BrowserChat Chat { get; } = chat;

    public string Name => Def.Name;
    public ToolSpec Spec => Def.Spec;

    /// <summary>How long the engine lets one call run: the tool's own limit, and the time the browser may need to start or
    /// to ask the user whether Vision may use it.</summary>
    public TimeSpan Timeout => TimeSpan.FromSeconds(Def.TimeoutSeconds + Math.Max(0, Backend.ExtraSeconds));

    /// <summary>The time limit for a call to <paramref name="executor"/>: a browser call gets its own when that is longer
    /// than <paramref name="standard"/>; everything else keeps the standard one.</summary>
    public static TimeSpan TimeoutFor(IToolExecutor executor, TimeSpan standard) =>
        executor is BrowserTool browser && browser.Timeout > standard ? browser.Timeout : standard;

    /// <summary>The tools a backend carries out, plus browser_batch, for one chat (in catalog order).</summary>
    public static IReadOnlyList<IToolExecutor> All(IBrowserBackend backend, BrowserChat chat)
    {
        var offered = backend.Tools;
        return BrowserCatalog.All
            .Where(d => offered.Contains(d.Name) || d.Name == BrowserCatalog.Batch)
            .Select(d => (IToolExecutor)new BrowserTool(d, backend, chat))
            .ToList();
    }

    /// <summary>A call's outcome: its result, or (when the user said no) the denial to return instead.</summary>
    private readonly record struct Outcome(BrowserResult? Result, string? Denied);

    public async Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        // The engine leaves {{vault:NAME}} as written for the browser tools.
        if (VaultPlaceholders.Names(arguments).Count > 0) return new ToolResult(VaultRefusal);
        if (ObjectOf(arguments) is not { } raw) return new ToolResult($"Error: {Name}: the arguments are not a JSON object.");
        if (Name == BrowserCatalog.Batch) return await BatchAsync(raw, context, cancellationToken).ConfigureAwait(false);
        var outcome = await RunOneAsync(Name, raw, context, cancellationToken).ConfigureAwait(false);
        return outcome.Denied is { } denied ? new ToolResult(denied) : ToToolResult(outcome.Result!);
    }

    /// <summary>The arguments as an object ({} for nothing); null when they are something else.</summary>
    internal static JsonObject? ObjectOf(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return new JsonObject();
        return BrowserCatalog.ParseJson(trimmed) as JsonObject;
    }

    /// <summary>One call: its result, or (when the user said no) the denial to return instead.</summary>
    private async Task<Outcome> RunOneAsync(string tool, JsonObject raw, ToolContext context, CancellationToken cancellationToken)
    {
        BrowserArgs args;
        try
        {
            args = BrowserCatalog.Coerce(tool, raw);
        }
        catch (Exception error) when (error is BrowserArgError or ArgumentException)
        {
            // (ArgumentException: an object that names a key twice.)
            return new Outcome(BrowserResult.Fail($"{tool}: {error.Message}"), null);
        }
        try
        {
            if (await GateAsync(tool, args, context, cancellationToken).ConfigureAwait(false) is { } denied) return new Outcome(null, denied);
            var result = await Backend.CallAsync(new BrowserCall(tool, args, Chat), cancellationToken).ConfigureAwait(false);
            if (tool == BrowserCatalog.Screenshot && !result.IsError && result.Content.Any(p => p.IsImage))
            {
                // A click or a redirect may have led away from the page the agent opened.
                string? page = null;
                try
                {
                    page = await Backend.PageUrlAsync(Chat, args.Int("tab"), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    // (Only what the picture is of: the picture itself is taken.)
                }
                if (page is not null) result = result with { Content = result.Content.Select(p => p.IsImage ? p with { Page = page } : p).ToList() };
            }
            return new Outcome(result, null);
        }
        catch (BrowserFailure failure)
        {
            return new Outcome(BrowserResult.Fail(failure.Message), null);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return new Outcome(BrowserResult.Fail(error.Message), null);
        }
    }

    /// <summary>Null when the call may go ahead; otherwise the denial to return.</summary>
    private async Task<string?> GateAsync(string tool, BrowserArgs args, ToolContext context, CancellationToken cancellationToken)
    {
        var access = BrowserAccess.Of(tool);
        if (access != BrowserAccessKind.Act) return null;
        var preset = context.Policy.Preset;
        // Full access: no need to look at the page first.
        if (BrowserAccess.Decision(access, null, preset).Verdict == PermissionVerdict.Proceed) return null;
        var url = await Backend.PageUrlAsync(Chat, args.Int("tab"), cancellationToken).ConfigureAwait(false);
        if (BrowserAccess.Decision(access, url, preset).Verdict == PermissionVerdict.Proceed) return null;
        var site = BrowserUrls.Site(url);
        var remember = preset != PermissionPreset.Plan && site.Length > 0;
        if (remember && Chat.Grants.Has(site)) return null;
        bool approved;
        try
        {
            approved = await context.RequestPermission($"browser-{Guid.NewGuid():N}", tool,
                BrowserAccess.Question(tool, site, preset)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            approved = false;
        }
        if (!approved || cancellationToken.IsCancellationRequested)
        {
            return $"Permission denied: the user did not let you {BrowserAccess.Verb(tool)} on {(site.Length == 0 ? "this page" : site)}. " +
                   "Do not retry the same action; tell the user what you wanted to do and why, and stop.";
        }
        if (remember) Chat.Grants.Grant(site);
        return null;
    }

    private async Task<ToolResult> BatchAsync(JsonObject raw, ToolContext context, CancellationToken cancellationToken)
    {
        BrowserArgs args;
        try
        {
            args = BrowserCatalog.Coerce(BrowserCatalog.Batch, raw);
        }
        catch (Exception error) when (error is BrowserArgError or ArgumentException)
        {
            return new ToolResult($"Error: {BrowserCatalog.Batch}: {error.Message}");
        }
        var steps = (args["actions"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        var keepGoing = args.Flag("continue_on_error");
        var offered = Backend.Tools;
        var output = new List<BrowserPart>();
        var failed = false;
        for (var index = 0; index < steps.Count; index++)
        {
            var number = index + 1;
            var rest = steps.Count - number;
            if (cancellationToken.IsCancellationRequested)
            {
                output.Add(new BrowserPart($"[{number}] cancelled"));
                failed = true;
                break;
            }
            var step = steps[index];
            var asked = step["tool"] is { } named && named.GetValueKind() == JsonValueKind.String ? named.GetValue<string>() : "";
            if (BrowserCatalog.Canonical(asked) is not { } tool || tool == BrowserCatalog.Batch || !offered.Contains(tool))
            {
                output.Add(new BrowserPart($"[{number}] {asked}: not a tool that can run in a batch."));
                failed = true;
                if (!keepGoing) break;
                continue;
            }
            var stepArgs = step["args"] switch
            {
                JsonObject fields => (JsonObject)fields.DeepClone(),
                JsonValue text when text.GetValueKind() == JsonValueKind.String => ObjectOf(text.GetValue<string>()) ?? new JsonObject(),
                _ => new JsonObject(),
            };
            var outcome = await RunOneAsync(tool, stepArgs, context, cancellationToken).ConfigureAwait(false);
            if (outcome.Denied is { } message)
            {
                // The user said no: nothing after it runs either.
                output.Add(new BrowserPart($"[{number}] {tool} — ERROR\n{message}"));
                if (rest > 0) output.Add(new BrowserPart($"Stopped: {rest} later step(s) not run."));
                return ToToolResult(new BrowserResult(output, true));
            }
            var result = outcome.Result!;
            foreach (var part in result.Content)
                output.Add(part.IsImage ? part : new BrowserPart($"[{number}] {tool}{(result.IsError ? " — ERROR" : "")}\n{part.Text}"));
            if (result.IsError)
            {
                failed = true;
                if (!keepGoing)
                {
                    if (rest > 0) output.Add(new BrowserPart($"Stopped: {rest} later step(s) not run."));
                    return ToToolResult(new BrowserResult(output, true));
                }
            }
        }
        return ToToolResult(new BrowserResult(output, failed));
    }

    /// <summary>A browser result as the engine takes it: the text (failures start with "Error") and the images.</summary>
    public static ToolResult ToToolResult(BrowserResult result)
    {
        var text = result.Text;
        var images = new List<MessageAttachment>();
        foreach (var part in result.Content)
        {
            if (part.Image is not { } data) continue;
            var suffix = part.MimeType switch
            {
                "image/jpeg" => ".jpg",
                "image/gif" => ".gif",
                "image/webp" => ".webp",
                _ => ".png",
            };
            images.Add(new MessageAttachment(AttachmentKind.Image, $"browser-{images.Count + 1}{suffix}", data) { Page = part.Page });
        }
        var output = result.IsError
            ? text.StartsWith("Error", StringComparison.Ordinal) ? text : "Error: " + text
            : text.Length == 0 ? "Done." : text;
        return new ToolResult(output) { Images = images };
    }
}
