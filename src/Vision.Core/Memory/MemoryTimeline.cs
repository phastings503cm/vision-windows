using System.Globalization;
using System.Text.RegularExpressions;

namespace Vision.Core;

// MARK: - The memory timeline
//
// Search ranks notes by how well they match; the timeline lays them out in the order they were learned —
// what was saved when, in which chat, and when it was last changed — so "what did we decide last week"
// and "what came out of that chat" have an answer. It is read straight off the notes' own dates: nothing
// extra is stored, and nothing here changes a note.

/// <summary>What happened to a note at a point on the timeline.</summary>
public enum MemoryEventKind
{
    /// <summary>The note was first saved.</summary>
    Learned,
    /// <summary>The note was changed later (restated, corrected, edited or pinned).</summary>
    Updated,
}

/// <summary>One point on the timeline: a note, and what happened to it when.</summary>
public sealed record MemoryEvent(MemoryItem Item, MemoryEventKind Kind, DateTimeOffset At);

/// <summary>The events of one calendar day, on the reader's clock.</summary>
public sealed record MemoryTimelineDay(DateOnly Day, IReadOnlyList<MemoryEvent> Events);

public sealed record MemoryTimelineOptions
{
    /// <summary>The project the chat is in: its notes and the global ones are listed, other projects' are not.</summary>
    public string? Project { get; init; }
    /// <summary>List every project's notes (the notes window).</summary>
    public bool AllProjects { get; init; }
    /// <summary>Only events at or after this moment.</summary>
    public DateTimeOffset? Since { get; init; }
    /// <summary>Only events before this moment.</summary>
    public DateTimeOffset? Until { get; init; }
    /// <summary>Only notes learned in this chat.</summary>
    public string? ChatId { get; init; }
    /// <summary>Only these notes (what a search found); null = all.</summary>
    public IReadOnlySet<string>? Ids { get; init; }
    /// <summary>A note changed after it was saved shows up a second time, when it changed.</summary>
    public bool IncludeUpdates { get; init; } = true;
    /// <summary>Pieces of a project's MEMORY.md, made searchable: they are a copy of a file, not something learned, so they
    /// are left out unless asked for.</summary>
    public bool IncludeFileCopies { get; init; }
    /// <summary>Keep only the latest this many events (still listed oldest first). Null = all.</summary>
    public int? Limit { get; init; }
}

public static class MemoryTimeline
{
    /// <summary>A change this soon after the save is part of saving it, not a later update.</summary>
    public static readonly TimeSpan UpdateGap = TimeSpan.FromMinutes(1);

    /// <summary>A piece of a project's MEMORY.md, made searchable: read from the file, not learned, so not on the timeline.</summary>
    public static bool IsFileCopy(MemoryItem item) => item.Source.StartsWith(MemoryInstructions.SourcePrefix, StringComparison.Ordinal);

    /// <summary>The notes' events in the order they happened, oldest first.</summary>
    public static IReadOnlyList<MemoryEvent> Build(IEnumerable<MemoryItem> items, MemoryTimelineOptions? options = null)
    {
        options ??= new MemoryTimelineOptions();
        var events = new List<MemoryEvent>();
        foreach (var item in items)
        {
            if (!options.IncludeFileCopies && IsFileCopy(item)) continue;
            if (!options.AllProjects && item.Project is not null && !MemoryStore.SameProject(item.Project, options.Project)) continue;
            if (options.ChatId is not null && !string.Equals(item.ChatId, options.ChatId, StringComparison.Ordinal)) continue;
            if (options.Ids is not null && !options.Ids.Contains(item.Id)) continue;
            Add(events, new MemoryEvent(item, MemoryEventKind.Learned, item.CreatedAt), options);
            // An import keeps the date its source gave the note; the import itself is not a change to what it says.
            if (options.IncludeUpdates && item.UpdatedAt - item.CreatedAt >= UpdateGap && !item.Source.StartsWith("import:", StringComparison.Ordinal))
                Add(events, new MemoryEvent(item, MemoryEventKind.Updated, item.UpdatedAt), options);
        }
        events.Sort(static (a, b) =>
        {
            var byTime = a.At.CompareTo(b.At);
            if (byTime != 0) return byTime;
            var byKind = a.Kind.CompareTo(b.Kind);
            return byKind != 0 ? byKind : string.CompareOrdinal(a.Item.Id, b.Item.Id);
        });
        if (options.Limit is { } limit && events.Count > Math.Max(0, limit)) events.RemoveRange(0, events.Count - Math.Max(0, limit));
        return events;
    }

    private static void Add(List<MemoryEvent> events, MemoryEvent entry, MemoryTimelineOptions options)
    {
        if (options.Since is { } since && entry.At < since) return;
        if (options.Until is { } until && entry.At >= until) return;
        events.Add(entry);
    }

    /// <summary>The events grouped by calendar day on <paramref name="zone"/>'s clock, in the order given.</summary>
    public static IReadOnlyList<MemoryTimelineDay> ByDay(IReadOnlyList<MemoryEvent> events, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var days = new List<MemoryTimelineDay>();
        List<MemoryEvent>? current = null;
        var currentDay = default(DateOnly);
        foreach (var entry in events)
        {
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(entry.At, zone).DateTime);
            if (current is null || day != currentDay)
            {
                current = [];
                currentDay = day;
                days.Add(new MemoryTimelineDay(day, current));
            }
            current.Add(entry);
        }
        return days;
    }

    /// <summary>A heading and the events under it, for the notes window.</summary>
    public sealed record Group(string Title, IReadOnlyList<MemoryEvent> Events);

    /// <summary>The events (oldest first, as <see cref="Build"/> gives them) newest first, under the same day headings as the
    /// Prompts timeline ("Today", "Yesterday", "Monday", "Oct 12").</summary>
    public static IReadOnlyList<Group> Grouped(IEnumerable<MemoryEvent> events, DateTimeOffset now, TimeZoneInfo? zone = null)
    {
        var groups = new List<(string Title, List<MemoryEvent> Events)>();
        foreach (var entry in events.Reverse())
        {
            var title = PromptTimeline.DayTitle(entry.At, now, zone);
            if (groups.Count > 0 && groups[^1].Title == title) groups[^1].Events.Add(entry);
            else groups.Add((title, [entry]));
        }
        return groups.Select(g => new Group(g.Title, g.Events)).ToList();
    }

    private static readonly Regex Span = new(@"^(\d{1,4})\s*(d|day|days|w|wk|week|weeks|mo|month|months|y|yr|year|years)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The start of "today", "yesterday", "this week", "7d", "2 weeks", "3 months", "1y" or a date ("2026-12-01"),
    /// counted back from <paramref name="now"/> on <paramref name="zone"/>'s clock. A span starts at midnight: "7d" is today
    /// and the whole of the seven days before it.</summary>
    public static bool TryParseStart(string? text, DateTimeOffset now, TimeZoneInfo zone, out DateTimeOffset start)
    {
        start = default;
        var raw = (text ?? "").Trim().ToLowerInvariant();
        if (raw.Length == 0) return false;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        DateOnly? day = raw switch
        {
            "today" => today,
            "yesterday" => today.AddDays(-1),
            "this week" or "week" => today.AddDays(-(((int)today.DayOfWeek + 6) % 7)), // since Monday
            "this month" or "month" => new DateOnly(today.Year, today.Month, 1),
            _ => null,
        };
        if (day is null && Span.Match(raw) is { Success: true } match)
        {
            var n = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var unit = match.Groups[2].Value;
            day = unit[0] switch
            {
                'd' => today.AddDays(-n),
                'w' => today.AddDays(-7 * n),
                'y' => today.AddYears(-Math.Min(n, 1000)),
                _ => today.AddMonths(-Math.Min(n, 12_000)),
            };
        }
        if (day is null && DateOnly.TryParseExact(raw, ["yyyy-MM-dd", "yyyy-M-d", "yyyy/MM/dd", "yyyy/M/d"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact))
            day = exact;
        if (day is null) return false;
        start = Midnight(day.Value, zone);
        return true;
    }

    /// <summary>The end of a day given as a date ("2026-12-01" = up to the start of 2 December), or of a word "today" /
    /// "yesterday"; false for anything else.</summary>
    public static bool TryParseEnd(string? text, DateTimeOffset now, TimeZoneInfo zone, out DateTimeOffset end)
    {
        end = default;
        var raw = (text ?? "").Trim().ToLowerInvariant();
        if (raw is "today" or "yesterday" || DateOnly.TryParseExact(raw, ["yyyy-MM-dd", "yyyy-M-d", "yyyy/MM/dd", "yyyy/M/d"], CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            if (!TryParseStart(raw, now, zone, out var start)) return false;
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, zone).DateTime);
            end = Midnight(day.AddDays(1), zone);
            return true;
        }
        return false;
    }

    /// <summary>Midnight at the start of <paramref name="day"/> on <paramref name="zone"/>'s clock. (Where a clock change
    /// skips midnight, the first moment of the day that exists.)</summary>
    private static DateTimeOffset Midnight(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(30);
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }
}
