using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vision.Core;

// MARK: - The browser tools, as models see them
//
// Ported from Vision for macOS (BrowserCatalog.swift), which took them from Ludworks Browser (desktop/src/main/agent/tools.js),
// the user's own browser: the same names, arguments and result shapes, so one vocabulary works whichever browser carries
// them out. Descriptions are kept short: every request carries them.

/// <summary>One browser tool: its name, what it is for, its JSON Schema properties and which of them are required.</summary>
public sealed class BrowserToolDef
{
    public string Name { get; }
    public string Title { get; }
    public string Description { get; }
    /// <summary>The schema's properties. Shared by every chat: read it, never change it.</summary>
    public JsonObject Properties { get; }
    public IReadOnlyList<string> Required { get; }
    public bool ReadOnly { get; }
    public int TimeoutSeconds { get; }
    /// <summary>The OpenAI-shape spec sent to the model (made once: every request carries it).</summary>
    public ToolSpec Spec { get; }

    public BrowserToolDef(string name, string title, string description, JsonObject properties, IReadOnlyList<string>? required = null,
                          bool readOnly = false, int timeoutSeconds = 60)
    {
        Name = name;
        Title = title;
        Description = description;
        Properties = properties;
        Required = required ?? [];
        ReadOnly = readOnly;
        TimeoutSeconds = timeoutSeconds;
        Spec = new ToolSpec(name, description, Schema.ToJsonString());
    }

    /// <summary>The JSON Schema of the arguments (a fresh copy).</summary>
    public JsonObject Schema
    {
        get
        {
            var fields = new JsonObject { ["type"] = "object", ["properties"] = Properties.DeepClone() };
            if (Required.Count > 0) fields["required"] = new JsonArray(Required.Select(r => (JsonNode?)JsonValue.Create(r)).ToArray());
            return fields;
        }
    }
}

/// <summary>An argument the tool can't use: the message says which and why ("tab must be a number.").</summary>
public sealed class BrowserArgError(string message) : Exception(message);

public static class BrowserCatalog
{
    public const string Navigate = "browser_navigate";
    public const string Snapshot = "browser_snapshot";
    public const string Find = "browser_find";
    public const string Read = "browser_read";
    public const string Click = "browser_click";
    public const string Type = "browser_type";
    public const string FillForm = "browser_fill_form";
    public const string SelectOption = "browser_select_option";
    public const string PressKey = "browser_press_key";
    public const string Hover = "browser_hover";
    public const string Scroll = "browser_scroll";
    public const string Drag = "browser_drag";
    public const string Screenshot = "browser_screenshot";
    public const string WaitFor = "browser_wait_for";
    public const string Evaluate = "browser_evaluate";
    public const string Console = "browser_console_messages";
    public const string Network = "browser_network_requests";
    public const string HandleDialog = "browser_handle_dialog";
    public const string FileUpload = "browser_file_upload";
    public const string FillLogin = "browser_fill_login";
    public const string Tabs = "browser_tabs";
    public const string Downloads = "browser_downloads";
    public const string Resize = "browser_resize";
    public const string Batch = "browser_batch";

    // MARK: Schema pieces (each call makes a new node: a JSON node belongs to one parent)

    private static JsonObject Property(string type, string? description = null)
    {
        var fields = new JsonObject { ["type"] = type };
        if (description is not null) fields["description"] = description;
        return fields;
    }

    private static JsonArray Values(IEnumerable<string> values) => new(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());

    private static JsonObject Choice(string description, params string[] values) =>
        new() { ["type"] = "string", ["enum"] = Values(values), ["description"] = description };

    private static JsonObject Strings(string description, string[]? values = null)
    {
        var items = new JsonObject { ["type"] = "string" };
        if (values is not null) items["enum"] = Values(values);
        return new JsonObject { ["type"] = "array", ["items"] = items, ["description"] = description };
    }

    private static JsonObject Tab() => Property("integer", "Tab id (from browser_tabs). Default: your current tab.");
    private static JsonObject Ref() => Property("string", "Element ref from the latest snapshot, e.g. \"e12\".");
    private static JsonObject Snap() => Property("boolean", "Also return an interactive snapshot of the page after the action.");
    private static JsonObject X() => Property("number", "x in pixels of the latest screenshot (instead of ref).");
    private static JsonObject Y() => Property("number", "y in pixels of the latest screenshot (instead of ref).");

    private static JsonObject Props(params (string Key, JsonNode Value)[] entries)
    {
        var properties = new JsonObject();
        foreach (var (key, value) in entries) properties[key] = value;
        return properties;
    }

    private static BrowserToolDef Def(string name, string title, string description, JsonObject properties, string[]? required = null,
                                      bool readOnly = false, int timeout = 60) =>
        new(name, title, description, properties, required, readOnly, timeout);

    // MARK: The tools

    /// <summary>Every tool, most used first (the order Ludworks Browser lists them in).</summary>
    public static IReadOnlyList<BrowserToolDef> All { get; } =
    [
        Def(Navigate, "Open a page",
            "Open a URL in your current tab (one is created on first use), or go back / forward / reload. Waits for the page to load and returns its title, final URL and an interactive snapshot.",
            Props(("url", Property("string", "URL to open (https:// is added when missing), or \"back\", \"forward\", \"reload\".")),
                  ("tab", Tab()),
                  ("new_tab", Property("boolean", "Open in a new tab, which becomes your current tab.")),
                  ("wait", Choice("What to wait for (default load).", "load", "domcontentloaded", "networkidle", "none")),
                  ("snapshot", Property("boolean", "Include the interactive snapshot (default true)."))),
            required: ["url"], timeout: 90),
        Def(Snapshot, "Page snapshot",
            "Accessibility snapshot of the page as an indented list: roles, names, values and states. Elements you can act on carry [ref=eN]. filter=interactive lists only actionable elements (plus headings). Long pages are cut: continue with offset, or narrow with ref.",
            Props(("tab", Tab()),
                  ("filter", Choice("all (default) or interactive.", "all", "interactive")),
                  ("ref", Property("string", "Only this element and what is inside it.")),
                  ("max_chars", Property("integer", "Size limit of the answer (default 12000).")),
                  ("offset", Property("integer", "Start at this line (from the note at the end of a cut snapshot)."))),
            readOnly: true),
        Def(Find, "Find elements",
            "Find elements by what they say or are (words matched against roles, names, values and link URLs; all words must match). Returns their snapshot lines with refs — quicker than a full snapshot on big pages.",
            Props(("query", Property("string", "For example: \"sign in button\", \"email\", \"price\".")),
                  ("tab", Tab()),
                  ("limit", Property("integer", "Maximum matches (default 20)."))),
            required: ["query"], readOnly: true),
        Def(Read, "Read page text",
            "The readable text of the page (the main content first, like reader mode; headings as #, links as [text](url)). Best for articles, docs and search results. Long pages: continue with offset.",
            Props(("tab", Tab()),
                  ("ref", Property("string", "Only the text inside this element.")),
                  ("max_chars", Property("integer", "Size limit (default 20000).")),
                  ("offset", Property("integer", "Character offset to continue from.")),
                  ("links", Property("boolean", "Include link URLs (default true)."))),
            readOnly: true),
        Def(Click, "Click",
            "Click an element by ref (preferred) or at x,y. Scrolls it into view and uses real mouse input. Says what happened: navigation, a new tab, a dialog, a download.",
            Props(("ref", Ref()), ("x", X()), ("y", Y()),
                  ("button", Choice("Default left.", "left", "right", "middle")),
                  ("double", Property("boolean", "Double-click.")),
                  ("modifiers", Strings("Keys held during the click.", ["Alt", "Control", "Meta", "Shift"])),
                  ("force", Property("boolean", "Click even when another element covers it.")),
                  ("tab", Tab()), ("snapshot", Snap()))),
        Def(Type, "Type text",
            "Type text into a field (ref), or into the focused element without a ref. Replaces what the field holds unless clear=false. submit=true presses Enter afterwards. slowly=true types key by key, for pages that react to each keystroke.",
            Props(("ref", Ref()),
                  ("text", Property("string", "The text to type.")),
                  ("clear", Property("boolean", "Replace the current content (default true).")),
                  ("submit", Property("boolean", "Press Enter afterwards.")),
                  ("slowly", Property("boolean", "One key at a time.")),
                  ("tab", Tab()), ("snapshot", Snap())),
            required: ["text"]),
        Def(FillForm, "Fill a form",
            "Fill several fields in one call: text fields and areas, checkboxes and radio buttons (true/false), selects (option label or value), date/number inputs, and file inputs (local file paths).",
            Props(("fields", new JsonObject
                  {
                      ["type"] = "array",
                      ["description"] = "The fields, in order.",
                      ["items"] = new JsonObject
                      {
                          ["type"] = "object",
                          ["properties"] = new JsonObject
                          {
                              ["ref"] = Property("string"),
                              ["value"] = new JsonObject { ["description"] = "Text, true/false, an option, or file path(s)." },
                          },
                          ["required"] = Values(["ref", "value"]),
                      },
                  }),
                  ("tab", Tab()), ("snapshot", Snap())),
            required: ["fields"]),
        Def(SelectOption, "Choose an option",
            "Choose option(s) in a select or listbox by label or value.",
            Props(("ref", Ref()),
                  ("values", Strings("Option labels or values (several for a multi-select).")),
                  ("tab", Tab()), ("snapshot", Snap())),
            required: ["ref", "values"]),
        Def(PressKey, "Press a key",
            "Press a key or shortcut in the page: Enter, Escape, Tab, ArrowDown, PageDown, Backspace, Control+A, Shift+Tab, a character… Focuses ref first when given.",
            Props(("key", Property("string", "Key or chord, e.g. \"Enter\", \"Control+Shift+K\".")),
                  ("ref", Ref()),
                  ("repeat", Property("integer", "Press it this many times (default 1).")),
                  ("tab", Tab()), ("snapshot", Snap())),
            required: ["key"]),
        Def(Hover, "Hover",
            "Move the mouse over an element (ref) or to x,y — opens hover menus and tooltips.",
            Props(("ref", Ref()), ("x", X()), ("y", Y()), ("tab", Tab()), ("snapshot", Snap()))),
        Def(Scroll, "Scroll",
            "Scroll the page — or inside the scrollable element ref — up, down, left or right, or to the top/bottom. With only a ref, scrolls that element into view.",
            Props(("direction", new JsonObject { ["type"] = "string", ["enum"] = Values(["up", "down", "left", "right"]) }),
                  ("amount", Property("number", "Pixels (default: most of the visible height or width).")),
                  ("to", Choice("Jump to the top or bottom.", "top", "bottom")),
                  ("ref", Ref()), ("tab", Tab()), ("snapshot", Snap()))),
        Def(Drag, "Drag and drop",
            "Drag from one element or point to another with real mouse input.",
            Props(("from_ref", Property("string")), ("from_x", Property("number")), ("from_y", Property("number")),
                  ("to_ref", Property("string")), ("to_x", Property("number")), ("to_y", Property("number")),
                  ("tab", Tab()), ("snapshot", Snap()))),
        Def(Screenshot, "Screenshot",
            "Screenshot of what the tab shows (or full_page, or one element). Its pixels are the x/y coordinates other tools take. annotate=true labels the interactive elements with their refs.",
            Props(("tab", Tab()),
                  ("full_page", Property("boolean", "The whole scrollable page.")),
                  ("ref", Property("string", "Only this element.")),
                  ("annotate", Property("boolean", "Draw each interactive element's ref on the image.")),
                  ("format", Choice("Default png (jpeg for full pages).", "png", "jpeg"))),
            readOnly: true),
        Def(WaitFor, "Wait",
            "Wait until text appears or disappears, an element matching a CSS selector shows up, the URL matches, the network goes quiet — or for a number of seconds.",
            Props(("text", Property("string", "Text that must appear.")),
                  ("text_gone", Property("string", "Text that must disappear.")),
                  ("selector", Property("string", "CSS selector of a visible element that must appear.")),
                  ("url", Property("string", "Part of the URL to wait for (or /regex/).")),
                  ("network_idle", Property("boolean", "Wait for no network activity for 500 ms.")),
                  ("time", Property("number", "Seconds to wait (alone or after the conditions).")),
                  ("timeout", Property("number", "Give up after this many seconds (default 15, max 120).")),
                  ("tab", Tab())),
            readOnly: true, timeout: 150),
        Def(Evaluate, "Run JavaScript",
            "Run JavaScript in the page and return its result as JSON: an expression, or a function such as \"() => document.title\" or \"(el) => el.textContent\" (it gets the ref element). Promises are awaited. Prefer the other tools for clicking and typing.",
            Props(("script", Property("string", "Expression or function source.")),
                  ("ref", Property("string", "Element passed to the function.")),
                  ("tab", Tab())),
            required: ["script"]),
        Def(Console, "Console messages",
            "Console messages and uncaught errors of the page, newest last (since your last call unless all=true).",
            Props(("level", Choice("Default all.", "all", "error", "warning")),
                  ("all", Property("boolean", "Everything kept for the tab (last 300), not just new messages.")),
                  ("tab", Tab())),
            readOnly: true),
        Def(Network, "Network requests",
            "Requests the page made: method, URL, status, type and failures (since your last call unless all=true).",
            Props(("filter", Property("string", "Only URLs containing this text.")),
                  ("failed", Property("boolean", "Only failed requests and HTTP errors (status ≥ 400).")),
                  ("all", Property("boolean", "Everything kept for the tab (last 500).")),
                  ("tab", Tab())),
            readOnly: true),
        Def(HandleDialog, "Answer a dialog",
            "Accept or dismiss the JavaScript dialog (alert, confirm, prompt, leave-page) open in the tab.",
            Props(("accept", Property("boolean", "true = OK, false = Cancel.")),
                  ("prompt_text", Property("string", "Text to answer a prompt() with.")),
                  ("tab", Tab())),
            required: ["accept"]),
        Def(FileUpload, "Upload files",
            "Choose local files for a file input (its ref, or the button that opens the file chooser).",
            Props(("ref", Ref()),
                  ("paths", Strings("Absolute paths of the files.")),
                  ("tab", Tab()), ("snapshot", Snap())),
            required: ["ref", "paths"]),
        Def(FillLogin, "Sign in with a saved password",
            "Fill the page's sign-in form with a login saved in the user's Ludworks password vault. The browser fills the username, password and one-time code itself — you never see them. The user is asked first. Then submit the form (e.g. click the sign-in button).",
            Props(("username", Property("string", "Which saved account to use when there are several.")), ("tab", Tab()))),
        Def(Tabs, "Tabs",
            "List your tabs, open one (url), make one your current tab (select), or close one or all of them. action=share asks the user to share the tab they are looking at with you.",
            Props(("action", Choice("Default list.", "list", "new", "select", "close", "close_all", "share")),
                  ("tab", Property("integer", "The tab for select / close.")),
                  ("url", Property("string", "For new: the page to open.")))),
        Def(Downloads, "Downloads",
            "Files your tabs downloaded: name, state, size and where they were saved.",
            new JsonObject(), readOnly: true),
        Def(Resize, "Resize the viewport",
            "Set the size of your window's page area in CSS pixels (to test layouts at phone or desktop widths).",
            Props(("width", Property("integer")), ("height", Property("integer")), ("tab", Tab())),
            required: ["width", "height"]),
        Def(Batch, "Several steps at once",
            "Run several browser tools in order in one call, e.g. fill fields, click, wait, screenshot. Stops at the first error unless continue_on_error=true. Returns every result.",
            Props(("actions", new JsonObject
                  {
                      ["type"] = "array",
                      ["description"] = "Steps: {\"tool\": \"browser_click\", \"args\": {\"ref\": \"e12\"}}.",
                      ["items"] = new JsonObject
                      {
                          ["type"] = "object",
                          ["properties"] = new JsonObject { ["tool"] = Property("string"), ["args"] = Property("object") },
                          ["required"] = Values(["tool"]),
                      },
                  }),
                  ("continue_on_error", Property("boolean"))),
            required: ["actions"], timeout: 300),
    ];

    public static IReadOnlyList<string> Names { get; } = All.Select(d => d.Name).ToList();

    private static readonly IReadOnlyDictionary<string, BrowserToolDef> ByName = All.ToDictionary(d => d.Name, StringComparer.Ordinal);

    public static BrowserToolDef? Get(string name) => ByName.GetValueOrDefault(name);

    public static bool IsBrowserTool(string name) => ByName.ContainsKey(name);

    /// <summary>The tool's name, also for the shorthand without the prefix ("navigate" for browser_navigate); null when
    /// there is no such tool.</summary>
    public static string? Canonical(string? name)
    {
        var trimmed = (name ?? "").Trim();
        if (ByName.ContainsKey(trimmed)) return trimmed;
        return ByName.ContainsKey("browser_" + trimmed) ? "browser_" + trimmed : null;
    }

    // MARK: Arguments

    /// <summary>The arguments converted to the tool's schema. Models differ: some send typed JSON, some send every value
    /// as a string ("3", "true", a JSON array as text). Empty strings mean "not given" and unknown keys are ignored.
    /// Throws <see cref="BrowserArgError"/> for a value the tool can't use.</summary>
    public static BrowserArgs Coerce(string name, JsonObject args)
    {
        var def = Get(name) ?? throw new BrowserArgError($"Unknown tool {name}.");
        // Built in key order, so the object Ludworks Browser is sent reads the same every time.
        var output = new JsonObject();
        foreach (var key in def.Properties.Select(p => p.Key).Order(StringComparer.Ordinal))
        {
            if (!args.TryGetPropertyValue(key, out var value) || IsNull(value)) continue;
            if (value!.GetValueKind() == JsonValueKind.String && value.GetValue<string>().Length == 0) continue;
            output[key] = CoerceValue(value, def.Properties[key] as JsonObject, key);
        }
        foreach (var key in def.Required)
        {
            if (!output.ContainsKey(key)) throw new BrowserArgError($"{key} is required.");
        }
        return new BrowserArgs(output);
    }

    private static bool IsNull(JsonNode? node) => node is null || node.GetValueKind() == JsonValueKind.Null;

    private static string? TypeOf(JsonObject? schema) =>
        schema?["type"] is JsonValue type && type.GetValueKind() == JsonValueKind.String ? type.GetValue<string>() : null;

    private static JsonNode? CoerceValue(JsonNode value, JsonObject? schema, string key)
    {
        var type = TypeOf(schema);
        var kind = value.GetValueKind();
        switch (type)
        {
            case "integer":
            case "number":
            {
                double number;
                if (kind == JsonValueKind.Number)
                {
                    number = NumberOf(value);
                }
                else if (kind == JsonValueKind.String)
                {
                    var trimmed = value.GetValue<string>().Trim();
                    if (trimmed.Length == 0 || !double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out number))
                        throw new BrowserArgError($"{key} must be a number.");
                }
                else
                {
                    throw new BrowserArgError($"{key} must be a number.");
                }
                if (!double.IsFinite(number)) throw new BrowserArgError($"{key} must be a number.");
                if (type == "integer") number = Math.Truncate(number);
                return NumberNode(number);
            }
            case "boolean":
            {
                if (kind is JsonValueKind.True or JsonValueKind.False) return JsonValue.Create(kind == JsonValueKind.True);
                var text = kind switch
                {
                    JsonValueKind.String => value.GetValue<string>(),
                    JsonValueKind.Number => NumberText(NumberOf(value)),
                    _ => value.ToJsonString(),
                };
                return text.Trim().ToLowerInvariant() switch
                {
                    "true" or "1" or "yes" or "on" => JsonValue.Create(true),
                    "false" or "0" or "no" or "off" => JsonValue.Create(false),
                    _ => throw new BrowserArgError($"{key} must be true or false."),
                };
            }
            case "string":
            {
                var text = kind switch
                {
                    JsonValueKind.String => value.GetValue<string>(),
                    JsonValueKind.Number => NumberText(NumberOf(value)),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    _ => throw new BrowserArgError($"{key} must be text."),
                };
                if (schema?["enum"] is JsonArray choices)
                {
                    var names = choices.Where(c => c?.GetValueKind() == JsonValueKind.String).Select(c => c!.GetValue<string>()).ToList();
                    var trimmed = text.Trim();
                    var hit = names.FirstOrDefault(c => string.Equals(c, trimmed, StringComparison.OrdinalIgnoreCase))
                              ?? throw new BrowserArgError($"{key} must be one of: {string.Join(", ", names)}.");
                    return JsonValue.Create(hit);
                }
                return JsonValue.Create(text);
            }
            case "array":
                return CoerceArray(value, schema, key);
            case "object":
                return kind switch
                {
                    JsonValueKind.Object => value.DeepClone(),
                    JsonValueKind.String => ParseObject(value.GetValue<string>(), key),
                    _ => throw new BrowserArgError($"{key} must be an object."),
                };
            default:
                return value.DeepClone();
        }
    }

    private static JsonArray CoerceArray(JsonNode value, JsonObject? schema, string key)
    {
        var items = schema?["items"] as JsonObject;
        var itemType = TypeOf(items);
        List<JsonNode?> array;
        switch (value.GetValueKind())
        {
            case JsonValueKind.Array:
                array = ((JsonArray)value).ToList();
                break;
            case JsonValueKind.String:
            {
                var trimmed = value.GetValue<string>().Trim();
                if (trimmed.StartsWith('['))
                {
                    array = ParseJson(trimmed) is JsonArray list ? list.ToList() : throw new BrowserArgError($"{key} must be a JSON array.");
                }
                else if (itemType == "string")
                {
                    // Shorthand: "a,b" or a single value. Modifiers may be written "Control+Shift".
                    char[] separators = items?["enum"] is not null ? [',', '+'] : [','];
                    array = trimmed.Split(separators)
                        .Select(part => part.Trim())
                        .Where(part => part.Length > 0)
                        .Select(part => (JsonNode?)JsonValue.Create(part))
                        .ToList();
                }
                else
                {
                    throw new BrowserArgError($"{key} must be a JSON array.");
                }
                break;
            }
            default:
                array = [value];
                break;
        }
        if (array.Count > 500) throw new BrowserArgError($"{key} has too many items.");
        var output = new JsonArray();
        for (var index = 0; index < array.Count; index++)
        {
            var item = array[index];
            var itemKey = $"{key}[{index}]";
            if (itemType == "string")
            {
                if (IsNull(item)) throw new BrowserArgError($"{itemKey} must be text.");
                output.Add(CoerceValue(item!, items, itemKey));
            }
            else if (itemType == "object")
            {
                var fields = item?.GetValueKind() switch
                {
                    JsonValueKind.Object => (JsonObject)item!.DeepClone(),
                    JsonValueKind.String => ParseObject(item!.GetValue<string>(), itemKey),
                    _ => throw new BrowserArgError($"{itemKey} must be an object."),
                };
                if (items?["required"] is JsonArray required)
                {
                    foreach (var name in required.Where(n => n?.GetValueKind() == JsonValueKind.String).Select(n => n!.GetValue<string>()))
                    {
                        var given = fields[name];
                        if (IsNull(given) || (given!.GetValueKind() == JsonValueKind.String && given.GetValue<string>().Length == 0))
                            throw new BrowserArgError($"{itemKey}.{name} is required.");
                    }
                }
                output.Add(fields);
            }
            else
            {
                output.Add(item?.DeepClone());
            }
        }
        return output;
    }

    private static JsonObject ParseObject(string text, string key) =>
        ParseJson(text) as JsonObject ?? throw new BrowserArgError($"{key} must be a JSON object.");

    /// <summary>JSON text as a node; null when it isn't JSON.</summary>
    internal static JsonNode? ParseJson(string text)
    {
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A JSON number as a double, however the node holds it.</summary>
    internal static double NumberOf(JsonNode value) =>
        double.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : double.NaN;

    /// <summary>A whole number as an integer node (it serializes as 3, not 3.0), anything else as a double.</summary>
    private static JsonValue NumberNode(double value) =>
        Math.Truncate(value) == value && Math.Abs(value) < 1e15 ? JsonValue.Create((long)value) : JsonValue.Create(value);

    /// <summary>A number as JSON writes it: 3, 2.5.</summary>
    internal static string NumberText(double value) =>
        Math.Round(value) == value && Math.Abs(value) < 1e15
            ? ((long)value).ToString(CultureInfo.InvariantCulture)
            : value.ToString("R", CultureInfo.InvariantCulture);
}

/// <summary>Coerced arguments of one call (see <see cref="BrowserCatalog.Coerce"/>), with typed readers.</summary>
public sealed class BrowserArgs
{
    private readonly JsonObject _values;

    public BrowserArgs(JsonObject? values = null) => _values = values ?? new JsonObject();

    public JsonNode? this[string key] => _values[key];

    public string? Str(string key) => _values[key] is { } node && node.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : null;

    public bool? Bool(string key) => _values[key]?.GetValueKind() switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    public bool Flag(string key) => Bool(key) == true;

    public double? Num(string key) => _values[key] is { } node && node.GetValueKind() == JsonValueKind.Number ? BrowserCatalog.NumberOf(node) : null;

    /// <summary>A whole number, cut toward zero and kept within ±10¹²; null when not given.</summary>
    public long? Int(string key)
    {
        if (Num(key) is not { } value || !double.IsFinite(value)) return null;
        return (long)Math.Clamp(Math.Truncate(value), -1e12, 1e12);
    }

    public IReadOnlyList<string> Strings(string key) =>
        _values[key] is JsonArray list
            ? list.Select(n => n?.GetValueKind() == JsonValueKind.String ? n.GetValue<string>() : n?.ToJsonString() ?? "null").ToList()
            : [];

    /// <summary>The arguments as one JSON object (what Ludworks Browser is sent): a copy.</summary>
    public JsonObject Json => (JsonObject)_values.DeepClone();
}
