using System.Windows;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.App.Views.Dialogs;
using Vision.Core;

namespace Vision.App.Views.Tray;

/// <summary>Everything that reaches Vision from outside its window: the tray icon (a left click opens the launcher; a right click
/// the menu), the launcher's global hotkey, and <c>vision://</c> links (the Jump List's tasks are links too). They all start
/// agents through <see cref="AppModel.LaunchAgent"/>, in the background.</summary>
public sealed class TrayController : IDisposable
{
    private const int LauncherHotkeyId = 0x564C; // "VL"
    private const uint ModAlt = 0x1, ModControl = 0x2, ModNoRepeat = 0x4000, VkSpace = 0x20;

    private readonly AppModel _model;
    private readonly MainWindow _window;
    private readonly TrayIcon? _icon;
    private readonly DispatcherTimer _tipTimer;
    private TrayLauncherWindow? _launcher;
    private bool _disposed;

    public static TrayController? Current { get; private set; }

    /// <summary>Ctrl+Alt+Space is registered (it is off, or another app holds it, otherwise).</summary>
    public bool HotkeyRegistered { get; private set; }

    /// <summary>Show the tray icon and listen for the hotkey (once, at startup).</summary>
    public static TrayController Install(AppModel model, MainWindow window) => Current ??= new TrayController(model, window);

    private TrayController(AppModel model, MainWindow window)
    {
        _model = model;
        _window = window;
        try
        {
            _icon = new TrayIcon(AppPaths.FolderName);
            _icon.Selected += (_, _) => ToggleLauncher();
            _icon.MenuRequested += ShowMenu;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or DllNotFoundException or EntryPointNotFoundException)
        {
            // No notification area (Windows Server Core): links and the Jump List still work.
            _icon = null;
        }
        _tipTimer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => RefreshTip(), window.Dispatcher);
        _tipTimer.Start();
        ApplyHotkey();
        // The icon goes with the window: closing it quits Vision.
        window.Closed += (_, _) => Dispose();
    }

    // MARK: The tray icon

    private void RefreshTip()
    {
        if (_icon is null) return;
        try
        {
            _icon.SetTip(LaunchReplies.Tooltip(_model.ActivityNow()));
        }
        catch (InvalidOperationException)
        {
            // The chats changed while they were read: the next tick reads them again.
        }
    }

    private void ToggleLauncher()
    {
        // The click that took the focus from the launcher already closed it: that click means "close", not "open again".
        if (_launcher is { } launcher && (launcher.IsVisible || (DateTime.UtcNow - launcher.ClosedAt).TotalMilliseconds < 400)) return;
        ShowLauncher();
    }

    private void ShowMenu(int x, int y)
    {
        if (_icon is null) return;
        var running = _model.AnythingRunning;
        _icon.ShowMenu(
        [
            new TrayMenuItem("New agent…", () => ShowLauncher(), IsDefault: true),
            new TrayMenuItem($"What is {AppPaths.FolderName} working on", ShowStatus),
            TrayMenuItem.Separator,
            new TrayMenuItem("Stop all agents…", StopAllAsking, Enabled: running),
            TrayMenuItem.Separator,
            new TrayMenuItem($"Open {AppPaths.FolderName}", OpenMain),
            new TrayMenuItem($"Quit {AppPaths.FolderName}", Quit),
        ], x, y);
    }

    // MARK: What the icon, the launcher and links do

    /// <summary>The launcher, with the choices a link or the Jump List made.</summary>
    public void ShowLauncher(VisionLinkCommand.OpenLauncher? prefill = null)
    {
        _launcher ??= new TrayLauncherWindow(_model, this);
        _launcher.Open(prefill);
    }

    /// <summary>"What is Vision working on": the window, with the activity menu open.</summary>
    public void ShowStatus() => _window.ShowActivity();

    public void OpenMain() => _window.BringToFront();

    /// <summary>Stop everything, after asking: it all stops at once and work in progress is lost.</summary>
    public void StopAllAsking()
    {
        var count = LaunchReplies.WorkingChats(_model.ActivityNow()).Count;
        if (count == 0 && !_model.AnythingRunning)
        {
            Dialog.InfoOnTop("Nothing is working", LaunchReplies.Stopped(0));
            return;
        }
        if (!Dialog.ConfirmOnTop("Stop all agents?", LaunchReplies.StopQuestion(count), "Stop All", destructive: true)) return;
        _model.StopAll();
        _icon?.ShowBalloon(AppPaths.FolderName, LaunchReplies.Stopped(count));
    }

    /// <summary>Quit as the window's close button does (it asks first when agents are working, in the window).</summary>
    private void Quit()
    {
        _window.BringToFront();
        _window.Close();
    }

    // MARK: Links

    /// <summary>A <c>vision://</c> link, from this process's command line or forwarded by a second launch.</summary>
    public void HandleLink(string link)
    {
        VisionLinkCommand command;
        try
        {
            command = VisionLink.Parse(link, _model.Config.LiveRecentProjects);
        }
        catch (LaunchInputException error)
        {
            _model.Host.Banner = "A vision:// link couldn't run: " + error.Message;
            _window.BringToFront();
            return;
        }
        switch (command)
        {
            case VisionLinkCommand.Open:
                _window.BringToFront();
                break;
            case VisionLinkCommand.Status:
                ShowStatus();
                break;
            case VisionLinkCommand.StopAll:
                StopAllAsking();
                break;
            case VisionLinkCommand.OpenLauncher prefill:
                ShowLauncher(prefill);
                break;
            case VisionLinkCommand.StartAgent start:
                StartFromLink(start.Request);
                break;
        }
    }

    /// <summary>A link that starts an agent always asks first, showing the whole task and where it would run — and that is where
    /// it runs, even if the open project changes while the question waits.</summary>
    private void StartFromLink(AgentLaunchRequest request)
    {
        // Nothing to ask about until there is a model to run it on.
        if (!_model.Config.IsConfigured)
        {
            _model.Host.Banner = $"A vision:// link asked for an agent, but {AppPaths.FolderName} has no model set up yet — finish setting up first.";
            _window.BringToFront();
            return;
        }
        var plan = AgentLaunchPlan.Make(request, _model.Project, PlainChat.AgentRoot);
        request = request.PinnedTo(plan);
        if (!LinkConfirmation.Ask(request, plan, _model.Host.LaunchPreset(plan.Mode))) return;
        var outcome = _model.LaunchAgent(request, "Started from a vision:// link.");
        if (outcome.Session is { } session)
        {
            var projectName = session.IsAgent || session.WorkspacePath is null ? null : AgentLaunchRequest.FolderName(session.WorkspacePath);
            _icon?.ShowBalloon(AppPaths.FolderName, LaunchReplies.Started(request, projectName));
            return;
        }
        // Someone said yes to it: show them why nothing started.
        _model.Host.Banner = outcome.Problem;
        _window.BringToFront();
    }

    // MARK: The hotkey

    /// <summary>Register or release Ctrl+Alt+Space as the setting says. False when it is on but another app holds the key.</summary>
    public bool ApplyHotkey()
    {
        if (_icon is null) return HotkeyRegistered = false;
        if (!_model.Config.LauncherHotkey)
        {
            _icon.UnregisterHotkey(LauncherHotkeyId);
            HotkeyRegistered = false;
            return true;
        }
        HotkeyRegistered = _icon.RegisterHotkey(LauncherHotkeyId, ModControl | ModAlt | ModNoRepeat, VkSpace, () =>
        {
            if (_launcher?.IsVisible == true) _launcher.Activate();
            else ShowLauncher();
        });
        return HotkeyRegistered;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _tipTimer.Stop();
        _launcher?.CloseForGood();
        _icon?.Dispose();
        if (Current == this) Current = null;
    }
}
