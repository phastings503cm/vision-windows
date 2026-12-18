using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.App.Views.Dialogs;

namespace Vision.App.Views;

// MARK: - Run control in the window
//
// Chats that need the user (a permission question, an error nobody has seen) put a count on Vision's taskbar button, and the
// button flashes once when the first one comes up while Vision is in the background — Vision for macOS's Dock badge and bounce.
// And quitting while agents work asks first: Keep Working (the window minimizes and they finish), Quit, or Cancel.

public partial class MainWindow
{
    private void InitRunControl()
    {
        TaskbarItemInfo ??= new TaskbarItemInfo();
        Model.Host.AttentionChanged += OnAttentionChanged;
        // Coming back to the window with a chat open: its error has been seen.
        Activated += (_, _) =>
        {
            if (Model.Host.Selected is { } open) Model.Host.NoteOpened(open);
        };
        // The Active Agents list's "Details…": the background-activity popup.
        if (Sidebar.ActiveAgents is { } panel)
            panel.DetailsRequested += () =>
            {
                if (!ActivityPopup.IsOpen) ToggleActivity();
            };
        ThemeService.Instance.Changed += () => ShowAttention(Model.Host.AttentionCount);
        ShowAttention(Model.Host.AttentionCount);
    }

    private void OnAttentionChanged(int old, int now)
    {
        ShowAttention(now);
        if (AttentionSignal.ShouldFlash(old, now, IsActive)) FlashTaskbarButton();
    }

    /// <summary>The count on the taskbar button (none at 0), and the button's tooltip line.</summary>
    private void ShowAttention(int count)
    {
        if (TaskbarItemInfo is not { } taskbar) return;
        taskbar.Description = AttentionSignal.Description(count);
        taskbar.Overlay = AttentionSignal.Badge(count) is { } badge ? BadgeImage(badge) : null;
    }

    /// <summary>A small round badge with the count, in the caution colour, for the taskbar button's corner.</summary>
    private ImageSource BadgeImage(string text)
    {
        const double size = 16;
        // A brush of its own in the theme's colour: freezing the image freezes what it draws with, and the theme's shared brush
        // must stay as it is (one whose colour follows another resource can't be frozen at all).
        var caution = Color.FromRgb(0xF7, 0x63, 0x0C);
        var fill = new SolidColorBrush(ThemeService.Brush("SystemFillColorCautionBrush", caution) is SolidColorBrush theme ? theme.Color : caution);
        var label = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
            text.Length > 1 ? 8.5 : 10.5, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        var drawing = new DrawingGroup();
        using (var context = drawing.Open())
        {
            context.DrawEllipse(fill, null, new Point(size / 2, size / 2), size / 2, size / 2);
            context.DrawText(label, new Point((size - label.Width) / 2, (size - label.Height) / 2));
        }
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    /// <summary>Flash the taskbar button once; Windows then keeps it lit until the window comes to the front.</summary>
    private void FlashTaskbarButton()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;
        var info = new FlashInfo
        {
            Size = (uint)Marshal.SizeOf<FlashInfo>(),
            Window = handle,
            Flags = FlashTray,
            Count = 1,
            Timeout = 0,
        };
        try
        {
            FlashWindowEx(ref info);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            // The badge still says it.
        }
    }

    private const uint FlashTray = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        public uint Size;
        public IntPtr Window;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FlashInfo info);

    // MARK: Quitting while agents work

    /// <summary>Ask before a quit would cut off chats or background agents that are working: Keep Working minimizes the window
    /// and lets them finish, Quit stops them in the middle (each chat says so at the next launch), Cancel stays. True to quit.
    /// (Logging off, restarting or shutting Windows down never ask: WPF doesn't raise Closing then.)</summary>
    private bool AskBeforeQuitting()
    {
        var (chats, agents) = Model.Host.WorkAtRisk;
        if (QuitGuard.Message(chats, agents) is not { } question) return true;
        // The question comes up over the window (WPF allows no Show or Activate while a window is closing, but a minimized window
        // can be restored: a dialog owned by a minimized window wouldn't be seen).
        try
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        }
        catch (InvalidOperationException)
        {
            // Asked anyway, centred on the screen.
        }
        var choice = Dialog.Ask(question.Title, question.Detail,
            new Dialog.Choice("Keep Working", IsDefault: true),
            new Dialog.Choice("Quit", IsDestructive: true),
            new Dialog.Choice("Cancel", IsCancel: true)) switch
        {
            0 => QuitGuard.Choice.KeepWorking,
            1 => QuitGuard.Choice.Quit,
            _ => QuitGuard.Choice.Cancel,
        };
        if (choice == QuitGuard.Choice.KeepWorking) Dispatcher.BeginInvoke(() => WindowState = WindowState.Minimized);
        return choice == QuitGuard.Choice.Quit;
    }
}
