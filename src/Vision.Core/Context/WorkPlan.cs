using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vision.Core;

// MARK: - The plan of a long job: the step list todo_write keeps
//
// The user follows a long job by its plan, so ticking a step has to be cheap and hard to get wrong. Sending the whole list again for
// every step was neither: models put it off until the end, or sent only the step that had changed and wiped the rest. A call may now
// say just what changed (done, current, drop, by number or by the step's words), and a list with only some of the steps updates those.
// A new list still replaces the old one, and an empty one clears it. Everything here is plain values; the run keeps the list and hands
// it to the tool (ToolContext.Todos). The same rules and words as Vision for macOS (WorkPlan.swift, 0.26).

public static class WorkPlan
{
    // MARK: Reading a list

    /// <summary>The steps not done yet, by their number in the list (from 1).</summary>
    public static IReadOnlyList<(int Number, TodoItem Step)> Open(IReadOnlyList<TodoItem> items)
    {
        var left = new List<(int, TodoItem)>();
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].Status != TodoStatus.Completed) left.Add((i + 1, items[i]));
        }
        return left;
    }

    /// <summary>The step being worked on (the furthest one, when several are marked), or the next one when none is; null when every
    /// step is done.</summary>
    public static (int Number, TodoItem Step)? Current(IReadOnlyList<TodoItem> items)
    {
        var left = Open(items);
        if (left.Count == 0) return null;
        for (var i = left.Count - 1; i >= 0; i--)
        {
            if (left[i].Step.Status == TodoStatus.InProgress) return left[i];
        }
        return left[0];
    }

    /// <summary>"Step 3 of 6: Wire the flag", for the line above the prompt box. Null when every step is done.</summary>
    public static string? CurrentLine(IReadOnlyList<TodoItem> items) =>
        Current(items) is { } current ? $"Step {current.Number} of {items.Count}: {current.Step.Content}" : null;

    /// <summary>Every step done (and there is one).</summary>
    public static bool IsDone(IReadOnlyList<TodoItem> items) => items.Count > 0 && Open(items).Count == 0;

    /// <summary>The list in a few words. <paramref name="live"/>: the work it is for is still going on. When it isn't, a list with
    /// open steps says so: nobody ticks them but the agent.</summary>
    public static string Headline(IReadOnlyList<TodoItem> items, bool live)
    {
        var left = Open(items).Count;
        var total = items.Count;
        if (left == 0) return total == 1 ? "The step is done" : $"All {total} steps done";
        if (live) return $"{total - left} of {total} steps done";
        // Nothing was begun: a plan the user asked for, say.
        if (items.All(i => i.Status == TodoStatus.Pending)) return $"{Counted(total)}, none ticked off";
        return $"Ended with {left} of {Counted(total)} open";
    }

    internal static string Counted(int steps) => $"{steps} step{(steps == 1 ? "" : "s")}";

    // MARK: Keeping a list

    private static readonly JsonSerializerOptions StoredJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed record StoredStep(string Content, string Status);

    /// <summary>The list as it is kept on disk (the same JSON as Vision for macOS: [{"content","status"}]).</summary>
    public static string Stored(IReadOnlyList<TodoItem> items) =>
        JsonSerializer.Serialize(items.Select(i => new StoredStep(i.Content, Raw(i.Status))).ToList(), StoredJson);

    /// <summary>Read back; null when there is no list in <paramref name="text"/> (older rows kept none).</summary>
    public static IReadOnlyList<TodoItem>? Read(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            var rows = JsonSerializer.Deserialize<List<StoredStep>>(text, StoredJson);
            if (rows is null) return null;
            return Numbered(rows.Where(r => r.Content is not null).Select(r => (r.Content, FromRaw(r.Status) ?? TodoStatus.Pending)));
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>"pending", "in_progress", "completed": the status words the tool and the stored list use.</summary>
    public static string Raw(TodoStatus status) => status switch
    {
        TodoStatus.InProgress => "in_progress",
        TodoStatus.Completed => "completed",
        _ => "pending",
    };

    private static TodoStatus? FromRaw(string? raw) => raw switch
    {
        "in_progress" => TodoStatus.InProgress,
        "completed" => TodoStatus.Completed,
        "pending" => TodoStatus.Pending,
        _ => null,
    };

    private static List<TodoItem> Numbered(IEnumerable<(string Content, TodoStatus Status)> steps) =>
        steps.Select((s, i) => new TodoItem((i + 1).ToString(CultureInfo.InvariantCulture), s.Content, s.Status)).ToList();

    // MARK: A todo_write call

    /// <summary>What a call made of the list, and what the model is told. <see cref="Items"/> is null when nothing changed.</summary>
    public sealed record Outcome(IReadOnlyList<TodoItem>? Items, string Output);

    /// <summary>One step as a call sends it. Without words, Number says which one it is; without a status, it keeps its own.
    /// IsNumber: the words are only that number ("3", "Step 3"): they name the plan's step, when it has one.</summary>
    private sealed record Sent(string? Content, int? Number, Mark? Mark, bool IsNumber = false);

    /// <summary>What a status word means. (A step called off is taken out of the list.)</summary>
    internal enum Mark { Pending, InProgress, Completed, Dropped }

    private static TodoStatus StatusOf(Mark mark) => mark switch
    {
        Mark.InProgress => TodoStatus.InProgress,
        Mark.Completed => TodoStatus.Completed,
        _ => TodoStatus.Pending,
    };

    /// <summary>Carry out a call on <paramref name="plan"/>. Small models leave things out and use other words, so it takes the common
    /// ones. <paramref name="isOurs"/>: the run works on that plan, rather than finding one from some earlier request;
    /// <paramref name="isAGuess"/>: that is only likely (see <see cref="PlanKeeper"/>).</summary>
    public static Outcome Apply(JsonObject args, IReadOnlyList<TodoItem> plan, bool isOurs = true, bool isAGuess = false)
    {
        var list = SentList(Value(args, "todos", "items", "tasks", "steps", "plan", "list"));
        var done = References(Value(args, "done", "completed", "complete", "finished"));
        var current = References(Value(args, "current", "in_progress", "start", "started", "active", "doing"));
        var drop = References(Value(args, "drop", "dropped", "remove", "removed", "cancelled", "canceled", "skip"));
        // Some models fill in every field: an empty list beside a tick is no wish to clear the plan.
        var marks = done.Count > 0 || current.Count > 0 || drop.Count > 0;
        if (marks && list is { Count: 0 }) list = null;

        if (list is null && !marks)
            return new Outcome(null, "Error: say what changed: {\"done\":[1],\"current\":2}, or send the plan: " +
                                     "{\"todos\":[{\"content\":\"…\",\"status\":\"pending\"}]}.");
        if (list is null && plan.Count == 0)
            return new Outcome(null, "Error: there is no plan yet. Write it first: " +
                                     "{\"todos\":[{\"content\":\"…\",\"status\":\"in_progress\"},{\"content\":\"…\",\"status\":\"pending\"}]}.");

        var steps = plan.ToList();
        IReadOnlyList<string> kept = [];
        if (list is not null) (steps, kept) = Merged(list, plan, isOurs, isAGuess);
        // Every number in the call is one of the list as it was then, so a step goes last.
        var unknown = new List<string>();
        var ticked = Places(done, steps, unknown);
        var begun = Places(current, steps, unknown);
        var gone = Places(drop, steps, unknown).ToHashSet();
        if (list is null && ticked.Count == 0 && begun.Count == 0 && gone.Count == 0)
            return new Outcome(null, $"Error: the plan has no step {string.Join(", ", unknown)}. It is:\n" + Shown(plan));
        foreach (var place in begun) steps[place] = steps[place] with { Status = TodoStatus.InProgress };
        foreach (var place in ticked) steps[place] = steps[place] with { Status = TodoStatus.Completed };
        steps = Numbered(steps.Where((_, i) => !gone.Contains(i)).Select(s => (s.Content, s.Status)));

        if (steps.Count == 0) return new Outcome([], "Task list cleared.");
        var lines = new List<string> { $"Task list updated: {steps.Count - Open(steps).Count} of {steps.Count} done.", Shown(steps), Next(steps) };
        // (By its words: the call may have moved it, or ticked it as well.)
        var left = Open(steps).Where(s => kept.Contains(s.Step.Content)).Select(s => s.Number.ToString(CultureInfo.InvariantCulture)).ToList();
        if (left.Count > 0)
            lines.Add($"(Not in the list you sent, so still open: {string.Join(", ", left)}. If they aren't needed: {{\"drop\":[{string.Join(",", left)}]}}.)");
        // Going on to the next step without a word on the last one is how ticks get lost.
        var started = Open(steps).Where(s => s.Step.Status == TodoStatus.InProgress).Select(s => s.Number).ToList();
        if (started.Count > 1)
        {
            var last = started[^2];
            lines.Add($"(Step {last} is still marked as started. If it is done: {{\"done\":[{last}]}}.)");
        }
        if (unknown.Count > 0) lines.Add($"(No step {string.Join(", ", unknown)} in the plan.)");
        return new Outcome(steps, string.Join("\n", lines));
    }

    /// <summary>The list as the model gets it back: "1. ✓ Read the report".</summary>
    public static string Shown(IReadOnlyList<TodoItem> items) =>
        string.Join("\n", items.Select((item, i) => $"{i + 1}. {item.Status switch
        {
            TodoStatus.InProgress => "◐",
            TodoStatus.Completed => "✓",
            _ => "☐",
        }} {item.Content}"));

    /// <summary>What comes next, and the call that says so: a model that forgets the short form has it in front of it.</summary>
    internal static string Next(IReadOnlyList<TodoItem> items)
    {
        if (Current(items) is not { } current) return "Every step is done.";
        var place = $"step {current.Number} of {items.Count}: {current.Step.Content}";
        if (current.Step.Status != TodoStatus.InProgress) return $"Next is {place}. When you start it: {{\"current\":{current.Number}}}.";
        return $"Now {place}. As soon as it is done and checked: {Tick(current.Number, items)}.";
    }

    /// <summary>The call that ticks step <paramref name="number"/> and starts the one after it.</summary>
    internal static string Tick(int number, IReadOnlyList<TodoItem> items)
    {
        foreach (var (n, step) in Open(items))
        {
            if (n != number && step.Status == TodoStatus.Pending) return $"{{\"done\":[{number}],\"current\":{n}}}";
        }
        return $"{{\"done\":[{number}]}}";
    }

    // MARK: Putting a sent list and the one there together

    /// <summary>The list a call leaves behind. A list with every step of the plan in it, or with mostly new ones, is the plan from now
    /// on. One with only some of the steps updates those: the others stay (kept are the open ones), so a model that sends just the step
    /// it finished doesn't wipe the rest. Nor does one that sends just the step it found.</summary>
    private static (List<TodoItem> Steps, IReadOnlyList<string> Kept) Merged(IReadOnlyList<Sent> sent, IReadOnlyList<TodoItem> plan,
                                                                             bool isOurs, bool isAGuess)
    {
        if (sent.Count == 0) return ([], []);
        TodoItem? Filled(Sent step, int? spot)
        {
            var words = step.Content;
            var status = step.Mark is { } mark ? StatusOf(mark) : (TodoStatus?)null;
            if (spot is { } at)
            {
                var there = plan[at];
                // (A step that was only said with fewer words keeps the ones the user has been reading.)
                if (step.IsNumber || Gist(step.Content ?? "").IsSubsetOf(Gist(there.Content))) words = there.Content;
                status ??= there.Status;
            }
            if (step.Mark == Mark.Dropped || words is null) return null;
            return new TodoItem("", words, status ?? TodoStatus.Pending);
        }
        var spots = PlacesOf(sent, plan);
        // Over a list from some earlier request, a list of steps is a new plan, also where both have a step called "Test it". (One step
        // by itself may still be a tick on the old one.) Where nobody has said whose the plan is, a list with nothing but steps of it does.
        var worded = sent.Count(s => s.Content is not null && !s.IsNumber);
        var isForeign = !isOurs || (isAGuess && spots.Any(s => s is null));
        if (isForeign && worded > 1) return (sent.Select(s => Filled(s, null)).OfType<TodoItem>().ToList(), []);

        var used = spots.OfType<int>().ToHashSet();
        var known = used.Count;
        var settled = Open(plan).Count == 0;
        var addsOne = isOurs && !settled && plan.Count > 1 && sent.Count == 1 && known == 0;
        var mostlyNew = known * 2 < sent.Count || (settled && known < sent.Count);
        var replaces = known == plan.Count || (mostlyNew && !addsOne);
        if (replaces) return (sent.Select((s, i) => Filled(s, spots[i])).OfType<TodoItem>().ToList(), []);

        // New steps go in behind the known one they were sent after.
        var updated = plan.ToList();
        var dropped = new HashSet<int>();
        var added = new Dictionary<int, List<TodoItem>>();
        var last = plan.Count - 1;
        for (var i = 0; i < sent.Count; i++)
        {
            var step = sent[i];
            if (spots[i] is { } spot)
            {
                if (step.Mark is { } mark) updated[spot] = updated[spot] with { Status = StatusOf(mark) };
                if (step.Mark == Mark.Dropped) dropped.Add(spot);
                last = spot;
            }
            else if (Filled(step, null) is { } item)
            {
                if (!added.TryGetValue(last, out var behind)) added[last] = behind = [];
                behind.Add(item);
            }
        }
        var steps = new List<TodoItem>();
        for (var index = 0; index < plan.Count; index++)
        {
            if (!dropped.Contains(index)) steps.Add(updated[index]);
            if (added.TryGetValue(index, out var behind)) steps.AddRange(behind);
        }
        // (A list may have come with steps for an empty plan's "spot -1": none here, plan.Count > 0 on this path.)
        var left = Enumerable.Range(0, plan.Count).Where(i => !used.Contains(i) && plan[i].Status != TodoStatus.Completed);
        return (steps, left.Select(i => plan[i].Content).ToList());
    }

    /// <summary>Which steps of the plan the sent ones are, null for a new one. The ones with a step's very words come first. Any other
    /// may be a step said in other words: with fewer of them, or with most of them and the step's number. (The number alone says
    /// nothing: a new list counts from 1 as well.)</summary>
    private static int?[] PlacesOf(IReadOnlyList<Sent> sent, IReadOnlyList<TodoItem> plan)
    {
        var keys = plan.Select(p => Key(p.Content)).ToList();
        var gists = plan.Select(p => Gist(p.Content)).ToList();
        var spots = new int?[sent.Count];
        var used = new HashSet<int>();
        for (var index = 0; index < sent.Count; index++)
        {
            if (sent[index].Content is not { } content) continue;
            var wanted = Key(content);
            for (var k = 0; k < keys.Count; k++)
            {
                if (used.Contains(k) || keys[k] != wanted) continue;
                spots[index] = k;
                used.Add(k);
                break;
            }
        }
        for (var index = 0; index < sent.Count; index++)
        {
            if (spots[index] is not null) continue;
            var step = sent[index];
            int? numbered = null;
            if (step.Number is { } number && number - 1 >= 0 && number - 1 < plan.Count && !used.Contains(number - 1)) numbered = number - 1;
            var found = numbered;
            if (step.Content is { } content && !step.IsNumber) found = PlaceLike(Gist(content), gists, used, numbered);
            if (found is not { } spot) continue;
            spots[index] = spot;
            used.Add(spot);
        }
        return spots;
    }

    /// <summary>The step a sent one means when it doesn't have its words: the one with its number, if they share most of their words,
    /// or the only one that has all of its words and more.</summary>
    private static int? PlaceLike(HashSet<string> words, IReadOnlyList<HashSet<string>> gists, HashSet<int> used, int? numbered)
    {
        if (words.Count == 0) return null;
        if (numbered is { } n)
        {
            var shared = words.Count(gists[n].Contains);
            if (shared * 4 > words.Count + gists[n].Count) return n;
        }
        var fuller = Enumerable.Range(0, gists.Count).Where(i => !used.Contains(i) && words.IsSubsetOf(gists[i])).ToList();
        return fuller.Count == 1 ? fuller[0] : null;
    }

    // MARK: Reading what a call says

    /// <summary>The first of <paramref name="names"/> the call has something under.</summary>
    private static JsonNode? Value(JsonObject args, params string[] names)
    {
        foreach (var name in names)
        {
            if (args.TryGetPropertyValue(name, out var node) && node is not null && !(node is JsonValue v && v.GetValueKind() == JsonValueKind.Null))
                return node;
        }
        return null;
    }

    private static bool TryString(JsonNode? node, out string text)
    {
        text = "";
        if (node is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.TryGetValue<string>(out var s))
        {
            text = s;
            return true;
        }
        return false;
    }

    private static bool TryBool(JsonNode? node, out bool flag)
    {
        flag = false;
        if (node is not JsonValue value) return false;
        switch (value.GetValueKind())
        {
            case JsonValueKind.True: flag = true; return true;
            case JsonValueKind.False: return true;
            default: return false;
        }
    }

    private static bool TryDouble(JsonNode? node, out double number)
    {
        number = 0;
        return node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue(out number);
    }

    /// <summary>The steps of a sent list; null when the call has none that can be read. (Only a list that really is empty clears the
    /// plan.) It may be an array of objects or of plain strings, or one string with a step on each line.</summary>
    private static List<Sent>? SentList(JsonNode? value)
    {
        if (value is null) return null;
        if (TryString(value, out var text))
        {
            if (text.TrimStart().StartsWith('['))
            {
                try
                {
                    if (JsonNode.Parse(text) is JsonArray inner) return SentList(inner);
                }
                catch (Exception ex) when (ex is JsonException or ArgumentException) { }
            }
            var lines = TextUtil.NormalizeNewlines(text).Split('\n').Select(l => SentStep(JsonValue.Create(l))).OfType<Sent>().ToList();
            return lines.Count == 0 ? null : lines;
        }
        if (value is JsonObject one) return SentStep(one) is { } single ? [single] : null;
        if (value is not JsonArray array) return null;
        var steps = array.Select(SentStep).OfType<Sent>().ToList();
        return steps.Count == 0 && array.Count > 0 ? null : steps;
    }

    private static readonly string[] WordFields = ["content", "title", "text", "task", "step", "description", "name", "todo", "item"];

    private static Sent? SentStep(JsonNode? value)
    {
        if (TryString(value, out var text))
        {
            var (words, mark, listed) = Unmarked(text);
            var only = NumberOf(JsonValue.Create(words));
            return words.Length == 0 ? null : new Sent(words, only ?? listed, mark, only is not null);
        }
        if (value is not JsonObject fields) return null;
        string? said = null;
        foreach (var name in WordFields)
        {
            if (fields.TryGetPropertyValue(name, out var node) && TryString(node, out var s) && s.Trim().Length > 0)
            {
                said = s;
                break;
            }
        }
        int? number = null;
        foreach (var name in new[] { "step", "number", "id", "index" })
        {
            if (fields.TryGetPropertyValue(name, out var node) && NumberOf(node) is { } n)
            {
                number = n;
                break;
            }
        }
        Mark? stated = null;
        foreach (var name in new[] { "status", "state", "progress" })
        {
            if (fields.TryGetPropertyValue(name, out var node) && MarkOf(node) is { } m)
            {
                stated = m;
                break;
            }
        }
        if (stated is null)
        {
            foreach (var name in new[] { "done", "completed", "complete", "finished" })
            {
                if (fields.TryGetPropertyValue(name, out var node) && MarkOf(node) is { } m)
                {
                    stated = m;
                    break;
                }
            }
        }
        if (said is null) return number is { } alone ? new Sent(null, alone, stated) : null;
        var (content, ownMark, listedNumber) = Unmarked(said);
        if (content.Length == 0) return null;
        if (NumberOf(JsonValue.Create(content)) is { } bare) return new Sent(content, bare, stated ?? ownMark, true);
        return new Sent(content, number ?? listedNumber, stated ?? ownMark);
    }

    /// <summary>What a status word (or a plain yes or no) means; null when there is none.</summary>
    internal static Mark? MarkOf(JsonNode? value)
    {
        if (TryBool(value, out var flag)) return flag ? Mark.Completed : Mark.Pending;
        if (!TryString(value, out var text)) return null;
        var word = text.Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_');
        if (word.Length == 0) return null;
        if (CompletedWords.Contains(word)) return Mark.Completed;
        if (StartedWords.Contains(word)) return Mark.InProgress;
        if (DroppedWords.Contains(word)) return Mark.Dropped;
        return Mark.Pending;
    }

    private static readonly HashSet<string> CompletedWords = new(StringComparer.Ordinal)
    {
        "completed", "complete", "done", "finished", "finish", "closed", "checked", "ticked", "passed", "resolved",
        "ok", "yes", "true", "x", "[x]", "✓", "✔", "✅", "☑",
    };

    private static readonly HashSet<string> StartedWords = new(StringComparer.Ordinal)
    {
        "in_progress", "inprogress", "progress", "doing", "current", "active", "started", "working", "working_on_it",
        "ongoing", "running", "wip", "now", "[~]", "~", "◐",
    };

    private static readonly HashSet<string> DroppedWords = new(StringComparer.Ordinal)
    {
        "cancelled", "canceled", "dropped", "skipped", "removed", "deleted", "not_needed", "obsolete", "n/a",
    };

    private abstract record Reference
    {
        public sealed record Number(int Value) : Reference;
        public sealed record Words(string Text) : Reference;
        /// <summary>The step marked as being worked on ("done": true).</summary>
        public sealed record CurrentOne : Reference;
        public sealed record All : Reference;
    }

    /// <summary>Which steps done, current or drop name: numbers or words, one or several, in an array or not.</summary>
    private static List<Reference> References(JsonNode? value)
    {
        if (value is null) return [];
        if (value is JsonArray array)
        {
            var all = new List<Reference>();
            foreach (var one in array) all.AddRange(References(one));
            return all;
        }
        if (TryBool(value, out var flag)) return flag ? [new Reference.CurrentOne()] : [];
        // (Zero is a field filled in for form's sake: the steps count from one.)
        if (!TryString(value, out _) && value is JsonValue && NumberOf(value) is { } given) return given == 0 ? [] : [new Reference.Number(given)];
        if (value is JsonObject fields)
        {
            if (SentStep(fields) is not { } step) return [];
            if (step.Content is { } content && !step.IsNumber) return [new Reference.Words(content)];
            if (step.Number is { } place) return [new Reference.Number(place)];
            return [];
        }
        if (!TryString(value, out var text)) return [];
        var said = text.Trim();
        if (said.Length == 0 || said == "0" || said.ToLowerInvariant() is "none" or "null" or "false") return [];
        if (said.ToLowerInvariant() is "all" or "everything") return [new Reference.All()];
        if (Numbers(said) is { } several) return several.Select(n => (Reference)new Reference.Number(n)).ToList();
        return [new Reference.Words(said)];
    }

    private static int? NumberOf(JsonNode? value)
    {
        if (TryString(value, out var text))
        {
            var digits = text.ToLowerInvariant().Replace("step", "", StringComparison.Ordinal).Trim(' ', '#', '.', ':', ')', '(');
            return int.TryParse(digits, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : null;
        }
        if (TryBool(value, out _)) return null;
        if (!TryDouble(value, out var number)) return null;
        return double.IsFinite(number) && Math.Abs(number) < 10_000 ? (int)number : null;
    }

    /// <summary>"2, 3", "1 and 2", "2-4", "[1,2]": the numbers in a text that is nothing but numbers.</summary>
    private static List<int>? Numbers(string text)
    {
        var plain = text.ToLowerInvariant().Replace("steps", " ", StringComparison.Ordinal).Replace("step", " ", StringComparison.Ordinal)
            .Replace("and", " ", StringComparison.Ordinal).Replace('–', '-');
        var found = new List<int>();
        foreach (var part in plain.Split([',', ';', '&', '#', '[', ']', '(', ')', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            var ends = part.Split('-', StringSplitOptions.RemoveEmptyEntries);
            if (IsDigits(part) && int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var only))
            {
                found.Add(only);
            }
            else if (part.Count(c => c == '-') == 1 && ends.Length == 2 && IsDigits(ends[0]) && IsDigits(ends[1])
                     && int.TryParse(ends[0], NumberStyles.None, CultureInfo.InvariantCulture, out var first)
                     && int.TryParse(ends[1], NumberStyles.None, CultureInfo.InvariantCulture, out var last)
                     && first <= last && last - first < 100)
            {
                for (var n = first; n <= last; n++) found.Add(n);
            }
            else
            {
                return null;
            }
        }
        return found.Count == 0 ? null : found;

        static bool IsDigits(string s) => s.Length is > 0 and < 10 && s.All(char.IsAsciiDigit);
    }

    /// <summary>The places in the list of what a call names; what it doesn't have goes in <paramref name="unknown"/>.</summary>
    private static List<int> Places(IReadOnlyList<Reference> references, IReadOnlyList<TodoItem> items, List<string> unknown)
    {
        var found = new List<int>();
        foreach (var reference in references)
        {
            switch (reference)
            {
                case Reference.Number number:
                    if (number.Value - 1 >= 0 && number.Value - 1 < items.Count) found.Add(number.Value - 1);
                    else unknown.Add(number.Value.ToString(CultureInfo.InvariantCulture));
                    break;
                case Reference.Words words:
                    if (PlaceNamed(words.Text, items) is { } spot) found.Add(spot);
                    else unknown.Add($"“{words.Text}”");
                    break;
                case Reference.CurrentOne:
                    found.AddRange(Enumerable.Range(0, items.Count).Where(i => items[i].Status == TodoStatus.InProgress));
                    break;
                case Reference.All:
                    found.AddRange(Enumerable.Range(0, items.Count));
                    break;
            }
        }
        return found;
    }

    /// <summary>The step with these words, or the only one that has them in it (a model shortens a step's text), or the one whose
    /// number they start with.</summary>
    private static int? PlaceNamed(string words, IReadOnlyList<TodoItem> items)
    {
        var wanted = Key(words);
        if (wanted.Length == 0) return null;
        var keys = items.Select(i => Key(i.Content)).ToList();
        var exact = keys.IndexOf(wanted);
        if (exact >= 0) return exact;
        if (wanted.Length >= 4)
        {
            var near = Enumerable.Range(0, keys.Count)
                .Where(i => keys[i].Contains(wanted, StringComparison.Ordinal) || (keys[i].Length >= 4 && wanted.Contains(keys[i], StringComparison.Ordinal)))
                .ToList();
            if (near.Count == 1) return near[0];
        }
        // "Added the option" for "Add the option".
        var said = Gist(words);
        var alike = Enumerable.Range(0, items.Count).Where(i =>
        {
            var step = Gist(items[i].Content);
            return said.Count > 0 && step.Count > 0 && (said.IsSubsetOf(step) || step.IsSubsetOf(said));
        }).ToList();
        if (alike.Count == 1) return alike[0];
        var rest = words.ToLowerInvariant().Replace("step", "", StringComparison.Ordinal).TrimStart(' ', '#');
        var digits = new string(rest.TakeWhile(char.IsAsciiDigit).ToArray());
        if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number - 1 < 0 || number - 1 >= items.Count)
            return null;
        return number - 1;
    }

    private static readonly (string Sign, Mark? Meaning)[] MarkSigns =
    [
        ("[x]", Mark.Completed), ("[X]", Mark.Completed), ("[~]", Mark.InProgress), ("[ ]", Mark.Pending), ("[]", Mark.Pending),
        ("✓", Mark.Completed), ("✔", Mark.Completed), ("✅", Mark.Completed), ("☑", Mark.Completed), ("◐", Mark.InProgress),
        ("☐", Mark.Pending), ("- ", null), ("* ", null), ("• ", null),
    ];

    /// <summary>A step's text without the number and the mark models copy from the list they were shown ("2. ✓ Add tests",
    /// "- [x] Add tests") or put there themselves ("Step 2: Add tests"), and what those said.</summary>
    internal static (string Words, Mark? Mark, int? Number) Unmarked(string text)
    {
        var rest = text.Trim();
        Mark? mark = null;
        int? number = null;
        for (var round = 0; round < 4; round++)
        {
            rest = rest.TrimStart();
            var matched = false;
            foreach (var (sign, meaning) in MarkSigns)
            {
                if (!rest.StartsWith(sign, StringComparison.Ordinal)) continue;
                rest = rest[sign.Length..];
                mark = meaning ?? mark;
                matched = true;
                break;
            }
            if (matched) continue;
            if (AfterStepNumber(rest) is { } named)
            {
                number ??= named.Number;
                rest = named.Words;
                continue;
            }
            // "2. " or "2) ", and not "2.5 mm holes".
            var digits = new string(rest.TakeWhile(char.IsAsciiDigit).ToArray());
            var after = rest[digits.Length..];
            if (digits.Length == 0 || digits.Length >= 4 || after.Length < 2 || (after[0] != '.' && after[0] != ')') || !char.IsWhiteSpace(after[1]))
                break;
            number ??= int.Parse(digits, CultureInfo.InvariantCulture);
            rest = after[1..];
        }
        return (rest.Trim(), mark, number);
    }

    /// <summary>"Step 2: Add tests", "step 2 of 5 - Add tests": the number and the words behind it. Null when it starts otherwise ("Step 2
    /// motor", "Stepper"), and when there are no other words.</summary>
    private static (int Number, string Words)? AfterStepNumber(string text)
    {
        if (text.Length < 4 || !text[..4].Equals("step", StringComparison.OrdinalIgnoreCase)) return null;
        var start = text[4..].TrimStart(' ', '\t', '#');
        var digits = new string(start.TakeWhile(char.IsAsciiDigit).ToArray());
        if (digits.Length == 0 || digits.Length >= 4) return null;
        var number = int.Parse(digits, CultureInfo.InvariantCulture);
        var rest = start[digits.Length..].TrimStart();
        if (rest.Length >= 3 && rest[..3].Equals("of ", StringComparison.OrdinalIgnoreCase))
            rest = new string(rest[3..].SkipWhile(c => char.IsWhiteSpace(c) || char.IsDigit(c)).ToArray());
        if (rest.Length == 0 || !":.)-–—".Contains(rest[0])) return null;
        var sign = rest[0];
        var afterSign = rest[1..];
        if (sign != ':' && (afterSign.Length == 0 || !char.IsWhiteSpace(afterSign[0]))) return null;
        var words = afterSign.TrimStart();
        return words.Length == 0 ? null : (number, words);
    }

    /// <summary>What two texts of the same step have in common.</summary>
    internal static string Key(string text)
    {
        var words = Unmarked(text).Words.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', words).Trim('.', ',', ';', ':', '!', '*', '`', '"', '\'');
    }

    /// <summary>What a step's text comes down to: its words without the small ones and without their endings, so that "Added the
    /// options" is the same as "Add option".</summary>
    private static HashSet<string> Gist(string text)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        foreach (var c in Key(text))
        {
            if (char.IsLetterOrDigit(c))
            {
                word.Append(c);
                continue;
            }
            if (word.Length > 0) words.Add(word.ToString());
            word.Clear();
        }
        if (word.Length > 0) words.Add(word.ToString());
        var telling = words.Where(w => !SmallWords.Contains(w)).ToList();
        return (telling.Count == 0 ? words : telling).Select(Stem).ToHashSet(StringComparer.Ordinal);
    }

    private static readonly HashSet<string> SmallWords = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "it", "its", "to", "of", "and", "in", "on", "for", "with", "is", "be",
    };

    private static string Stem(string word)
    {
        foreach (var ending in new[] { "ing", "ed", "es", "s", "e" })
        {
            if (word.EndsWith(ending, StringComparison.Ordinal) && word.Length >= ending.Length + 3) return word[..^ending.Length];
        }
        return word;
    }
}

/// <summary>Steps ticked off together, as the small line in the transcript shows them.</summary>
public sealed record PlanTicks(IReadOnlyList<PlanTicks.Step> Steps, int Total)
{
    /// <param name="Number">Its place in the list, from 1.</param>
    public sealed record Step(int Number, string Content);

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>What was ticked off between two states of a list; null when nothing was. A new list that comes with steps done ticks
    /// nothing: they were done before there was a plan.</summary>
    public static PlanTicks? Between(IReadOnlyList<TodoItem> before, IReadOnlyList<TodoItem> after)
    {
        var old = before.Select(i => WorkPlan.Key(i.Content)).ToList();
        var now = after.Select(i => WorkPlan.Key(i.Content)).ToList();
        var known = old.ToHashSet(StringComparer.Ordinal);
        if (!now.Any(known.Contains)) return null;
        var done = Enumerable.Range(0, before.Count).Where(i => before[i].Status == TodoStatus.Completed).Select(i => old[i])
            .ToHashSet(StringComparer.Ordinal);
        var there = now.ToHashSet(StringComparer.Ordinal);
        var ticked = new List<Step>();
        for (var index = 0; index < after.Count; index++)
        {
            if (after[index].Status != TodoStatus.Completed || done.Contains(now[index])) continue;
            // A done step whose words were changed is no new tick.
            if (!known.Contains(now[index]) && index < before.Count && before[index].Status == TodoStatus.Completed
                && !there.Contains(old[index]))
                continue;
            ticked.Add(new Step(index + 1, after[index].Content));
        }
        return ticked.Count == 0 ? null : new PlanTicks(ticked, after.Count);
    }

    /// <summary>"Step 2 of 5: Add the option", "Steps 2–4 of 5: Add the option · Wire it · Test it".</summary>
    public string Line
    {
        get
        {
            if (Steps.Count == 0) return "";
            var numbers = Steps.Select(s => s.Number).ToList();
            var (first, last) = (numbers[0], numbers[^1]);
            string place;
            if (numbers.Count == 1) place = $"Step {first}";
            else if (last - first == numbers.Count - 1 && numbers.Count > 2) place = $"Steps {first}–{last}";
            else place = "Steps " + string.Join(", ", numbers.Take(numbers.Count - 1)) + $" and {last}";
            return $"{place} of {Total}: " + string.Join(" · ", Steps.Select(s => s.Content));
        }
    }

    private sealed record StoredTicks(List<Step>? Steps, int Total);

    /// <summary>As kept on disk (the same JSON as Vision for macOS: {"steps":[{"number","content"}],"total"}).</summary>
    public string Stored => JsonSerializer.Serialize(new StoredTicks(Steps.ToList(), Total), Json);

    /// <summary>Read back from the disk; null when <paramref name="text"/> holds none.</summary>
    public static PlanTicks? FromStored(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            var read = JsonSerializer.Deserialize<StoredTicks>(text, Json);
            if (read?.Steps is not { Count: > 0 } steps) return null;
            return new PlanTicks(steps.Where(s => s.Content is not null).ToList(), read.Total);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return null;
        }
    }
}
