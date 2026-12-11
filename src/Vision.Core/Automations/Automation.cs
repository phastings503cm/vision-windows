using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Vision.Core;

// MARK: - Automations (scheduled prompts)
//
// A third mode next to Chats and Code: named, scheduled prompts that run unattended in their own chat — "run the ticket
// sync every weekday at 8:30", "check the build on Monday". The schedule engine is plain C# so the next-run math is
// testable; the app layer owns the timer and the runner.
//
// OpenClaw compatibility: OpenClaw keeps scheduled tasks as `jobs.json` with cron/interval/one-off schedules. This file
// reads and writes that format, so an automation library built here round-trips through OpenClaw and vice versa. The
// same model, the same words and the same file shapes as Vision for macOS (Automations.swift).

/// <summary>When an automation fires. Cron uses vixie-cron day semantics; interval is a fixed period; once is a single
/// moment (auto-disabling after it runs).</summary>
public abstract record AutomationSchedule
{
    public sealed record Cron(string Expr, string TimeZone) : AutomationSchedule;
    public sealed record Interval(int Seconds, DateTimeOffset? Anchor) : AutomationSchedule;
    public sealed record Once(DateTimeOffset At) : AutomationSchedule;

    /// <summary>The schedule in the words the list and the calendar show.</summary>
    public string Label => this switch
    {
        Cron cron => CronParser.Describe(cron.Expr) is var described && described == cron.Expr
            ? cron.Expr
            : $"{described} ({cron.TimeZone})",
        Interval interval => interval.Seconds % 3600 == 0
            ? $"Every {interval.Seconds / 3600}h"
            : interval.Seconds % 60 == 0 ? $"Every {interval.Seconds / 60} min" : $"Every {interval.Seconds}s",
        Once once => "Once — " + once.At.LocalDateTime.ToString("d MMM yyyy HH:mm", CultureInfo.InvariantCulture),
        _ => "",
    };

    /// <summary>The zone a cron schedule names (null for the others).</summary>
    public string? TimeZoneName => this is Cron cron ? cron.TimeZone : null;

    /// <summary>The schedule in the shape the file keeps (`kind` plus its fields), the same as Vision for macOS and
    /// OpenClaw.</summary>
    public JsonObject ToJson() => this switch
    {
        Cron cron => new JsonObject { ["kind"] = "cron", ["expr"] = cron.Expr, ["tz"] = cron.TimeZone },
        Interval interval => IntervalJson(interval),
        Once once => new JsonObject { ["kind"] = "at", ["at"] = Iso(once.At) },
        _ => new JsonObject { ["kind"] = "cron", ["expr"] = "* * * * *", ["tz"] = TimeZoneInfo.Local.Id },
    };

    private static JsonObject IntervalJson(Interval interval)
    {
        var json = new JsonObject { ["kind"] = "every", ["everyMs"] = (long)interval.Seconds * 1000 };
        if (interval.Anchor is { } anchor) json["anchorMs"] = anchor.ToUnixTimeMilliseconds();
        return json;
    }

    /// <summary>A schedule from the file's shape, tolerantly: a kind this build doesn't know becomes every minute, so one
    /// odd record never costs the whole library.</summary>
    public static AutomationSchedule FromJson(JsonObject? json)
    {
        var kind = (json?["kind"]?.GetValue<string>() ?? "").Trim().ToLowerInvariant();
        switch (kind)
        {
            case "cron":
                return new Cron(Str(json, "expr") is { Length: > 0 } expr ? expr : "* * * * *",
                                Str(json, "tz") is { Length: > 0 } tz ? tz : TimeZoneInfo.Local.Id);
            case "every" or "interval":
                var ms = Long(json, "everyMs") ?? (Long(json, "seconds") is { } secs ? secs * 1000 : null);
                var total = (int)Math.Max(1, (ms ?? 300_000) / 1000);
                var anchorMs = Long(json, "anchorMs") ?? Long(json, "anchor");
                return new Interval(total, anchorMs is { } a ? DateTimeOffset.FromUnixTimeMilliseconds(a) : null);
            case "at" or "once":
                var at = Str(json, "at");
                if (at is { Length: > 0 })
                {
                    if (DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture,
                            DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeLocal, out var parsed))
                        return new Once(parsed);
                    if (double.TryParse(at, NumberStyles.Float, CultureInfo.InvariantCulture, out var epoch))
                        return new Once(DateTimeOffset.FromUnixTimeSeconds((long)epoch));
                }
                if (Long(json, "at") is { } atMs)
                    return new Once(DateTimeOffset.FromUnixTimeMilliseconds(atMs > 1_000_000_000_000 ? atMs : atMs * 1000));
                return new Once(DateTimeOffset.Now);
            default:
                return new Cron("* * * * *", TimeZoneInfo.Local.Id);
        }
    }

    internal static string? Str(JsonObject? json, string key) => json?[key] is JsonValue value && value.TryGetValue<string>(out var s) ? s : null;

    internal static long? Long(JsonObject? json, string key) => json?[key] is JsonValue value
        ? value.TryGetValue<long>(out var l) ? l : value.TryGetValue<double>(out var d) ? (long)d : null
        : null;

    internal static string Iso(DateTimeOffset at) => at.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}

/// <summary>One entry in an automation's run log.</summary>
public sealed record AutomationRun(DateTimeOffset At, string Status, double? Duration, string? SessionId, string? Detail);

/// <summary>A scheduled prompt the harness runs in its own chat.</summary>
public sealed record Automation
{
    public string Id { get; init; } = Guid.NewGuid().ToString("D").ToUpperInvariant();
    public string Name { get; init; } = "Untitled";
    /// <summary>The prompt text the automation sends (an unattended goal).</summary>
    public string Prompt { get; init; } = "";
    public AutomationSchedule Schedule { get; init; } = new AutomationSchedule.Cron("* * * * *", TimeZoneInfo.Local.Id);
    public bool Enabled { get; init; } = true;
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;
    /// <summary>The project folder it runs in (null = the harness's current project).</summary>
    public string? ProjectPath { get; init; }
    /// <summary>Optional cap on one run, in seconds (null = the harness default).</summary>
    public int? TimeoutSeconds { get; init; }
    public DateTimeOffset? LastRunAt { get; init; }
    public string? LastStatus { get; init; }
    public double? LastDuration { get; init; }
    public int RunCount { get; init; }
    /// <summary>The chat the last run used (so "open its chat" works).</summary>
    public string? SessionId { get; init; }
    public IReadOnlyList<AutomationRun> History { get; init; } = [];

    public const int MaxHistory = 50;

    public JsonObject ToJson()
    {
        var json = new JsonObject
        {
            ["id"] = Id,
            ["name"] = Name,
            ["prompt"] = Prompt,
            ["enabled"] = Enabled,
            ["createdAt"] = AutomationSchedule.Iso(CreatedAt),
            ["runCount"] = RunCount,
        };
        json["schedule"] = Schedule.ToJson();
        if (ProjectPath is { Length: > 0 } project) json["projectPath"] = project;
        if (TimeoutSeconds is { } timeout) json["timeoutSeconds"] = timeout;
        if (LastRunAt is { } lastRun) json["lastRunAt"] = AutomationSchedule.Iso(lastRun);
        if (LastStatus is { } status) json["lastStatus"] = status;
        if (LastDuration is { } duration) json["lastDuration"] = Math.Round(duration, 3);
        if (SessionId is { } session) json["sessionID"] = session;
        if (History.Count > 0)
        {
            var runs = new JsonArray();
            foreach (var run in History)
            {
                var row = new JsonObject { ["at"] = AutomationSchedule.Iso(run.At), ["status"] = run.Status };
                if (run.Duration is { } seconds) row["duration"] = Math.Round(seconds, 3);
                if (run.SessionId is { } sid) row["sessionID"] = sid;
                if (run.Detail is { } detail) row["detail"] = detail;
                runs.Add(row);
            }
            json["history"] = runs;
        }
        return json;
    }

    /// <summary>A record from the file, tolerantly: missing fields take their defaults rather than failing the whole
    /// library.</summary>
    public static Automation FromJson(JsonObject json)
    {
        var history = new List<AutomationRun>();
        if (json["history"] is JsonArray runs)
        {
            foreach (var node in runs.OfType<JsonObject>())
            {
                history.Add(new AutomationRun(Time(json, "at") ?? DateTimeOffset.Now,
                    AutomationSchedule.Str(node, "status") ?? "unknown",
                    node["duration"] is JsonValue d && d.TryGetValue<double>(out var secs) ? secs : null,
                    AutomationSchedule.Str(node, "sessionID"),
                    AutomationSchedule.Str(node, "detail")));
            }
        }
        return new Automation
        {
            Id = AutomationSchedule.Str(json, "id") is { Length: > 0 } id ? id : Guid.NewGuid().ToString("D").ToUpperInvariant(),
            Name = AutomationSchedule.Str(json, "name") is { Length: > 0 } name ? name : "Untitled",
            Prompt = AutomationSchedule.Str(json, "prompt") ?? "",
            Schedule = AutomationSchedule.FromJson(json["schedule"] as JsonObject),
            Enabled = json["enabled"] is not JsonValue on || !on.TryGetValue<bool>(out var enabled) || enabled,
            CreatedAt = Time(json, "createdAt") ?? DateTimeOffset.Now,
            ProjectPath = AutomationSchedule.Str(json, "projectPath"),
            TimeoutSeconds = (int?)AutomationSchedule.Long(json, "timeoutSeconds"),
            LastRunAt = Time(json, "lastRunAt"),
            LastStatus = AutomationSchedule.Str(json, "lastStatus"),
            LastDuration = json["lastDuration"] is JsonValue duration && duration.TryGetValue<double>(out var seconds) ? seconds : null,
            RunCount = (int)(AutomationSchedule.Long(json, "runCount") ?? 0),
            SessionId = AutomationSchedule.Str(json, "sessionID"),
            History = history.Count > MaxHistory ? history.Skip(history.Count - MaxHistory).ToList() : history,
        };
    }

    private static DateTimeOffset? Time(JsonObject json, string key) =>
        AutomationSchedule.Str(json, key) is { Length: > 0 } text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeLocal, out var parsed)
            ? parsed
            : null;
}

// MARK: - Cron

/// <summary>
/// A small, strict-enough 5-field cron parser: `minute hour day-of-month month day-of-week` with `*`, `*/n`, lists
/// `a,b`, and ranges `a-b` (each with an optional `/step`). Day matching follows vixie-cron: when both day-of-month and
/// day-of-week are restricted, a day matches when EITHER matches. The same parser and the same friendly descriptions as
/// Vision for macOS.
/// </summary>
public static class CronParser
{
    /// <summary>Whether the expression parses and names at least one minute.</summary>
    public static bool IsValid(string expr) => ParseFields(expr) is not null;

    /// <summary>The next time strictly after <paramref name="date"/> matching <paramref name="expr"/>, in
    /// <paramref name="timeZone"/>. Null for an invalid expression or when nothing matches within ~4 years (a
    /// `Feb 30`-style expression).</summary>
    public static DateTimeOffset? Next(DateTimeOffset date, string expr, string timeZone)
    {
        if (ParseFields(expr) is not { } f) return null;
        var zone = ResolveZone(timeZone);
        // Start at the next whole minute after `date`, in the schedule's zone.
        var local = TimeZoneInfo.ConvertTime(date, zone);
        var cursor = new DateTime(local.Year, local.Month, local.Day, local.Hour, local.Minute, 0, DateTimeKind.Unspecified)
            .AddMinutes(1);
        var deadline = cursor.AddDays(366 * 4);
        while (cursor < deadline)
        {
            if (!f.Months.Contains(cursor.Month))
            {
                // Month out of the set: jump to the 1st of the next month, 00:00.
                cursor = new DateTime(cursor.Year, cursor.Month, 1, 0, 0, 0).AddMonths(1);
                continue;
            }
            // Cron's dow: 0 = Sunday; .NET's DayOfWeek: Sunday = 0 too.
            var dow = (int)cursor.DayOfWeek;
            // vixie-cron: both restricted → OR; one restricted → that one.
            var domRestricted = f.RawDom != "*";
            var dowRestricted = f.RawDow != "*";
            var dayOk = domRestricted && dowRestricted
                ? f.DaysOfMonth.Contains(cursor.Day) || f.DaysOfWeek.Contains(dow)
                : domRestricted ? f.DaysOfMonth.Contains(cursor.Day)
                : dowRestricted ? f.DaysOfWeek.Contains(dow)
                : true;
            if (!dayOk)
            {
                cursor = cursor.Date.AddDays(1);
                continue;
            }
            if (!f.Hours.Contains(cursor.Hour))
            {
                var later = f.Hours.Where(h => h > cursor.Hour).DefaultIfEmpty(-1).Min();
                cursor = later >= 0
                    ? new DateTime(cursor.Year, cursor.Month, cursor.Day, later, 0, 0)
                    : cursor.Date.AddDays(1);
                continue;
            }
            if (!f.Minutes.Contains(cursor.Minute))
            {
                var later = f.Minutes.Where(m => m > cursor.Minute).DefaultIfEmpty(-1).Min();
                cursor = later >= 0
                    ? new DateTime(cursor.Year, cursor.Month, cursor.Day, cursor.Hour, later, 0)
                    : new DateTime(cursor.Year, cursor.Month, cursor.Day, cursor.Hour, 0, 0).AddHours(1);
                continue;
            }
            // An ambiguous or skipped local time (a DST change) is resolved the way the clock read it.
            var unspecific = DateTime.SpecifyKind(cursor, DateTimeKind.Unspecified);
            var offset = zone.GetUtcOffset(unspecific);
            return new DateTimeOffset(unspecific, offset);
        }
        return null;
    }

    /// <summary>"Every day at 08:30"-style description. Falls back to the expression itself when it doesn't fit a
    /// friendly pattern.</summary>
    public static string Describe(string expr)
    {
        if (ParseFields(expr) is not { } f) return expr;
        var everyMinute = f.RawMinute.Contains("*/") || f.RawMinute == "*";
        var everyHour = f.RawHour.Contains("*/") || f.RawHour == "*";
        var everyDay = f.RawDom == "*" && f.RawDow == "*";
        var everyMonth = f.RawMonth == "*";

        if (everyMinute && everyHour && everyDay && everyMonth) return "Every minute";
        if (!everyMinute && everyHour)
            return "Hourly at minute " + string.Join(", ", Enumerable.Range(0, 60).Where(f.Minutes.Contains));
        string dayName;
        if (everyDay)
            dayName = everyMonth ? "every day" : "on month " + string.Join(",", Enumerable.Range(1, 12).Where(f.Months.Contains));
        else if (f.RawDow != "*")
        {
            var names = new[] { "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" };
            dayName = "on " + string.Join(", ", Enumerable.Range(0, 7).Where(f.DaysOfWeek.Contains).Select(d => names[d]));
        }
        else
            dayName = "on day " + string.Join(",", Enumerable.Range(1, 31).Where(f.DaysOfMonth.Contains));
        if (everyHour) return dayName + " hourly";
        var clock = string.Join(", ", Enumerable.Range(0, 24).Where(f.Hours.Contains)
            .SelectMany(h => Enumerable.Range(0, 60).Where(f.Minutes.Contains).Select(m => $"{h:00}:{m:00}")));
        return dayName + " at " + clock;
    }

    private static TimeZoneInfo ResolveZone(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return TimeZoneInfo.Local;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            if (id.Equals("UTC", StringComparison.OrdinalIgnoreCase)) return TimeZoneInfo.Utc;
            // A Mac's zone id ("America/Los_Angeles") on Windows, or any unknown name: the local zone is the friendliest answer.
            return TimeZoneInfo.Local;
        }
    }

    internal sealed record Fields(ISet<int> Minutes, ISet<int> Hours, ISet<int> DaysOfMonth, ISet<int> Months,
                                  ISet<int> DaysOfWeek, string RawMinute, string RawHour, string RawDom, string RawMonth, string RawDow);

    internal static Fields? ParseFields(string expr)
    {
        var parts = expr.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 5) return null;
        var minutes = Set(parts[0], 0, 59);
        var hours = Set(parts[1], 0, 23);
        var dom = Set(parts[2], 1, 31);
        var months = Set(parts[3], 1, 12);
        var dow = Set(parts[4], 0, 6);
        if (minutes is null || hours is null || dom is null || months is null || dow is null) return null;
        return new Fields(minutes, hours, dom, months, dow, parts[0], parts[1], parts[2], parts[3], parts[4]);
    }

    /// <summary>One cron field → the set of values it names. `*`, `*/n`, `a`, `a-b`, `a-b/n`, `a,b-c,*/2` all parse;
    /// anything else fails the field. Null when nothing parses or the set is empty.</summary>
    internal static ISet<int>? Set(string field, int low, int high)
    {
        var output = new SortedSet<int>();
        foreach (var piece in field.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var p = piece.Trim();
            if (p == "*")
            {
                for (var v = low; v <= high; v++) output.Add(v);
                continue;
            }
            if (p.StartsWith("*/", StringComparison.Ordinal))
            {
                if (!int.TryParse(p[2..], out var step) || step <= 0) return null;
                for (var v = low; v <= high; v += step) output.Add(v);
                continue;
            }
            if (p.Contains('-'))
            {
                var bounds = p.Split('-');
                if (bounds.Length != 2 || !int.TryParse(bounds[0], out var lo)) return null;
                var hiText = bounds[1];
                var step = 1;
                var slash = hiText.IndexOf('/');
                if (slash >= 0)
                {
                    if (!int.TryParse(hiText[(slash + 1)..], out step) || step <= 0) return null;
                    hiText = hiText[..slash];
                }
                if (!int.TryParse(hiText, out var hi) || lo > hi) return null;
                for (var v = lo; v <= Math.Min(hi, high); v += step) output.Add(v);
                continue;
            }
            if (p.Contains('/'))
            {
                var halves = p.Split('/');
                if (halves.Length != 2 || !int.TryParse(halves[0], out var start)
                    || !int.TryParse(halves[1], out var step) || step <= 0) return null;
                for (var v = start; v <= high; v += step) output.Add(v);
                continue;
            }
            if (!int.TryParse(p, out var value) || value < low || value > high) return null;
            output.Add(value);
        }
        return output.Count == 0 ? null : output;
    }
}

// MARK: - Next-run resolution

public static class AutomationNext
{
    /// <summary>The next fire time strictly after <paramref name="date"/>, or null (invalid/never again).</summary>
    public static DateTimeOffset? Next(AutomationSchedule schedule, DateTimeOffset after) => schedule switch
    {
        AutomationSchedule.Cron cron => CronParser.Next(after, cron.Expr, cron.TimeZone),
        AutomationSchedule.Interval interval => NextInterval(interval, after),
        AutomationSchedule.Once once => once.At > after ? once.At : null,
        _ => null,
    };

    private static DateTimeOffset NextInterval(AutomationSchedule.Interval interval, DateTimeOffset after)
    {
        var baseAt = interval.Anchor ?? after;
        var period = Math.Max(1, interval.Seconds);
        if (baseAt > after) return baseAt;
        var elapsed = (after - baseAt).TotalSeconds;
        var periods = Math.Floor(elapsed / period) + 1;
        return baseAt.AddSeconds(periods * period);
    }
}
