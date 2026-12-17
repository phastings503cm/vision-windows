using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Vision.Core;

namespace Vision.App.Infrastructure;

// MARK: - The theme on every window: title bar, typeface, and following Windows' own settings

public sealed partial class ThemeService
{
    private bool _hooksInstalled;
    private DispatcherTimer? _systemChange;

    /// <summary>Marks a window (or menu, or tooltip) whose font this service set, so a Standard theme can give it back.</summary>
    private static readonly DependencyProperty TypefaceSetProperty =
        DependencyProperty.RegisterAttached("TypefaceSet", typeof(bool), typeof(ThemeService), new PropertyMetadata(false));

    /// <summary>Every window, as it loads, gets the theme's title bar and typeface (dialogs, Settings, the picker…); so do
    /// context menus and tooltips, which aren't inside a window's tree. Windows' light or dark, accent and high-contrast
    /// settings are followed too.</summary>
    private void InstallWindowHooks()
    {
        if (_hooksInstalled) return;
        _hooksInstalled = true;
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((sender, _) =>
        {
            if (sender is not Window window) return;
            ApplyTypeface(window);
            ApplyTitleBar(window);
        }));
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent,
            new RoutedEventHandler((sender, _) => ApplyTypeface((FrameworkElement)sender)));
        EventManager.RegisterClassHandler(typeof(ToolTip), ToolTip.OpenedEvent,
            new RoutedEventHandler((sender, _) => ApplyTypeface((FrameworkElement)sender)));
        try
        {
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += (_, _) =>
                Application.Current?.Dispatcher.BeginInvoke(ScheduleSystemChange);
        }
        catch (Exception)
        {
            // No system events (a service session): Settings' own changes still apply.
        }
    }

    /// <summary>Windows changed light or dark, its accent or high contrast: once WPF's Fluent theme has followed (a moment
    /// later), put the theme back on top of it, light or dark as Windows now is.</summary>
    private void ScheduleSystemChange()
    {
        _systemChange ??= new DispatcherTimer(TimeSpan.FromMilliseconds(350), DispatcherPriority.Background, (_, _) =>
        {
            _systemChange!.Stop();
            _systemDark = null;
            // The Fluent dictionary may have been put back after ours: Refresh puts ours last again.
            var merged = Resources?.MergedDictionaries;
            var buried = merged is not null && merged.IndexOf(_overrides) != merged.Count - 1;
            Refresh(force: buried);
        }, Application.Current.Dispatcher);
        _systemChange.Stop();
        _systemChange.Start();
    }

    private void ApplyToWindows()
    {
        if (Application.Current is not { } app) return;
        foreach (Window window in app.Windows)
        {
            ApplyTypeface(window);
            ApplyTitleBar(window);
        }
    }

    // MARK: Typeface

    /// <summary>The theme's typeface on <paramref name="element"/>: text without a font of its own inherits it, and code keeps
    /// MonoFont, which it sets explicitly. A Standard theme leaves the element's font as WPF would have it.</summary>
    private void ApplyTypeface(FrameworkElement element)
    {
        if (Current.Typeface == ThemeTypeface.Standard)
        {
            if (!(bool)element.GetValue(TypefaceSetProperty)) return;
            element.ClearValue(Control.FontFamilyProperty);
            element.ClearValue(TypefaceSetProperty);
            return;
        }
        element.SetResourceReference(Control.FontFamilyProperty, "ThemeFontFamily");
        element.SetValue(TypefaceSetProperty, true);
    }

    private static FontFamily? _rounded;
    private static FontFamily? _serif;

    /// <summary>The font for a theme's typeface. Windows ships no rounded face, so Rounded takes the first rounded family
    /// installed — one the user added, which has a regular weight for body text, before Office's Arial Rounded MT Bold, which
    /// is bold only — and falls back to Segoe UI Variable Display; Serif is Georgia; Monospaced is the app's code font.</summary>
    public static FontFamily FontFor(ThemeTypeface typeface) => typeface switch
    {
        ThemeTypeface.Rounded => _rounded ??= FontResolver.FirstInstalled(
            ["Nunito", "Varela Round", "Quicksand", "M PLUS Rounded 1c", "Arial Rounded MT Bold", "Segoe UI Variable Display"])
            ?? SystemFonts.MessageFontFamily,
        ThemeTypeface.Serif => _serif ??= FontResolver.FirstInstalled(["Georgia", "Cambria", "Times New Roman"])
            ?? new FontFamily("Georgia, Times New Roman"),
        ThemeTypeface.Monospaced => Application.Current?.TryFindResource("MonoFont") as FontFamily
            ?? new FontFamily("Cascadia Mono, Consolas, Courier New"),
        _ => SystemFonts.MessageFontFamily,
    };

    // MARK: Title bar

    private const int DwmUseImmersiveDarkMode = 20;
    private const int DwmCaptionColor = 35;
    private const int DwmTextColor = 36;
    private const uint DwmColorDefault = 0xFFFFFFFF;

    /// <summary>The window's title bar in the theme: dark when the theme is (Windows 10 20H1 and later), and on Windows 11
    /// the canvas behind the title and the theme's text colour on it. Windows 10 ignores the colours.</summary>
    public static void ApplyTitleBar(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        var service = Instance;
        var dark = service.IsDark ? 1 : 0;
        try
        {
            DwmSetWindowAttribute(handle, DwmUseImmersiveDarkMode, ref dark, sizeof(int));
            var plain = SystemParameters.HighContrast;
            var theme = service.Current;
            var caption = plain ? DwmColorDefault : ColorRef(theme.Canvas.Value(service.IsDark));
            var text = plain || theme.Text is not { } textColor ? DwmColorDefault : ColorRef(textColor.Value(service.IsDark));
            DwmSetWindowAttribute(handle, DwmCaptionColor, ref caption, sizeof(uint));
            DwmSetWindowAttribute(handle, DwmTextColor, ref text, sizeof(uint));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // No DWM: nothing to colour.
        }
    }

    /// <summary>0xRRGGBB as a Win32 COLORREF (0x00BBGGRR).</summary>
    internal static uint ColorRef(uint rgb) => ((rgb & 0xFF) << 16) | (rgb & 0xFF00) | ((rgb >> 16) & 0xFF);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref uint value, int size);
}
