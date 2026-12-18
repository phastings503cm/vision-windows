namespace Vision.Core;

// MARK: - Colour themes
//
// The same fifteen themes, with the same ids and colours, as Vision for macOS: a chat's look is chosen by id
// (settings.json "colorTheme"), so a theme picked on one platform means the same theme on the other.

/// <summary>Whether a theme follows Windows' light or dark setting, or always looks the same.</summary>
public enum ThemeAppearance { System, Light, Dark }

/// <summary>The typeface the chat's text takes in a theme (code stays monospaced in every theme).</summary>
public enum ThemeTypeface { Standard, Rounded, Monospaced, Serif }

/// <summary>How far from a plain tool a theme goes, 1 (calm) to 5 (unhinged).</summary>
public enum ThemeWildness { Calm = 1, Mellow, Bold, Wild, Unhinged }

/// <summary>The words for a level of wildness, as Settings › Themes and the quick picker show them.</summary>
public static class ThemeWildnessText
{
    public static string Label(this ThemeWildness level) => level switch
    {
        ThemeWildness.Calm => "Calm",
        ThemeWildness.Mellow => "Mellow",
        ThemeWildness.Bold => "Bold",
        ThemeWildness.Wild => "Wild",
        _ => "Unhinged",
    };

    public static string Blurb(this ThemeWildness level) => level switch
    {
        ThemeWildness.Calm => "Quiet colours for long days of work.",
        ThemeWildness.Mellow => "A little character, still easy on the eyes.",
        ThemeWildness.Bold => "Strong colour with real contrast.",
        ThemeWildness.Wild => "Loud palettes, tinted text, softer type.",
        _ => "Everything changes. Not for screen-sharing with your manager.",
    };

    /// <summary>Every level, calmest first.</summary>
    public static IReadOnlyList<ThemeWildness> All { get; } =
        [ThemeWildness.Calm, ThemeWildness.Mellow, ThemeWildness.Bold, ThemeWildness.Wild, ThemeWildness.Unhinged];
}

/// <summary>A colour for light and for dark, each 0xRRGGBB. Fixed-appearance themes use the same value twice.</summary>
public readonly record struct ThemeSwatch(uint Light, uint Dark)
{
    public ThemeSwatch(uint both) : this(both, both)
    {
    }

    public uint Value(bool dark) => dark ? Dark : Light;
}

/// <summary>One colour theme for the app: the canvas the chat sits on, the composer card, the user's bubbles, the accent,
/// the editor's ground, and — for the louder ones — the sidebar, the text colour and the typeface. A theme that follows
/// the system (<see cref="ThemeAppearance.System"/>) has a light and a dark value for each colour; the others look the
/// same whatever Windows is set to, and set the app's light or dark to match.</summary>
public sealed record AppTheme
{
    public AppTheme(string id, string name, string blurb, ThemeWildness wildness, ThemeAppearance appearance,
                    ThemeSwatch canvas, ThemeSwatch raised, ThemeSwatch userBubble, ThemeSwatch accent, ThemeSwatch editor,
                    ThemeSwatch? onAccent = null, ThemeSwatch? sidebar = null, ThemeSwatch? text = null,
                    ThemeTypeface typeface = ThemeTypeface.Standard)
    {
        Id = id;
        Name = name;
        Blurb = blurb;
        Wildness = wildness;
        Appearance = appearance;
        Canvas = canvas;
        Raised = raised;
        UserBubble = userBubble;
        Accent = accent;
        OnAccent = onAccent ?? new ThemeSwatch(0xFFFFFF);
        Editor = editor;
        Sidebar = sidebar;
        Text = text;
        Typeface = typeface;
    }

    public string Id { get; }
    public string Name { get; }
    public string Blurb { get; }
    public ThemeWildness Wildness { get; }
    public ThemeAppearance Appearance { get; }
    /// <summary>The chat's background, and every window's.</summary>
    public ThemeSwatch Canvas { get; }
    /// <summary>The composer card (a step up from the canvas).</summary>
    public ThemeSwatch Raised { get; }
    /// <summary>The user's messages.</summary>
    public ThemeSwatch UserBubble { get; }
    /// <summary>The send button, links, selections and the controls' tint.</summary>
    public ThemeSwatch Accent { get; }
    /// <summary>Text and glyphs drawn on the accent (the send button's arrow, an accent button's label).</summary>
    public ThemeSwatch OnAccent { get; }
    /// <summary>The code editor's and the terminal's ground.</summary>
    public ThemeSwatch Editor { get; }
    /// <summary>The sidebar's fill; null keeps Windows' own.</summary>
    public ThemeSwatch? Sidebar { get; }
    /// <summary>The text colour; null keeps Windows' own.</summary>
    public ThemeSwatch? Text { get; }
    public ThemeTypeface Typeface { get; }

    /// <summary>Whether the theme draws dark when Windows (or the app's own light/dark choice) is dark.</summary>
    public bool IsDark(bool systemIsDark) => Appearance switch
    {
        ThemeAppearance.Light => false,
        ThemeAppearance.Dark => true,
        _ => systemIsDark,
    };
}

/// <summary>The themes the app ships, calmest first.</summary>
public static class ThemeCatalog
{
    public const string DefaultId = "vision";

    public static AppTheme Default => All[0];

    /// <summary>The theme with this id, or the default for an unknown one (a theme renamed or removed since it was chosen).</summary>
    public static AppTheme Theme(string? id) => All.FirstOrDefault(t => t.Id == id) ?? Default;

    /// <summary>The themes of one level of wildness, in catalog order.</summary>
    public static IReadOnlyList<AppTheme> Themes(ThemeWildness wildness) => All.Where(t => t.Wildness == wildness).ToList();

    /// <summary>Themes whose name, blurb or level matches every word of <paramref name="query"/> (the quick picker's search).</summary>
    public static IReadOnlyList<AppTheme> Search(string? query)
    {
        var words = (query ?? "").ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return All;
        return All.Where(theme =>
        {
            var haystack = $"{theme.Name} {theme.Blurb} {theme.Wildness.Label()}".ToLowerInvariant();
            return words.All(word => haystack.Contains(word, StringComparison.Ordinal));
        }).ToList();
    }

    private static ThemeSwatch S(uint both) => new(both);
    private static ThemeSwatch S(uint light, uint dark) => new(light, dark);

    public static IReadOnlyList<AppTheme> All { get; } =
    [
        // Calm
        new("vision", "Vision", "Warm paper by day, warm charcoal by night. The default.",
            ThemeWildness.Calm, ThemeAppearance.System,
            canvas: S(0xFAF9F5, 0x262624), raised: S(0xFFFFFF, 0x30302E),
            userBubble: S(0xF0EEE6, 0x1F1E1D), accent: S(0xD97757),
            editor: S(0xFFFFFF, 0x1F1E1D)),
        new("paper", "Paper", "Crisp white with a blue accent. Always light.",
            ThemeWildness.Calm, ThemeAppearance.Light,
            canvas: S(0xFFFFFF), raised: S(0xF6F6F4), userBubble: S(0xEDEDEA), accent: S(0x2F6FEB),
            editor: S(0xFFFFFF), text: S(0x1D1D1F)),
        new("graphite", "Graphite", "Neutral cool greys with a soft blue. Always dark.",
            ThemeWildness.Calm, ThemeAppearance.Dark,
            canvas: S(0x1E1F22), raised: S(0x2A2C30), userBubble: S(0x2F3238), accent: S(0x8AB4F8),
            onAccent: S(0x0B1A33), editor: S(0x18191B), sidebar: S(0x1A1B1E)),

        // Mellow
        new("fjord", "Fjord", "Arctic slate and frost blue.",
            ThemeWildness.Mellow, ThemeAppearance.Dark,
            canvas: S(0x2E3440), raised: S(0x3B4252), userBubble: S(0x434C5E), accent: S(0x88C0D0),
            onAccent: S(0x1B2430), editor: S(0x292E39), sidebar: S(0x272C36), text: S(0xECEFF4)),
        new("dune", "Dune", "Sun-bleached sand with a mustard accent.",
            ThemeWildness.Mellow, ThemeAppearance.Light,
            canvas: S(0xFDF6E3), raised: S(0xFFFBEF), userBubble: S(0xEEE8D5), accent: S(0xB58900),
            editor: S(0xFDF6E3), sidebar: S(0xF3EBD3), text: S(0x4A3F2A)),
        new("evergreen", "Evergreen", "A pine forest after dark.",
            ThemeWildness.Mellow, ThemeAppearance.Dark,
            canvas: S(0x1B2620), raised: S(0x24332B), userBubble: S(0x2C3F34), accent: S(0x7FD1A0),
            onAccent: S(0x0B2416), editor: S(0x16201B), sidebar: S(0x17211C), text: S(0xE3EFE6)),

        // Bold
        new("abyss", "Abyss", "Deep-sea navy lit by electric cyan.",
            ThemeWildness.Bold, ThemeAppearance.Dark,
            canvas: S(0x0F1A2B), raised: S(0x17263D), userBubble: S(0x1D3150), accent: S(0x3DD5F3),
            onAccent: S(0x04212A), editor: S(0x0B1422), sidebar: S(0x0C1624), text: S(0xDCE9F7)),
        new("nightshade", "Nightshade", "Vampire purple with a lavender glow.",
            ThemeWildness.Bold, ThemeAppearance.Dark,
            canvas: S(0x282A36), raised: S(0x343746), userBubble: S(0x44475A), accent: S(0xBD93F9),
            onAccent: S(0x1D1030), editor: S(0x21222C), sidebar: S(0x21222C), text: S(0xF8F8F2)),
        new("mint-soda", "Mint Soda", "Fizzy mint, rounded letters.",
            ThemeWildness.Bold, ThemeAppearance.Light,
            canvas: S(0xEFFBF5), raised: S(0xFFFFFF), userBubble: S(0xCFF5E3), accent: S(0x00A67E),
            editor: S(0xF6FEFA), sidebar: S(0xE0F7EC), text: S(0x113B2E), typeface: ThemeTypeface.Rounded),

        // Wild
        new("ember", "Ember", "Glowing coals: rust, smoke and flame orange.",
            ThemeWildness.Wild, ThemeAppearance.Dark,
            canvas: S(0x1C1210), raised: S(0x2A1A16), userBubble: S(0x3A211A), accent: S(0xFF6B35),
            editor: S(0x160D0B), sidebar: S(0x160E0C), text: S(0xFBE3D6)),
        new("bubblegum", "Bubblegum", "Hot pink everything. Pop!",
            ThemeWildness.Wild, ThemeAppearance.Light,
            canvas: S(0xFFE4F1), raised: S(0xFFF2F8), userBubble: S(0xFFC2E0), accent: S(0xFF1493),
            editor: S(0xFFF0F7), sidebar: S(0xFFD6EA), text: S(0x5B0A3A), typeface: ThemeTypeface.Rounded),
        new("neon-sunset", "Neon Sunset", "A synth-soaked drive at dusk.",
            ThemeWildness.Wild, ThemeAppearance.Dark,
            canvas: S(0x241734), raised: S(0x2F1F45), userBubble: S(0x3E2760), accent: S(0xFF2E97),
            editor: S(0x1C1129), sidebar: S(0x1A0F27), text: S(0xF9D9FF)),

        // Unhinged
        new("phosphor", "Phosphor", "A green-screen terminal from 1983. Everything is monospaced.",
            ThemeWildness.Unhinged, ThemeAppearance.Dark,
            canvas: S(0x050A05), raised: S(0x0B160B), userBubble: S(0x0F2410), accent: S(0x33FF66),
            onAccent: S(0x002B0D), editor: S(0x030703), sidebar: S(0x040904), text: S(0x7CFF9B),
            typeface: ThemeTypeface.Monospaced),
        new("acid", "Acid", "Ultraviolet and radioactive lime.",
            ThemeWildness.Unhinged, ThemeAppearance.Dark,
            canvas: S(0x14001F), raised: S(0x22003A), userBubble: S(0x3A005E), accent: S(0xC6FF00),
            onAccent: S(0x1A0026), editor: S(0x0E0016), sidebar: S(0x1B0030), text: S(0xE6FF7A),
            typeface: ThemeTypeface.Rounded),
        new("vapor", "Vapor", "Mall fountains, marble busts and pink serif type.",
            ThemeWildness.Unhinged, ThemeAppearance.Dark,
            canvas: S(0x2B1B4A), raised: S(0x3A2563), userBubble: S(0x4B2F7A), accent: S(0x00F0FF),
            onAccent: S(0x1B0F33), editor: S(0x231540), sidebar: S(0x22143D), text: S(0xFFB3E6),
            typeface: ThemeTypeface.Serif),
    ];

    // MARK: Contrast (WCAG), for the tests and the picker

    /// <summary>The contrast ratio between two 0xRRGGBB colours, 1 to 21.</summary>
    public static double Contrast(uint a, uint b)
    {
        var (la, lb) = (Luminance(a), Luminance(b));
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    /// <summary>The relative luminance of a 0xRRGGBB colour (sRGB), 0 to 1.</summary>
    public static double Luminance(uint hex)
    {
        double Channel(int shift)
        {
            var c = ((hex >> shift) & 0xFF) / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(16) + 0.7152 * Channel(8) + 0.0722 * Channel(0);
    }
}
