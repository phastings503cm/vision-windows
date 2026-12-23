using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vision.Core;

/// <summary>The order in which a fan-out's tasks may run. A task that needs others' results (<c>after</c>) starts when those are
/// done; two that change the same files run one after the other. Everything else runs side by side. Tasks are known by their
/// place in the list, from 0; people and models see them from 1. The same rules as Vision for macOS (DelegatePlan.swift).</summary>
public sealed record DelegatePlan(IReadOnlyList<IReadOnlyList<int>> After, IReadOnlyList<IReadOnlyList<int>> Behind)
{
    public enum Turn
    {
        Wait,
        Start,
        /// <summary>Nothing it needs came of any of the tasks it waited for.</summary>
        Skip,
    }

    /// <summary><paramref name="after"/> as given, <paramref name="files"/> for each task. Fails, saying why, when tasks wait
    /// for each other in a circle.</summary>
    public static (DelegatePlan? Plan, string? Problem) Make(IReadOnlyList<IReadOnlyList<int>> after, IReadOnlyList<IReadOnlyList<ClaimPath>> files)
    {
        if (FindCircle(after) is { } circle)
        {
            var path = string.Join(" → ", circle.Select(t => (t + 1).ToString(CultureInfo.InvariantCulture)));
            return (null, $"tasks wait for each other in a circle ({path}, where each waits for the next), so none of them could start. Fix `after`.");
        }
        var behind = after.Select(_ => new List<int>()).ToList();
        // Whether `task` already comes after `other`, one way or another.
        bool Comes(int task, int other)
        {
            var seen = new HashSet<int> { task };
            var queue = new Stack<int>([task]);
            while (queue.TryPop(out var next))
            {
                foreach (var one in after[next].Concat(behind[next]))
                {
                    if (!seen.Add(one)) continue;
                    if (one == other) return true;
                    queue.Push(one);
                }
            }
            return false;
        }
        for (var second = 0; second < after.Count; second++)
        {
            for (var first = 0; first < second; first++)
            {
                if (!files[first].Any(file => files[second].Any(f => f.Overlaps(file)))) continue;
                // In the order they were given, unless `after` says otherwise.
                if (!Comes(second, first) && !Comes(first, second)) behind[second].Add(first);
            }
        }
        return (new DelegatePlan(after, behind.Select(b => (IReadOnlyList<int>)b).ToList()), null);
    }

    /// <summary>What <paramref name="task"/> does now. <paramref name="ended"/> says for each task how it ended: true finished,
    /// false failed or skipped, null not yet.</summary>
    public Turn TurnOf(int task, IReadOnlyList<bool?> ended)
    {
        if (!After[task].Concat(Behind[task]).All(t => ended[t] is not null)) return Turn.Wait;
        if (After[task].Count > 0 && After[task].All(t => ended[t] == false)) return Turn.Skip;
        return Turn.Start;
    }

    /// <summary>Tasks that wait for each other, from one round to itself; null when there are none.</summary>
    private static List<int>? FindCircle(IReadOnlyList<IReadOnlyList<int>> after)
    {
        var done = new HashSet<int>();
        var path = new List<int>();
        List<int>? Visit(int task)
        {
            var start = path.IndexOf(task);
            if (start >= 0) return [.. path.Skip(start), task];
            if (done.Contains(task)) return null;
            path.Add(task);
            foreach (var next in after[task])
            {
                if (Visit(next) is { } circle) return circle;
            }
            path.RemoveAt(path.Count - 1);
            done.Add(task);
            return null;
        }
        for (var task = 0; task < after.Count; task++)
        {
            if (Visit(task) is { } circle) return circle;
        }
        return null;
    }

    // MARK: What the model sent

    /// <summary>The tasks one waits for, as places in the list, in whatever shape they came: a list, one number, "1, 2", or a
    /// task's description. <paramref name="task"/> is the asking task's own place, <paramref name="names"/> what the tasks are
    /// called.</summary>
    public static (IReadOnlyList<int>? After, string? Problem) AfterFrom(JsonNode? value, int task, IReadOnlyList<string> names)
    {
        var given = new List<object>();
        switch (value)
        {
            case null:
                break;
            case JsonArray list:
                foreach (var item in list)
                {
                    if (item is JsonValue v && v.TryGetValue<string>(out var s)) given.Add(s);
                    else if (item is JsonValue w && w.TryGetValue<long>(out var l)) given.Add(l);
                    else if (item is JsonValue n && n.TryGetValue<double>(out var d)) given.Add(d);
                    else if (item is not null) given.Add(item.ToJsonString());
                }
                break;
            case JsonValue single when single.TryGetValue<string>(out var text):
                JsonArray? parsed = null;
                if (text.TrimStart().StartsWith('['))
                {
                    try { parsed = JsonNode.Parse(text) as JsonArray; } catch (JsonException) { }
                }
                if (parsed is not null) return AfterFrom(parsed, task, names);
                if (Position(text, names) is { } place) given.Add((double)(place + 1));
                else
                    given.AddRange(text.Split([',', ';', ' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries)
                        .Where(w => w.ToLowerInvariant() is not ("task" or "tasks" or "and")));
                break;
            case JsonValue whole when whole.TryGetValue<long>(out var l):
                given.Add(l);
                break;
            case JsonValue number when number.TryGetValue<double>(out var d):
                given.Add(d);
                break;
            default:
                given.Add(value.ToJsonString());
                break;
        }
        var output = new List<int>();
        foreach (var item in given)
        {
            int number;
            if (item is string text)
            {
                var trimmed = text.Trim();
                if (trimmed.Length == 0) continue;
                // "#2", "task 2"
                foreach (var lead in new[] { "task", "#" })
                {
                    if (trimmed.StartsWith(lead, StringComparison.OrdinalIgnoreCase) && !int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                    {
                        var rest = trimmed[lead.Length..].Trim();
                        if (int.TryParse(rest, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) trimmed = rest;
                    }
                }
                if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole)) number = whole;
                else if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) && Whole(real) is { } rounded) number = rounded;
                else if (Position(trimmed, names) is { } place) number = place + 1;
                else
                    return (null, $"task {task + 1}: `after` takes the numbers of other tasks in this list (1 to {names.Count}), not “{AgentTool.Clipped(text, 60)}”.");
            }
            else if (item is long l)
            {
                number = (int)Math.Clamp(l, int.MinValue, int.MaxValue);
            }
            else if (item is double d && Whole(d) is { } value2)
            {
                number = value2;
            }
            else
            {
                return (null, $"task {task + 1}: `after` takes the numbers of other tasks in this list (1 to {names.Count}).");
            }
            if (number < 1 || number > names.Count)
                return (null, $"task {task + 1} comes after task {number}, but there is no task {number}: they are numbered 1 to {names.Count}, in the order of the list.");
            if (number - 1 == task) return (null, $"task {task + 1} comes after itself.");
            if (!output.Contains(number - 1)) output.Add(number - 1);
        }
        return (output, null);
    }

    private static int? Position(string name, IReadOnlyList<string> names)
    {
        var wanted = name.Trim();
        if (wanted.Length == 0 || int.TryParse(wanted, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) return null;
        for (var i = 0; i < names.Count; i++)
        {
            if (string.Equals(names[i], wanted, StringComparison.OrdinalIgnoreCase)) return i;
        }
        return null;
    }

    private static int? Whole(double value) =>
        Math.Round(value) == value && Math.Abs(value) < 1e6 ? (int)value : null;
}
