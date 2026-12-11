using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vision.Core;

// MARK: - The automation list, its file, and its scheduler's math

/// <summary>The automation list plus the bookkeeping a run does. The same store semantics as Vision for macOS's
/// AutomationStore.</summary>
public sealed class AutomationStore
{
    private readonly List<Automation> _items;
    private readonly Lock _lock = new();

    public AutomationStore(IEnumerable<Automation>? automations = null) => _items = automations?.ToList() ?? [];

    public IReadOnlyList<Automation> Automations
    {
        get { lock (_lock) return _items.ToList(); }
    }

    public Automation? Automation(string id)
    {
        lock (_lock) return _items.FirstOrDefault(a => a.Id == id);
    }

    public Automation? Named(string? name) =>
        name is { Length: > 0 }
            ? Automations.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            : null;

    public void Add(Automation automation)
    {
        lock (_lock) _items.Insert(0, automation);
    }

    public void Update(Automation automation)
    {
        lock (_lock)
        {
            var index = _items.FindIndex(a => a.Id == automation.Id);
            if (index >= 0) _items[index] = automation;
        }
    }

    public bool Remove(string id)
    {
        lock (_lock) return _items.RemoveAll(a => a.Id == id) > 0;
    }

    public void Toggle(string id)
    {
        lock (_lock)
        {
            var index = _items.FindIndex(a => a.Id == id);
            if (index >= 0) _items[index] = _items[index] with { Enabled = !_items[index].Enabled };
        }
    }

    /// <summary>Record a finished run: bookkeeping + a history line (capped). A `once` schedule disables itself after its
    /// run — it is done.</summary>
    public void RecordRun(string id, DateTimeOffset? at, string status, double? duration, string? sessionId, string? detail)
    {
        lock (_lock)
        {
            var index = _items.FindIndex(a => a.Id == id);
            if (index < 0) return;
            var automation = _items[index];
            var when = at ?? DateTimeOffset.Now;
            var history = automation.History.ToList();
            history.Add(new AutomationRun(when, status, duration, sessionId, detail));
            if (history.Count > Vision.Core.Automation.MaxHistory) history = history.Skip(history.Count - Vision.Core.Automation.MaxHistory).ToList();
            _items[index] = automation with
            {
                LastRunAt = when,
                LastStatus = status,
                LastDuration = duration,
                RunCount = automation.RunCount + 1,
                SessionId = sessionId ?? automation.SessionId,
                History = history,
                Enabled = automation.Schedule is AutomationSchedule.Once ? false : automation.Enabled,
            };
        }
    }

    /// <summary>Every automation as the file keeps it.</summary>
    public JsonObject ToJson()
    {
        var list = new JsonArray();
        foreach (var automation in Automations) list.Add(automation.ToJson());
        return new JsonObject { ["automations"] = list };
    }
}

/// <summary>Where the automation list lives and how it is read and written, tolerantly.</summary>
public static class AutomationFile
{
    public const string FileName = "automations.json";

    /// <summary>The default file: %APPDATA%\Vision\automations.json.</summary>
    public static string DefaultPath => Path.Combine(AppPaths.Root, FileName);

    /// <summary>Load the store; null (not an error) when the file doesn't exist yet.</summary>
    public static AutomationStore? Load(string? path = null)
    {
        path ??= DefaultPath;
        string text;
        try
        {
            if (!File.Exists(path)) return null;
            text = File.ReadAllText(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        try
        {
            if (JsonNode.Parse(text) is not JsonObject root) return null;
            var list = new List<Automation>();
            if (root["automations"] is JsonArray array)
            {
                foreach (var node in array.OfType<JsonObject>())
                {
                    // One bad record must not cost the whole library.
                    try { list.Add(Automation.FromJson(node)); }
                    catch (Exception error) when (error is InvalidOperationException or FormatException) { }
                }
            }
            return new AutomationStore(list);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    public static void Save(AutomationStore store, string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var text = store.ToJson().ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        var temp = path + ".tmp";
        File.WriteAllText(temp, text);
        File.Move(temp, path, overwrite: true);
    }
}

// MARK: - OpenClaw compatibility

/// <summary>Reads and writes OpenClaw's `jobs.json`, so a library curated here can drive OpenClaw and vice versa. The same
/// mapping as Vision for macOS (OpenClawCompat).</summary>
public static class OpenClawJobs
{
    public const string SessionKey = "agent:main:main";

    /// <summary>Read an OpenClaw `jobs.json` and map every usable job to an automation. Jobs that aren't a scheduled prompt
    /// (system events, unknown payloads) or whose schedule can't be parsed are skipped.</summary>
    public static IReadOnlyList<Automation> ImportJobs(string path)
    {
        string text;
        try
        {
            if (!File.Exists(path)) return [];
            text = File.ReadAllText(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
        JsonObject? root;
        try { root = JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return []; }
        if (root?["jobs"] is not JsonArray jobs) return [];
        var automations = new List<Automation>();
        foreach (var job in jobs.OfType<JsonObject>())
        {
            if (JobToAutomation(job) is { } automation) automations.Add(automation);
        }
        return automations;
    }

    /// <summary>One OpenClaw job as an automation, or null when it isn't a scheduled prompt this build can run.</summary>
    public static Automation? JobToAutomation(JsonObject job)
    {
        var name = AutomationSchedule.Str(job, "name");
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (job["payload"] is not JsonObject payload) return null;
        if (!string.Equals(AutomationSchedule.Str(payload, "kind"), "agentTurn", StringComparison.Ordinal)) return null;
        var message = AutomationSchedule.Str(payload, "message");
        if (string.IsNullOrWhiteSpace(message)) return null;
        if (job["schedule"] is not JsonObject raw || AutomationSchedule.Str(raw, "kind") is not { } kind) return null;
        AutomationSchedule schedule;
        switch (kind)
        {
            case "cron":
                if (AutomationSchedule.Str(raw, "expr") is not { Length: > 0 } expr || !CronParser.IsValid(expr)) return null;
                schedule = new AutomationSchedule.Cron(expr,
                    AutomationSchedule.Str(raw, "tz") is { Length: > 0 } tz ? tz : TimeZoneInfo.Local.Id);
                break;
            case "every":
                if (AutomationSchedule.Long(raw, "everyMs") is not { } ms || ms <= 0) return null;
                var anchor = AutomationSchedule.Long(raw, "anchorMs") is { } anchorMs
                    ? DateTimeOffset.FromUnixTimeMilliseconds(anchorMs)
                    : (DateTimeOffset?)null;
                schedule = new AutomationSchedule.Interval((int)Math.Max(1, ms / 1000), anchor);
                break;
            case "at":
                if (AutomationSchedule.Str(raw, "at") is not { } at) return null;
                if (!DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeLocal, out var when)) return null;
                schedule = new AutomationSchedule.Once(when);
                break;
            default:
                return null;
        }
        return new Automation
        {
            Id = AutomationSchedule.Str(job, "id") is { Length: > 0 } id ? id : Guid.NewGuid().ToString("D").ToUpperInvariant(),
            Name = name,
            Prompt = message,
            Schedule = schedule,
            Enabled = !(job["enabled"] is JsonValue enabled && enabled.TryGetValue<bool>(out var on)) || on,
            CreatedAt = AutomationSchedule.Long(job, "createdAtMs") is { } createdMs
                ? DateTimeOffset.FromUnixTimeMilliseconds(createdMs)
                : DateTimeOffset.Now,
            TimeoutSeconds = (int?)(AutomationSchedule.Long(payload, "timeoutSeconds")
                                    ?? AutomationSchedule.Long(job, "timeoutSeconds")),
        };
    }

    /// <summary>The automations in OpenClaw's `jobs.json` shape.</summary>
    public static string ExportJson(IEnumerable<Automation> automations)
    {
        var jobs = new JsonArray();
        foreach (var automation in automations)
        {
            var schedule = automation.Schedule switch
            {
                AutomationSchedule.Cron cron => new JsonObject { ["kind"] = "cron", ["expr"] = cron.Expr, ["tz"] = cron.TimeZone },
                AutomationSchedule.Interval interval => new JsonObject
                {
                    ["kind"] = "every",
                    ["everyMs"] = (long)interval.Seconds * 1000,
                    ["anchorMs"] = interval.Anchor?.ToUnixTimeMilliseconds(),
                },
                AutomationSchedule.Once once => new JsonObject { ["kind"] = "at", ["at"] = AutomationSchedule.Iso(once.At) },
                _ => new JsonObject(),
            };
            var payload = new JsonObject { ["kind"] = "agentTurn", ["message"] = automation.Prompt };
            if (automation.TimeoutSeconds is { } timeout) payload["timeoutSeconds"] = timeout;
            jobs.Add(new JsonObject
            {
                ["id"] = automation.Id,
                ["agentId"] = "main",
                ["sessionKey"] = SessionKey,
                ["name"] = automation.Name,
                ["enabled"] = automation.Enabled,
                ["createdAtMs"] = automation.CreatedAt.ToUnixTimeMilliseconds(),
                ["schedule"] = schedule,
                ["sessionTarget"] = "isolated",
                ["wakeMode"] = "now",
                ["payload"] = payload,
                ["delivery"] = new JsonObject { ["mode"] = "none" },
                ["state"] = new JsonObject(),
            });
        }
        return new JsonObject { ["version"] = 1, ["jobs"] = jobs }
            .ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>Write them to a file (a backup of OpenClaw's own, or one to copy over).</summary>
    public static void Export(IEnumerable<Automation> automations, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, ExportJson(automations));
    }
}

// MARK: - The scheduler's math

/// <summary>
/// Pure next-run logic the app's timer polls. No timers here — the app layer owns the tick, so the whole engine stays
/// testable. The same reference rule as Vision for macOS: the next occurrence is computed from when it last *ran* (or
/// was created), not from the cron's abstract grid, so a run missed while the PC slept doesn't stampede.
/// </summary>
public sealed class AutomationScheduler
{
    private readonly Lock _lock = new();
    private AutomationStore _store = new();
    private readonly Dictionary<string, DateTimeOffset?> _nextRunCache = new(StringComparer.Ordinal);

    public void ReplaceStore(AutomationStore store)
    {
        lock (_lock)
        {
            _store = store;
            _nextRunCache.Clear();
        }
    }

    public AutomationStore CurrentStore()
    {
        lock (_lock) return _store;
    }

    public void RecordRun(string id, DateTimeOffset? at, string status, double? duration, string? sessionId, string? detail)
    {
        lock (_lock)
        {
            _store.RecordRun(id, at, status, duration, sessionId, detail);
            _nextRunCache.Remove(id);
        }
    }

    /// <summary>The later of the last run and creation, so a run missed while the PC was off doesn't stampede.</summary>
    public static DateTimeOffset Reference(Automation automation) =>
        automation.LastRunAt is { } lastRun && lastRun > automation.CreatedAt ? lastRun : automation.CreatedAt;

    public DateTimeOffset? NextRun(Automation automation, DateTimeOffset after)
    {
        var reference = Reference(automation);
        var from = after > reference ? after : reference;
        return AutomationNext.Next(automation.Schedule, from);
    }

    /// <summary>Enabled automations due at <paramref name="now"/>.</summary>
    public IReadOnlyList<Automation> Due(DateTimeOffset now)
    {
        lock (_lock)
        {
            var due = new List<Automation>();
            foreach (var automation in _store.Automations.Where(a => a.Enabled))
            {
                if (!_nextRunCache.TryGetValue(automation.Id, out var next))
                {
                    next = NextRun(automation, now);
                    _nextRunCache[automation.Id] = next;
                }
                if (next is { } at && at <= now) due.Add(automation);
            }
            return due;
        }
    }

    /// <summary>Forget a cached next run (the store changed under it).</summary>
    public void Invalidate(string id)
    {
        lock (_lock) _nextRunCache.Remove(id);
    }

    /// <summary>Every occurrence of every enabled automation within <paramref name="horizon"/> of <paramref name="now"/>,
    /// sorted — the calendar's data.</summary>
    public IReadOnlyList<(DateTimeOffset At, Automation Automation)> Upcoming(DateTimeOffset now, TimeSpan? horizon = null,
                                                                             int perAutomation = 20, int total = 400)
    {
        var window = horizon ?? TimeSpan.FromDays(35);
        var output = new List<(DateTimeOffset, Automation)>();
        foreach (var automation in _store.Automations.Where(a => a.Enabled))
        {
            var reference = Reference(automation);
            var cursor = now > reference ? now : reference;
            var emitted = 0;
            while (emitted < perAutomation && output.Count < total)
            {
                if (AutomationNext.Next(automation.Schedule, cursor) is not { } next || next > now + window) break;
                output.Add((next, automation));
                cursor = next;
                emitted++;
                if (automation.Schedule is AutomationSchedule.Once) break;
            }
        }
        return output.OrderBy(o => o.Item1).ToList();
    }
}
