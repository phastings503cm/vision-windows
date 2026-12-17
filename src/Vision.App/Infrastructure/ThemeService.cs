using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Infrastructure;

/// <summary>The app's colour theme (Settings › Themes, Ctrl+Alt+T) and light or dark. WPF's Fluent theme (ThemeMode)
/// restyles the standard controls; on top of it this puts the theme's own colours — the canvas every window sits on, the
/// composer, the user's bubbles, the accent and the text on it, the sidebar and the text colour when the theme has them,
/// the editor's and the terminal's ground — and its typeface. They go in one resource dictionary merged last into the
/// application's resources, so every DynamicResource reference to a Fluent brush picks the theme's up and one swap of
/// that dictionary changes the whole app at once. A light or dark theme sets the app's ThemeMode to match; a theme that
/// follows Windows (Vision) uses Settings › General's light or dark. A preview (the quick picker's arrow keys) stands in
/// for the chosen theme without saving anything.</summary>
public sealed partial class ThemeService
{
    public static ThemeService Instance { get; } = new();

    /// <summary>The resources the theme goes into (null: the application's). Tests give their own.</summary>
    private readonly ResourceDictionary? _resources;
    /// <summary>The app's own service: it also sets the application's ThemeMode, the windows' title bars and typeface,
    /// and follows Windows' settings.</summary>
    private readonly bool _live;
    private ResourceDictionary _overrides = new();
    private AppConfig? _config;
    private string _preference = "system";
    private AppTheme _chosen = ThemeCatalog.Default;
    private AppTheme? _preview;
    /// <summary>What was last put in place (theme, light or dark, high contrast, mode), so a repeat does nothing.</summary>
    private string? _applied;
    private bool _dark;
    private bool? _systemDark;

    /// <summary>The theme changed (chosen, previewed, light or dark): views that draw their own colours read them again.</summary>
    public event Action? Changed;

    private ThemeService()
    {
        _live = true;
    }

    /// <summary>A service over <paramref name="resources"/> only (no application, no windows): for the tests.</summary>
    internal ThemeService(ResourceDictionary resources, bool systemIsDark = false)
    {
        _resources = resources;
        _systemDark = systemIsDark;
    }

    /// <summary>The theme the user chose (saved in settings).</summary>
    public AppTheme Chosen => _chosen;

    /// <summary>The theme the app shows now: the one being previewed, else the chosen one.</summary>
    public AppTheme Current => _preview ?? _chosen;

    /// <summary>The theme the quick picker is showing in place of the chosen one (null: none).</summary>
    public AppTheme? Previewing => _preview;

    /// <summary>Settings › General's light or dark: "system", "light" or "dark".</summary>
    public string Preference => _preference;

    /// <summary>Whether the app draws dark now (the current theme's canvas is dark).</summary>
    public bool IsDark => _applied is null ? Current.IsDark(SystemIsDark) : _dark;

    /// <summary>Whether a theme that follows Windows draws dark now: Settings › General's choice, or Windows' own setting.</summary>
    public bool SystemIsDark => _preference switch
    {
        "light" => false,
        "dark" => true,
        _ => _systemDark ??= SystemPrefersDark(),
    };

    /// <summary>The ThemeMode last given to the application (tests read it).</summary>
    internal ThemeMode AppliedMode { get; private set; } = ThemeMode.System;

    /// <summary>The dictionary of theme colours in place now (tests read it).</summary>
    internal ResourceDictionary Overrides => _overrides;

    private ResourceDictionary? Resources => _resources ?? Application.Current?.Resources;

    /// <summary>Follow <paramref name="config"/>'s colour theme and light or dark from now on, and apply them.</summary>
    public void Attach(AppConfig config)
    {
        if (_config is not null) _config.PropertyChanged -= OnConfigChanged;
        _config = config;
        config.PropertyChanged += OnConfigChanged;
        _chosen = ThemeCatalog.Theme(config.ColorTheme);
        _preference = config.Theme;
        if (_live) InstallWindowHooks();
        Refresh();
    }

    /// <summary>"system", "light" or "dark" → light or dark for a theme that follows Windows.</summary>
    public void Apply(string preference)
    {
        _preference = preference;
        Refresh();
    }

    /// <summary>Show <paramref name="theme"/>, with <paramref name="preference"/> as light or dark when it follows Windows.
    /// Nothing is saved (AppConfig.ColorTheme is the saved choice).</summary>
    public void ApplyColorTheme(AppTheme theme, string preference)
    {
        _chosen = theme;
        _preference = preference;
        if (_preview?.Id == theme.Id) _preview = null;
        Refresh();
    }

    /// <summary>Show <paramref name="theme"/> for now in place of the chosen one (the quick picker), or go back to the chosen
    /// one (null). Nothing is saved.</summary>
    public void Preview(AppTheme? theme)
    {
        _preview = theme is null || theme.Id == _chosen.Id ? null : theme;
        Refresh();
    }

    private void OnConfigChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(AppConfig.ColorTheme) or nameof(AppConfig.Theme)) || _config is not { } config) return;
        void Take()
        {
            _chosen = ThemeCatalog.Theme(config.ColorTheme);
            _preference = config.Theme;
            if (_preview?.Id == _chosen.Id) _preview = null;
            Refresh();
        }
        var dispatcher = _live ? Application.Current?.Dispatcher : null;
        if (dispatcher is null || dispatcher.CheckAccess()) Take();
        else dispatcher.BeginInvoke(Take);
    }

    /// <summary>Put the current theme in place (nothing happens when it already is, unless <paramref name="force"/>).</summary>
    private void Refresh(bool force = false)
    {
        var theme = Current;
        var highContrast = _live && SystemParameters.HighContrast;
        var mode = highContrast ? ThemeMode.System : ModeFor(theme, _preference);
        var dark = highContrast ? ThemeCatalog.Luminance(Rgb(SystemColors.WindowColor)) < 0.5 : theme.IsDark(SystemIsDark);
        var key = $"{theme.Id}|{dark}|{highContrast}|{mode.Value}";
        if (!force && key == _applied) return;

        AppliedMode = mode;
        if (_live && Application.Current is { } app && app.ThemeMode != mode) app.ThemeMode = mode;

        var fresh = Build(theme, dark, highContrast, FontFor(theme.Typeface));
        if (Resources is { } resources)
        {
            var merged = resources.MergedDictionaries;
            var index = merged.IndexOf(_overrides);
            // Last, so it wins over the Fluent theme's dictionary and the app's own (Themes/Theme.xaml).
            if (index >= 0 && index == merged.Count - 1)
            {
                merged[index] = fresh;
            }
            else
            {
                if (index >= 0) merged.RemoveAt(index);
                merged.Add(fresh);
            }
        }
        _overrides = fresh;
        _dark = dark;
        _applied = key;
        Changed?.Invoke();
        if (_live) ApplyToWindows();
    }

    private static ThemeMode ModeFor(AppTheme theme, string preference) => theme.Appearance switch
    {
        ThemeAppearance.Light => ThemeMode.Light,
        ThemeAppearance.Dark => ThemeMode.Dark,
        _ => preference switch
        {
            "light" => ThemeMode.Light,
            "dark" => ThemeMode.Dark,
            _ => ThemeMode.System,
        },
    };

    // MARK: - The theme's resources

    /// <summary>Fluent brushes (and the lightweight-styling aliases controls draw with) that take the accent.</summary>
    private static readonly string[] AccentKeys =
    [
        "AccentFillColorDefaultBrush", "AccentTextFillColorPrimaryBrush", "AccentTextFillColorSecondaryBrush",
        "AccentFillColorSelectedTextBackgroundBrush", "AccentButtonBackground", "ToggleSwitchFillOn",
        "CheckBoxCheckBackgroundFillChecked", "CheckBoxCheckBackgroundStrokeChecked", "RadioButtonOuterEllipseCheckedFill",
        "RadioButtonOuterEllipseCheckedStroke", "SliderTrackValueFill", "SliderThumbBackground", "ProgressBarForeground",
        "HyperlinkForeground",
        // Fluent's own names for the rest of what it draws in the accent: selection in text boxes (drawn see-through),
        // focus underlines, list and menu selection pills, toggles and checks in their other states, link buttons.
        "TextControlSelectionHighlightColor", "TextControlBorderBrushFocused", "TextControlElevationBorderFocusedBrush",
        "TextControlFocusedBorderBrush", "ComboBoxBorderBrushFocused", "DatePickerBorderBrushFocused", "DatePickerFocusedBorderBrush",
        "ComboBoxItemPillFillBrush", "ListViewItemPillFillBrush", "NavigationViewSelectionIndicatorForeground",
        "TreeViewItemSelectionIndicatorForeground", "ListBoxItemSelectedBackgroundThemeBrush",
        "ListBoxItemSelectedBackgroundPointerOverThemeBrush", "ListBoxItemSelectedBackgroundPressedThemeBrush",
        "ListBoxItemBackgroundSelectedPressedThemeBrush", "DataGridRowSelectedBackgroundThemeBrush", "ToggleButtonBackgroundChecked",
        "ToggleSwitchStrokeOn", "CheckBoxCheckBackgroundFillIndeterminate", "CheckBoxCheckBackgroundStrokeIndeterminate",
        "CheckBoxCheckBackgroundStrokeCheckedPointerOver", "CheckBoxCheckBackgroundStrokeCheckedPressed",
        "RadioButtonOuterEllipseCheckedStrokePointerOver", "RadioButtonCheckOuterEllipseCheckedStrokePressed",
        "HyperlinkButtonForeground", "ProgressRingForegroundThemeBrush", "SystemFillColorAttentionBrush",
        "CalendarViewSelectedBackground", "CalendarViewSelectedBorderBrush", "CalendarViewTodayBackground",
    ];

    /// <summary>The same, pointed at (90 %).</summary>
    private static readonly string[] AccentHoverKeys =
    [
        "AccentFillColorSecondaryBrush", "AccentButtonBackgroundPointerOver", "ToggleSwitchFillOnPointerOver",
        "CheckBoxCheckBackgroundFillCheckedPointerOver", "RadioButtonOuterEllipseCheckedFillPointerOver",
        "SliderTrackValueFillPointerOver", "SliderThumbBackgroundPointerOver", "HyperlinkForegroundPointerOver",
        "ToggleButtonBackgroundCheckedPointerOver", "ToggleSwitchStrokeOnPointerOver", "CheckBoxCheckBackgroundFillIndeterminatePointerOver",
        "CheckBoxCheckBackgroundStrokeIndeterminatePointerOver", "RadioButtonCheckOuterEllipseCheckedFillPointerOver",
        "HyperlinkButtonForegroundPointerOver",
    ];

    /// <summary>The same, pressed (80 %).</summary>
    private static readonly string[] AccentPressedKeys =
    [
        "AccentFillColorTertiaryBrush", "AccentTextFillColorTertiaryBrush", "AccentButtonBackgroundPressed",
        "ToggleSwitchFillOnPressed", "CheckBoxCheckBackgroundFillCheckedPressed", "RadioButtonOuterEllipseCheckedFillPressed",
        "SliderTrackValueFillPressed", "SliderThumbBackgroundPressed", "HyperlinkForegroundPressed",
        "ToggleButtonBackgroundCheckedPressed", "CheckBoxCheckBackgroundFillIndeterminatePressed",
        "CheckBoxCheckBackgroundStrokeIndeterminatePressed", "RadioButtonCheckOuterEllipseCheckedFillPressed",
        "HyperlinkButtonForegroundPressed",
    ];

    /// <summary>Colour keys for the accent (for brushes that build on them).</summary>
    private static readonly string[] AccentColorKeys =
    [
        "SystemAccentColor", "SystemAccentColorLight1", "SystemAccentColorLight2", "SystemAccentColorLight3",
        "SystemAccentColorDark1", "SystemAccentColorDark2", "SystemAccentColorDark3",
    ];

    /// <summary>Text and glyphs on the accent.</summary>
    private static readonly string[] OnAccentKeys =
    [
        "TextOnAccentFillColorPrimaryBrush", "AccentButtonForeground", "AccentButtonForegroundPointerOver",
        "CheckBoxCheckGlyphForegroundChecked", "RadioButtonCheckGlyphFill", "ToggleSwitchKnobFillOn",
        "TextOnAccentFillColorSelectedTextBrush", "CheckBoxCheckGlyphForeground", "ToggleButtonForegroundChecked",
        "ToggleSwitchKnobFillOnPointerOver", "ToggleSwitchKnobFillOnPressed", "DataGridRowSelectedForegroundThemeBrush",
        "CalendarViewTodayForeground", "ListBoxItemSelectedForegroundThemeBrush",
    ];

    /// <summary>Text, for a theme with a text colour of its own.</summary>
    private static readonly string[] TextKeys =
    [
        "TextFillColorPrimaryBrush", "TextControlForeground", "TextControlForegroundPointerOver", "TextControlForegroundFocused",
        "ButtonForeground", "ButtonForegroundPointerOver", "ComboBoxForeground", "ComboBoxForegroundPointerOver",
        "ComboBoxItemForeground", "MenuFlyoutItemForeground", "MenuItemForeground", "CheckBoxForegroundUnchecked",
        "CheckBoxForegroundChecked", "RadioButtonForeground", "ToggleSwitchContentForeground", "ListBoxItemForeground",
        "ListViewItemForeground", "TreeViewItemForeground", "ExpanderHeaderForeground", "ToolTipForeground",
        // The window's own text colour, which every TextBlock without one of its own inherits, and the rest of Fluent's.
        "WindowForeground", "ContextMenuForeground", "MenuBarForeground", "ComboBoxForegroundFocused", "ComboBoxForegroundPressed",
        "ComboBoxForegroundFocusedPressed", "ComboBoxDropDownForeground", "LabelForeground", "ToggleButtonForeground",
        "RepeatButtonForeground", "CardForeground", "CardForegroundPointerOver", "GroupBoxHeaderForeground", "ToolTipForegroundBrush",
        "ContentDialogForeground", "MessageBoxForeground", "DataGridColumnHeaderForeground", "GridViewColumnHeaderForeground",
        "TabViewForeground", "PageForeground", "FrameForeground",
    ];

    /// <summary>The theme's colours and typeface as resources, light or dark (in high contrast only the app's own names, from
    /// Windows' high-contrast colours: the theme's colours would undo what the user set).</summary>
    internal static ResourceDictionary Build(AppTheme theme, bool dark, bool highContrast, FontFamily font)
    {
        var d = new ResourceDictionary { ["ThemeFontFamily"] = font };
        // Fluent controls that name their font take the theme's too (a Standard theme leaves Fluent's own).
        if (theme.Typeface != ThemeTypeface.Standard) d["ContentControlThemeFontFamily"] = font;
        if (highContrast)
        {
            d["CanvasBrush"] = SystemColors.WindowBrush;
            d["ComposerBrush"] = SystemColors.WindowBrush;
            d["UserBubbleBrush"] = SystemColors.ControlBrush;
            d["EditorBackgroundBrush"] = SystemColors.WindowBrush;
            return d;
        }

        var canvas = Solid(theme.Canvas.Value(dark));
        var raised = Solid(theme.Raised.Value(dark));
        var accent = theme.Accent.Value(dark);
        var onAccent = theme.OnAccent.Value(dark);

        // The app's own names (Themes/Theme.xaml has the defaults; ChatView, the editor and the terminal use them).
        d["CanvasBrush"] = canvas;
        d["ComposerBrush"] = raised;
        d["UserBubbleBrush"] = Solid(theme.UserBubble.Value(dark));
        d["EditorBackgroundBrush"] = Solid(theme.Editor.Value(dark));
        d["AccentBrush"] = Solid(accent);
        d["OnAccentBrush"] = Solid(onAccent);

        // Every window's ground, and the panes that sit a step up from it.
        d["SolidBackgroundFillColorBaseBrush"] = canvas;
        d["SolidBackgroundFillColorTertiaryBrush"] = raised;
        d["SolidBackgroundFillColorQuarternaryBrush"] = raised;
        // The top bar: a veil over the canvas (Fluent's light one is solid white, which would hide a tinted canvas).
        d["LayerFillColorAltBrush"] = Solid(0xFFFFFF, dark ? (byte)0x0D : (byte)0xB3);
        if (theme.Sidebar is { } sidebar)
        {
            var fill = Solid(sidebar.Value(dark));
            d["SidebarBrush"] = fill;
            d["LayerFillColorDefaultBrush"] = fill;
        }

        foreach (var key in AccentKeys) d[key] = Solid(accent);
        foreach (var key in AccentHoverKeys) d[key] = Solid(accent, 0xE6);
        foreach (var key in AccentPressedKeys) d[key] = Solid(accent, 0xCC);
        foreach (var key in AccentColorKeys) d[key] = ToColor(accent);
        foreach (var key in OnAccentKeys) d[key] = Solid(onAccent);
        d["TextOnAccentFillColorSecondaryBrush"] = Solid(onAccent, 0xB3);
        d["AccentButtonForegroundPressed"] = Solid(onAccent, 0xB3);

        if (theme.Text is { } text)
        {
            var value = text.Value(dark);
            foreach (var key in TextKeys) d[key] = Solid(value);
            d["TextFillColorSecondaryBrush"] = Solid(value, 0xC0);
            d["TextFillColorTertiaryBrush"] = Solid(value, 0x8C);
        }
        return d;
    }

    /// <summary>0xRRGGBB (and an alpha) as a frozen brush.</summary>
    internal static SolidColorBrush Solid(uint rgb, byte alpha = 0xFF)
    {
        var brush = new SolidColorBrush(ToColor(rgb, alpha));
        brush.Freeze();
        return brush;
    }

    internal static Color ToColor(uint rgb, byte alpha = 0xFF) =>
        Color.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    private static uint Rgb(Color color) => ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;

    private static bool SystemPrefersDark()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>A theme brush by Fluent key, with a fallback when the theme isn't loaded.</summary>
    public static Brush Brush(string key, Color fallback) =>
        Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);
}
