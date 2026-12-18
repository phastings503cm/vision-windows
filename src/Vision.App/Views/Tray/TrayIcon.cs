using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vision.App.Infrastructure;

namespace Vision.App.Views.Tray;

/// <summary>One item of the tray icon's right-click menu (null text: a separator).</summary>
public sealed record TrayMenuItem(string? Text, Action? Run = null, bool Enabled = true, bool IsDefault = false)
{
    public static TrayMenuItem Separator { get; } = new(Text: null);
}

/// <summary>The app's icon in the notification area: Shell_NotifyIcon over a hidden window of its own, which also hears the
/// global hotkey. A left click (or Enter on the icon) raises <see cref="Selected"/>; a right click (or the menu key) raises
/// <see cref="MenuRequested"/>, which shows a native menu with <see cref="ShowMenu"/>. The icon comes back when Explorer
/// restarts, at the new size when the display scaling changes. While anything works it carries a dot in the accent colour
/// (<see cref="SetWorking"/>), as Vision for macOS's menu-bar brain fills in.
///
/// Shell_NotifyIcon itself rather than Windows Forms' NotifyIcon: the app stays WPF only (UseWindowsForms would bring a second
/// Application, Button and the like into every file's namespaces), and it gets what NotifyIcon doesn't offer — version 4's
/// keyboard selection and anchor, the icon added again on TaskbarCreated at the new size, notifications that keep quiet in focus
/// time, and the hotkey on the same window. <see cref="Dispose"/> takes the icon out; <see cref="RemoveFromShell"/> does so from
/// any thread, so a crash leaves no ghost icon.</summary>
public sealed class TrayIcon : IDisposable
{
    private const int IconId = 1;
    private const int CallbackMessage = WmUser + 0x56;
    private const int WmUser = 0x0400;
    private const int WmHotKey = 0x0312;
    private const int WmContextMenu = 0x007B;
    private const int WmNull = 0x0000;
    private const int NinSelect = WmUser;
    private const int NinKeySelect = WmUser + 1;
    private const int NimAdd = 0, NimModify = 1, NimDelete = 2, NimSetVersion = 4;
    private const int NifMessage = 0x1, NifIcon = 0x2, NifTip = 0x4, NifInfo = 0x10, NifShowTip = 0x80;
    private const int NotifyIconVersion4 = 4;
    private const int NiifInfo = 0x1, NiifRespectQuietTime = 0x80;

    private readonly HwndSource _window;
    /// <summary>The window's handle, kept for <see cref="RemoveFromShell"/> (which may run off the UI thread).</summary>
    private readonly IntPtr _handle;
    private readonly int _taskbarCreated;
    private IntPtr _icon;
    private bool _ownsIcon;
    /// <summary>The app's icon with the working dot, made the first time it is needed (and again at a new size).</summary>
    private IntPtr _workingIcon;
    private bool _working;
    private string _tip;
    private bool _added;
    private DateTime _lastSelect = DateTime.MinValue;
    private readonly Dictionary<int, Action> _hotkeys = [];

    /// <summary>Left click or Enter on the icon, with the icon's position on screen (physical pixels).</summary>
    public event Action<int, int>? Selected;
    /// <summary>Right click or the menu key on the icon, with where to show the menu.</summary>
    public event Action<int, int>? MenuRequested;

    public TrayIcon(string tip)
    {
        _tip = Clip(tip, 127);
        // A top-level window that is never shown (a message-only one doesn't hear Explorer say the taskbar is back).
        _window = new HwndSource(new HwndSourceParameters("Vision notification icon")
        {
            WindowStyle = 0,
            ExtendedWindowStyle = 0x80, // WS_EX_TOOLWINDOW: never on the taskbar or in Alt+Tab
            Width = 0,
            Height = 0,
        });
        _window.AddHook(WndProc);
        _handle = _window.Handle;
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        (_icon, _ownsIcon) = LoadAppIcon();
        Add();
    }

    /// <summary>The window that owns the icon: what has to be in front for a menu or the launcher to take the focus.</summary>
    public IntPtr Handle => _window.Handle;

    /// <summary>The icon is in the notification area (Explorer may not be running).</summary>
    public bool IsShown => _added;

    public void SetTip(string tip)
    {
        tip = Clip(tip, 127);
        if (tip == _tip) return;
        _tip = tip;
        if (!_added) return;
        var data = Data(NifTip | NifShowTip);
        Shell_NotifyIcon(NimModify, ref data);
    }

    /// <summary>Whether anything works: the icon then carries a dot in the accent colour (Vision for macOS's filled brain).</summary>
    public void SetWorking(bool working)
    {
        if (working == _working) return;
        _working = working;
        if (!_added) return;
        var data = Data(NifIcon);
        Shell_NotifyIcon(NimModify, ref data);
    }

    /// <summary>The icon shown now: the working one while anything works (when it could be made).</summary>
    private IntPtr ShownIcon
    {
        get
        {
            if (!_working) return _icon;
            if (_workingIcon == IntPtr.Zero) _workingIcon = WorkingIcon(_icon);
            return _workingIcon != IntPtr.Zero ? _workingIcon : _icon;
        }
    }

    /// <summary>The app's icon with a dot in the accent colour in its bottom-right corner, at the notification area's size; zero when
    /// it can't be made (the plain icon is shown then).</summary>
    private static IntPtr WorkingIcon(IntPtr appIcon)
    {
        if (appIcon == IntPtr.Zero) return IntPtr.Zero;
        IntPtr color = IntPtr.Zero, mask = IntPtr.Zero;
        try
        {
            var size = Math.Max(16, GetSystemMetrics(SmCxSmIcon));
            var source = Imaging.CreateBitmapSourceFromHIcon(appIcon, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(size, size));
            var accent = ThemeService.Brush("AccentFillColorDefaultBrush", Color.FromRgb(0x00, 0x78, 0xD4)) is SolidColorBrush brush
                ? brush.Color
                : Color.FromRgb(0x00, 0x78, 0xD4);
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                context.DrawImage(source, new Rect(0, 0, size, size));
                var radius = size * 0.22;
                var centre = new Point(size - radius - 0.5, size - radius - 0.5);
                // A light ring keeps the dot apart from the icon under it, on a dark taskbar or a light one.
                context.DrawEllipse(new SolidColorBrush(accent), new Pen(Brushes.White, Math.Max(1, size / 16.0)), centre, radius, radius);
            }
            var rendered = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
            rendered.Render(visual);
            // An icon's colour bitmap has straight alpha.
            var straight = new FormatConvertedBitmap(rendered, PixelFormats.Bgra32, null, 0);
            var stride = size * 4;
            var pixels = new byte[stride * size];
            straight.CopyPixels(pixels, stride, 0);
            color = CreateBitmap(size, size, 1, 32, pixels);
            mask = CreateBitmap(size, size, 1, 1, new byte[((size + 15) / 16) * 2 * size]);
            if (color == IntPtr.Zero || mask == IntPtr.Zero) return IntPtr.Zero;
            var info = new IconInfo { IsIcon = true, Mask = mask, Color = color };
            return CreateIconIndirect(ref info);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or COMException or ExternalException
                                       or DllNotFoundException or EntryPointNotFoundException)
        {
            return IntPtr.Zero;
        }
        finally
        {
            // The icon keeps copies of both.
            if (color != IntPtr.Zero) DeleteObject(color);
            if (mask != IntPtr.Zero) DeleteObject(mask);
        }
    }

    /// <summary>Take the icon out of the notification area now, from any thread (a crash, a process exit that skips the rest).</summary>
    public void RemoveFromShell()
    {
        try
        {
            var data = new NotifyIconData
            {
                cbSize = Marshal.SizeOf<NotifyIconData>(),
                hWnd = _handle,
                uID = IconId,
                szTip = "",
                szInfo = "",
                szInfoTitle = "",
            };
            Shell_NotifyIcon(NimDelete, ref data);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Nothing to take out.
        }
    }

    /// <summary>A notification from the icon (Windows shows it as a toast, and keeps it quiet in focus time).</summary>
    public void ShowBalloon(string title, string text)
    {
        if (!_added) return;
        var data = Data(NifInfo);
        data.szInfoTitle = Clip(title, 63);
        data.szInfo = Clip(text, 255);
        data.dwInfoFlags = NiifInfo | NiifRespectQuietTime;
        Shell_NotifyIcon(NimModify, ref data);
    }

    /// <summary>A native menu at (<paramref name="x"/>, <paramref name="y"/>); the chosen item runs after it closes, once this
    /// window's message is over (Quit closes the window, which disposes this one, and a question runs a message loop of its
    /// own).</summary>
    public void ShowMenu(IReadOnlyList<TrayMenuItem> items, int x, int y)
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item.Text is null) AppendMenu(menu, MfSeparator, 0, null);
                else AppendMenu(menu, MfString | (item.Enabled ? 0 : MfGrayed), i + 1, item.Text);
                if (item.IsDefault) SetMenuDefaultItem(menu, i + 1, false);
            }
            // The menu closes when the user clicks elsewhere only if its window is in front (Shell_NotifyIcon's documented rule).
            SetForegroundWindow(Handle);
            var chosen = TrackPopupMenuEx(menu, TpmReturnCmd | TpmRightButton | TpmNoNotify, x, y, Handle, IntPtr.Zero);
            PostMessage(Handle, WmNull, IntPtr.Zero, IntPtr.Zero);
            if (chosen > 0 && chosen <= items.Count && items[chosen - 1] is { Enabled: true, Run: { } run }) _window.Dispatcher.BeginInvoke(run);
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    /// <summary>A key that works from any app, heard by this icon's window. False when another app holds it.</summary>
    public bool RegisterHotkey(int id, uint modifiers, uint key, Action pressed)
    {
        UnregisterHotkey(id);
        if (!RegisterHotKey(Handle, id, modifiers, key)) return false;
        _hotkeys[id] = pressed;
        return true;
    }

    public void UnregisterHotkey(int id)
    {
        if (_hotkeys.Remove(id)) UnregisterHotKey(Handle, id);
    }

    private void Add()
    {
        var data = Data(NifMessage | NifIcon | NifTip | NifShowTip);
        _added = Shell_NotifyIcon(NimAdd, ref data);
        if (!_added) return;
        // Version 4: keyboard selection and the menu key reach the icon too, and the anchor comes with each event.
        data.uVersion = NotifyIconVersion4;
        Shell_NotifyIcon(NimSetVersion, ref data);
    }

    private void Readd()
    {
        var gone = Data(0);
        Shell_NotifyIcon(NimDelete, ref gone);
        _added = false;
        var (icon, owned) = LoadAppIcon();
        if (_ownsIcon && _icon != IntPtr.Zero) DestroyIcon(_icon);
        (_icon, _ownsIcon) = (icon, owned);
        // The working icon is made again at the new size when it is next needed.
        if (_workingIcon != IntPtr.Zero) DestroyIcon(_workingIcon);
        _workingIcon = IntPtr.Zero;
        Add();
    }

    private NotifyIconData Data(int flags) => new()
    {
        cbSize = Marshal.SizeOf<NotifyIconData>(),
        hWnd = Handle,
        uID = IconId,
        uFlags = flags,
        uCallbackMessage = CallbackMessage,
        hIcon = ShownIcon,
        szTip = _tip,
        szInfo = "",
        szInfoTitle = "",
    };

    private IntPtr WndProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == CallbackMessage)
        {
            var x = (short)(wParam.ToInt64() & 0xFFFF);
            var y = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
            switch ((int)(lParam.ToInt64() & 0xFFFF))
            {
                case NinSelect:
                case NinKeySelect:
                    // Enter on the icon arrives twice.
                    if ((DateTime.UtcNow - _lastSelect).TotalMilliseconds < 300) break;
                    _lastSelect = DateTime.UtcNow;
                    Selected?.Invoke(x, y);
                    break;
                case WmContextMenu:
                    MenuRequested?.Invoke(x, y);
                    break;
            }
            handled = true;
        }
        else if (message == WmHotKey && _hotkeys.TryGetValue(wParam.ToInt32(), out var pressed))
        {
            handled = true;
            pressed();
        }
        else if (message == _taskbarCreated && _taskbarCreated != 0)
        {
            // Explorer restarted (its notification area starts empty), or the display scaling changed (the icon is still there,
            // at the old size): take it out, if it is there, and add it again at the new size.
            Readd();
        }
        return IntPtr.Zero;
    }

    /// <summary>The app's own icon at the notification area's size; Windows' generic one if the executable has none.</summary>
    private static (IntPtr Icon, bool Owned) LoadAppIcon()
    {
        try
        {
            var size = GetSystemMetrics(SmCxSmIcon);
            if (Environment.ProcessPath is { } exe && SHDefExtractIcon(exe, 0, 0, out var icon, IntPtr.Zero, (uint)size) == 0 && icon != IntPtr.Zero)
                return (icon, true);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Fall back to the generic icon.
        }
        return (LoadIcon(IntPtr.Zero, new IntPtr(32512)), false);
    }

    private static string Clip(string text, int limit) => text.Length <= limit ? text : text[..(limit - 1)] + "…";

    public void Dispose()
    {
        foreach (var id in _hotkeys.Keys.ToList()) UnregisterHotkey(id);
        if (_added)
        {
            var data = Data(0);
            Shell_NotifyIcon(NimDelete, ref data);
            _added = false;
        }
        if (_ownsIcon && _icon != IntPtr.Zero) DestroyIcon(_icon);
        _icon = IntPtr.Zero;
        if (_workingIcon != IntPtr.Zero) DestroyIcon(_workingIcon);
        _workingIcon = IntPtr.Zero;
        _window.RemoveHook(WndProc);
        _window.Dispose();
    }

    // MARK: Win32

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        /// <summary>uTimeout / uVersion (a union).</summary>
        public int uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        [MarshalAs(UnmanagedType.Bool)] public bool IsIcon;
        public int HotspotX;
        public int HotspotY;
        public IntPtr Mask;
        public IntPtr Color;
    }

    private const int SmCxSmIcon = 49;
    private const uint MfString = 0x0, MfGrayed = 0x1, MfSeparator = 0x800;
    private const uint TpmRightButton = 0x2, TpmNoNotify = 0x80, TpmReturnCmd = 0x100;

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(int message, ref NotifyIconData data);

    [DllImport("shell32.dll", EntryPoint = "SHDefExtractIconW", CharSet = CharSet.Unicode)]
    private static extern int SHDefExtractIcon(string iconFile, int index, uint flags, out IntPtr large, IntPtr small, uint size);

    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", EntryPoint = "LoadIconW")]
    private static extern IntPtr LoadIcon(IntPtr instance, IntPtr name);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconIndirect(ref IconInfo info);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateBitmap(int width, int height, uint planes, uint bitsPerPixel, byte[] bits);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr gdiObject);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr menu, uint flags, int id, string? text);

    [DllImport("user32.dll")]
    private static extern bool SetMenuDefaultItem(IntPtr menu, int item, bool byPosition);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr window, IntPtr parameters);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr window, int id);
}
