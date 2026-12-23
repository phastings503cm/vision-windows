using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vision.Core;

// MARK: - What record_video plays while it records
//
// A game that only moves when W is held can't be shown by watching it. So record_video takes a list of timed key presses, holds,
// clicks and drags. This reads that list (the way a model writes it, which is not always the way the tool describes it) and turns it
// into a timeline of single events: key down, key up, mouse down, move, mouse up. A timeline rather than a list of steps, because keys
// overlap: jumping while running is Space inside a held W.
//
// Nothing here presses anything (Vision.Windows.ClipPlayer does), and everything is read before the first key goes down: a list with
// one bad key in it plays none of them. The same rules and words as Vision for macOS (ClipScript.swift, 0.26).

public sealed record ClipScript
{
    /// <summary>The longest clip, and so the latest anything in it can happen.</summary>
    public const double Longest = 20.0;
    /// <summary>A moment before the first action, so the clip shows what it started from.</summary>
    public const double Lead = 0.5;
    /// <summary>Between two actions when the list gives no times.</summary>
    public const double Gap = 0.3;
    /// <summary>How long a key is down when no hold is given. (A game reads its keys once a frame: a press shorter than a frame can go
    /// by unseen.)</summary>
    public const double TapHold = 0.08;
    public const double DragSeconds = 0.4;

    /// <summary>How a position is measured, as mouse measures them.</summary>
    public enum Coordinates { Screen, Picture, Normalized }

    /// <summary>The space a model named, with the spellings models use for each. Null for one that isn't one of them.</summary>
    public static Coordinates? ParseCoordinates(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "" or "screen" or "points" or "point" or "screen_points" or "absolute" => Coordinates.Screen,
        "picture" or "image" or "pixels" or "pixel" or "screenshot" or "picture_pixels" => Coordinates.Picture,
        "normalized" or "normalised" or "relative" or "0-1000" or "0–1000" or "per_mille" => Coordinates.Normalized,
        _ => null,
    };

    /// <summary>A position, measured the way mouse measures them.</summary>
    public sealed record Spot(double X, double Y, Coordinates Space);

    public enum Button { Left, Right, Middle }

    public abstract record What
    {
        /// <summary>Keys pressed together, as they were written ("w", "ctrl+s", "shift").</summary>
        public sealed record Keys(IReadOnlyList<string> Names) : What
        {
            public bool Equals(Keys? other) => other is not null && Names.SequenceEqual(other.Names);
            public override int GetHashCode() => Names.Count;
        }

        public sealed record Click(Spot At, Button Button, int Count) : What;
        public sealed record Drag(Spot From, Spot To, Button Button) : What;
    }

    /// <param name="At">Seconds after the recording began.</param>
    /// <param name="Hold">How long the key or the button is held, or how long a drag takes.</param>
    public sealed record Item(double At, double Hold, What What)
    {
        public double End => At + Hold;
    }

    public IReadOnlyList<Item> Items { get; init; } = [];

    public bool IsEmpty => Items.Count == 0;
    /// <summary>When the last action is over (0 without any).</summary>
    public double End => Items.Count == 0 ? 0 : Items.Max(i => i.End);
    public bool HasKeys => Items.Any(i => i.What is What.Keys);
    public bool HasMouse => Items.Any(i => i.What is not What.Keys);

    // MARK: Reading it

    public const string Form = "give a list like [{\"at\":0.5,\"key\":\"w\",\"hold\":2},{\"at\":1,\"key\":\"space\"},{\"at\":3,\"x\":400,\"y\":300}]";

    /// <summary>The actions argument. An array of objects is what the tool asks for; one object, a list of plain key names, and the same
    /// as text are read too. Either a script or what is wrong with it.</summary>
    public static (ClipScript? Script, string? Problem) Parse(JsonNode? raw)
    {
        if (raw is null || raw is JsonValue nothing && nothing.GetValueKind() == JsonValueKind.Null) return (new ClipScript(), null);
        List<JsonNode?> list;
        if (raw is JsonArray array)
        {
            list = [.. array];
        }
        else if (raw is JsonObject one)
        {
            list = [one];
        }
        else if (raw is JsonValue value && value.GetValueKind() == JsonValueKind.String)
        {
            var text = value.GetValue<string>().Trim();
            if (text.Length == 0) return (new ClipScript(), null);
            if (text.StartsWith('[') || text.StartsWith('{'))
            {
                JsonNode? inner;
                try
                {
                    inner = JsonNode.Parse(text);
                }
                catch (Exception ex) when (ex is JsonException or ArgumentException)
                {
                    return (null, $"can't read actions: {Form}");
                }
                if (inner is null) return (null, $"can't read actions: {Form}");
                return Parse(inner);
            }
            list = [JsonValue.Create(text)];
        }
        else
        {
            return (null, $"can't read actions: {Form}");
        }

        var items = new List<Item>();
        var next = Lead;
        for (var index = 0; index < list.Count; index++)
        {
            var (item, problem) = ItemOf(list[index], index + 1, next);
            if (problem is not null) return (null, problem);
            items.Add(item!);
            next = item!.End + Gap;
        }
        return (new ClipScript { Items = items }, null);
    }

    private static (Item? Item, string? Problem) ItemOf(JsonNode? entry, int number, double next)
    {
        JsonObject fields;
        if (entry is JsonObject obj) fields = obj;
        else if (entry is JsonValue v && v.GetValueKind() == JsonValueKind.String) fields = new JsonObject { ["key"] = v.GetValue<string>() };
        else return (null, $"can't read action {number}: {Form}");

        var at = SecondsOf(fields, "at", "time", "t", "start") ?? next;
        if (!double.IsFinite(at) || at >= Longest)
            return (null, $"action {number} is at {RecordVideo.Number(Math.Min(at, 9_999), 1)} s, and a clip is at most {(int)Longest} s long");
        var given = SecondsOf(fields, "hold", "duration", "hold_seconds", "seconds", "for");
        What what;
        var usual = TapHold;
        if (KeyNames(fields) is { Count: > 0 } names)
        {
            what = new What.Keys(names);
        }
        else if (Position(fields, "x", "y", ["click", "position", "from"]) is { } from)
        {
            if (ParseCoordinates(JsonArgs.String(fields, "coordinates")) is not { } space)
                return (null, $"action {number}: coordinates must be \"picture\", \"normalized\" or \"screen\"");
            var button = (JsonArgs.String(fields, "button") ?? "left").ToLowerInvariant() switch
            {
                "right" => Button.Right,
                "middle" => Button.Middle,
                _ => Button.Left,
            };
            var start = new Spot(from.X, from.Y, space);
            if (Position(fields, "to_x", "to_y", ["to"]) is { } to)
            {
                what = new What.Drag(start, new Spot(to.X, to.Y, space), button);
                usual = DragSeconds;
            }
            else
            {
                var count = Math.Min(2, Math.Max(1, Amount(fields["clicks"]) ?? 1));
                what = new What.Click(start, button, (int)count);
            }
        }
        else
        {
            return (null, $"action {number} needs a key, or x and y: {Form}");
        }
        var begin = Math.Max(0, at);
        var hold = Math.Min(Math.Max(given ?? usual, 0.03), Longest - begin);
        return (new Item(begin, hold, what), null);
    }

    private static List<string>? KeyNames(JsonObject fields)
    {
        foreach (var name in new[] { "key", "keys", "press" })
        {
            if (!fields.TryGetPropertyValue(name, out var node) || node is null) continue;
            if (node is JsonValue v && v.GetValueKind() == JsonValueKind.String)
            {
                var one = v.GetValue<string>();
                // (A lone space is the space bar, not nothing.)
                return one == " " ? ["space"] : one.Trim().Length == 0 ? null : [one];
            }
            if (node is JsonArray several)
            {
                return several.OfType<JsonValue>().Where(x => x.GetValueKind() == JsonValueKind.String).Select(x => x.GetValue<string>())
                    .Select(s => s == " " ? "space" : s).Where(s => s.Trim().Length > 0).ToList();
            }
        }
        return null;
    }

    /// <summary>A position given as two fields, or as one ({"x":1,"y":2}, [1, 2] or "1,2").</summary>
    private static (double X, double Y)? Position(JsonObject fields, string x, string y, string[] whole)
    {
        static bool OnScreen(double value) => value is >= 0 and < 100_000;
        if (Amount(fields[x]) is { } px && Amount(fields[y]) is { } py && OnScreen(px) && OnScreen(py)) return (px, py);
        foreach (var name in whole)
        {
            var pair = new List<double>();
            switch (fields[name])
            {
                case JsonObject point when Amount(point["x"]) is { } ox && Amount(point["y"]) is { } oy:
                    pair = [ox, oy];
                    break;
                case JsonArray list:
                    pair = list.Select(Amount).OfType<double>().ToList();
                    break;
                case JsonValue text when text.GetValueKind() == JsonValueKind.String:
                    pair = text.GetValue<string>().Split(',').Select(p => Amount(JsonValue.Create(p))).OfType<double>().ToList();
                    break;
            }
            if (pair.Count == 2 && OnScreen(pair[0]) && OnScreen(pair[1])) return (pair[0], pair[1]);
        }
        return null;
    }

    /// <summary>The first of these fields that holds a time, in seconds ("1.5", "1.5s" and 1.5 are the same). A name with _ms after it is
    /// in milliseconds.</summary>
    private static double? SecondsOf(JsonObject fields, params string[] names)
    {
        foreach (var name in names)
        {
            if (Amount(fields[name]) is { } value) return value;
            if (Amount(fields[name + "_ms"]) is { } ms) return ms / 1000;
        }
        return null;
    }

    /// <summary>A number, also when it was written as text.</summary>
    public static double? Amount(JsonNode? value)
    {
        if (value is not JsonValue v) return null;
        if (v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<double>(out var number)) return double.IsFinite(number) ? number : null;
        if (v.GetValueKind() != JsonValueKind.String) return null;
        var text = v.GetValue<string>().Trim().ToLowerInvariant();
        if (text.EndsWith("ms", StringComparison.Ordinal)
            && double.TryParse(text[..^2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var ms))
            return ms / 1000;
        if (text.EndsWith('s')) text = text[..^1].Trim();
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number) && double.IsFinite(number) ? number : null;
    }

    // MARK: Keys

    /// <summary>One key as it is pressed: its virtual-key code and the modifiers that go down with it. <paramref name="IsModifier"/>:
    /// the key is itself a modifier (Shift held to run).</summary>
    public sealed record Press(ushort Code, bool Ctrl = false, bool Alt = false, bool Shift = false, bool Win = false, bool IsModifier = false);

    /// <summary>What a key name stands for on this keyboard: a combo ("ctrl+s"), or null for a name that isn't a key.</summary>
    public delegate Press? KeyResolver(string name);

    /// <summary>The keys that are modifiers when pressed on their own: VK_CONTROL, VK_SHIFT, VK_MENU (Alt), VK_LWIN. "cmd" is read as
    /// Ctrl, the Windows counterpart of the macOS shortcut.</summary>
    public static Press? Modifier(string name) => name.Trim().ToLowerInvariant() switch
    {
        "cmd" or "command" or "⌘" or "ctrl" or "control" or "⌃" => new Press(0x11, Ctrl: true, IsModifier: true),
        "shift" or "⇧" => new Press(0x10, Shift: true, IsModifier: true),
        "alt" or "option" or "opt" or "⌥" => new Press(0x12, Alt: true, IsModifier: true),
        "win" or "windows" => new Press(0x5B, Win: true, IsModifier: true),
        _ => null,
    };

    /// <summary>The keys a name stands for: one key ("w", "ctrl+s", "shift"), or several held together ("w+d", "shift+w+space").</summary>
    public static (IReadOnlyList<Press>? Presses, string? Problem) Presses(string name, KeyResolver resolve, string? known = null)
    {
        if (Modifier(name) is { } alone) return ([alone], null);
        if (resolve(name) is { } whole) return ([whole], null);
        // "w+d" is no shortcut: two keys at once.
        var parts = name.Split('+');
        if (parts.Length > 1)
        {
            var several = new List<Press>();
            foreach (var part in parts)
            {
                if (Modifier(part) is { } held) several.Add(held);
                else if (resolve(part) is { } key) several.Add(key);
                else
                {
                    several.Clear();
                    break;
                }
            }
            if (several.Count > 0) return (several, null);
        }
        return (null, $"unknown key '{name}'" + (known is null ? "" : $". Known: {known}"));
    }

    // MARK: The timeline

    /// <summary>One thing that happens at one moment. Positions are screen pixels.</summary>
    public abstract record Event
    {
        public sealed record KeyDown(Press Press) : Event;
        public sealed record KeyUp(Press Press) : Event;
        public sealed record MouseMove(double X, double Y) : Event;
        public sealed record MouseDown(double X, double Y, Button Button, int Click) : Event;
        public sealed record MouseDrag(double X, double Y, Button Button) : Event;
        public sealed record MouseUp(double X, double Y, Button Button, int Click) : Event;
    }

    public sealed record Cue(double At, Event Event);

    /// <summary>Where on the screen a position is, or what is wrong with it.</summary>
    public delegate (double X, double Y)? Placer(Spot spot, out string? problem);

    /// <summary>Every event of the script in the order it happens. <paramref name="place"/> says where on the screen a position is.</summary>
    public (IReadOnlyList<Cue>? Cues, string? Problem) Cues(Placer place, KeyResolver resolve, string? known = null)
    {
        var cues = new List<Cue>();
        foreach (var item in Items)
        {
            switch (item.What)
            {
                case What.Keys keys:
                {
                    var pressed = new List<Press>();
                    foreach (var name in keys.Names)
                    {
                        var (presses, problem) = Presses(name, resolve, known);
                        if (presses is null) return (null, problem);
                        pressed.AddRange(presses);
                    }
                    cues.AddRange(pressed.Select(p => new Cue(item.At, new Event.KeyDown(p))));
                    cues.AddRange(Enumerable.Reverse(pressed).Select(p => new Cue(item.End, new Event.KeyUp(p))));
                    break;
                }
                case What.Click click:
                {
                    if (place(click.At, out var problem) is not { } point) return (null, problem);
                    var at = item.At;
                    cues.Add(new Cue(at, new Event.MouseMove(point.X, point.Y)));
                    for (var n = 1; n <= Math.Max(1, click.Count); n++)
                    {
                        at += 0.03;
                        cues.Add(new Cue(at, new Event.MouseDown(point.X, point.Y, click.Button, n)));
                        // (Only the last click of a double click can be held.)
                        at += n == click.Count ? item.Hold : 0.05;
                        cues.Add(new Cue(at, new Event.MouseUp(point.X, point.Y, click.Button, n)));
                    }
                    break;
                }
                case What.Drag drag:
                {
                    if (place(drag.From, out var fromProblem) is not { } start) return (null, fromProblem);
                    if (place(drag.To, out var toProblem) is not { } end) return (null, toProblem);
                    cues.Add(new Cue(item.At, new Event.MouseMove(start.X, start.Y)));
                    cues.Add(new Cue(item.At + 0.03, new Event.MouseDown(start.X, start.Y, drag.Button, 1)));
                    // Sixty moves a second, as a hand's drag arrives.
                    var steps = Math.Max(4, (int)(item.Hold * 60));
                    for (var step = 1; step <= steps; step++)
                    {
                        var part = step / (double)steps;
                        cues.Add(new Cue(item.At + 0.03 + item.Hold * part,
                            new Event.MouseDrag(start.X + (end.X - start.X) * part, start.Y + (end.Y - start.Y) * part, drag.Button)));
                    }
                    cues.Add(new Cue(item.At + 0.05 + item.Hold, new Event.MouseUp(end.X, end.Y, drag.Button, 1)));
                    break;
                }
            }
        }
        // In order of time, and as written where two are at the same moment.
        var ordered = cues.Select((cue, index) => (cue, index)).OrderBy(c => c.cue.At).ThenBy(c => c.index).Select(c => c.cue).ToList();
        return (ordered, null);
    }

    /// <summary>The script as one line for the result: "w held 2 s at 0.5 s, space at 1 s, click (400,300) at 3 s".</summary>
    public string Line => string.Join(", ", Items.Select(item =>
    {
        var at = $"at {RecordVideo.Number(item.At, 1)} s";
        return item.What switch
        {
            What.Keys keys => item.Hold > 0.25
                ? $"{string.Join(" and ", keys.Names)} held {RecordVideo.Number(item.Hold, 1)} s {at}"
                : $"{string.Join(" and ", keys.Names)} {at}",
            What.Click click => $"{(click.Count > 1 ? "double-click" : "click")} ({RecordVideo.Number(click.At.X)},{RecordVideo.Number(click.At.Y)}) {at}",
            What.Drag drag => $"drag ({RecordVideo.Number(drag.From.X)},{RecordVideo.Number(drag.From.Y)}) → ({RecordVideo.Number(drag.To.X)},{RecordVideo.Number(drag.To.Y)}) {at}",
            _ => "",
        };
    }));

    // MARK: Playing it

    /// <summary>What playing the cues came to: why it stopped before the script was over, or null.</summary>
    public sealed record Report(string? Stopped);

    /// <summary>Plays <paramref name="cues"/>, each at its time after the recording began (<paramref name="elapsed"/> says how long ago
    /// that is). <paramref name="inFront"/> is asked before every key and click, and all through a drag: the user may have switched to
    /// another app meanwhile, and what was meant for a game must not be typed into their mail, nor their pointer pulled away. Whatever is
    /// held down when it ends, however it ends, is let go. <paramref name="post"/> sends one event with the modifiers in effect.</summary>
    public static async Task<Report> PlayAsync(IReadOnlyList<Cue> cues, Func<TimeSpan> elapsed, Func<bool> inFront, Func<bool> recording,
                                               Action<Event, Press?> post, CancellationToken cancellationToken)
    {
        var held = new List<Press>();
        (double X, double Y, Button Button)? button = null;
        string? stopped = null;
        var looked = double.NegativeInfinity;
        foreach (var cue in cues)
        {
            var wait = TimeSpan.FromSeconds(cue.At) - elapsed();
            if (wait > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            if (cancellationToken.IsCancellationRequested || !recording()) break;
            var check = cue.Event switch
            {
                Event.KeyUp or Event.MouseUp => false,
                // (A drag moves sixty times a second: ten looks are enough.)
                Event.MouseDrag when elapsed().TotalSeconds - looked < 0.1 => false,
                _ => true,
            };
            if (check)
            {
                looked = elapsed().TotalSeconds;
                if (!inFront())
                {
                    stopped = $"another app came to the front {RecordVideo.Number(Math.Max(0, elapsed().TotalSeconds), 1)} s in, so the rest of the actions weren't played";
                    break;
                }
            }
            switch (cue.Event)
            {
                case Event.KeyDown down: held.Add(down.Press); break;
                case Event.KeyUp up:
                    var index = held.LastIndexOf(up.Press);
                    if (index >= 0) held.RemoveAt(index);
                    break;
                case Event.MouseDown press: button = (press.X, press.Y, press.Button); break;
                case Event.MouseDrag drag: button = (drag.X, drag.Y, drag.Button); break;
                case Event.MouseUp: button = null; break;
            }
            post(cue.Event, Flags(held, cue.Event));
        }
        for (var i = held.Count - 1; i >= 0; i--) post(new Event.KeyUp(held[i]), null);
        if (button is { } down2) post(new Event.MouseUp(down2.X, down2.Y, down2.Button, 1), null);
        return new Report(stopped);
    }

    /// <summary>The modifiers in effect for an event: those of its own key, and those held down on their own (Shift, to run). Null when
    /// none are.</summary>
    public static Press? Flags(IReadOnlyList<Press> held, Event @event)
    {
        bool ctrl = false, alt = false, shift = false, win = false;
        void Add(Press p)
        {
            ctrl |= p.Ctrl;
            alt |= p.Alt;
            shift |= p.Shift;
            win |= p.Win;
        }
        foreach (var press in held.Where(p => p.IsModifier)) Add(press);
        switch (@event)
        {
            case Event.KeyDown down: Add(down.Press); break;
            case Event.KeyUp up when !up.Press.IsModifier: Add(up.Press); break;
        }
        return ctrl || alt || shift || win ? new Press(0, ctrl, alt, shift, win) : null;
    }
}
