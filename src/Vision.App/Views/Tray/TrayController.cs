using System.Windows.Threading;
using Vision.App.Model;
using Vision.App.Views.Dialogs;
using Vision.Core;

namespace Vision.App.Views.Tray;

/// <summary>Everything that reaches Vision from outside its window: the tray icon (a left click opens the launcher; a right click
/// the menu), the launcher's global hotkey, and <c>vision://</c> links (the Jump List's tasks are links too). They all start
/// agents through <see cref="AppModel.LaunchAgent"/>, in the background. The notification-area icon is Vision for macOS's
/// menu-bar brain: it shows a dot while anything works, and its tooltip says how much works and how many chats need you.</summary>
public sealed class TrayController : IDisposable, ILauncherHost
{
    private const int LauncherHotkeyId = 0x564C; // "VL"
    private const uint ModAlt = 0x1, ModControl = 0x2, ModNoRepeat = 0x4000, VkSpace = 0x20;

    private readonly AppModel _model;
    private readonly ITrayWindow _window;
    private readonly TrayIcon? _icon;
    private readonly DispatcherTimer _tipTimer;
    private TrayLauncherWindow? _launcher;
    /// <summary>A link's question is open: links that come meanwhile are dropped.</summary>
    private bool _askingAboutALink;
    private bool _disposed;

    public static TrayController? Current { get; private set; }

    /// <summary>Ctrl+Alt+Space is registered (it is off, or another app holds it, otherwise).</summary>
    public bool HotkeyRegistered { get; private set; }

    /// <summary>Why Ctrl+Alt+Space doesn't open the launcher though the setting is on; null when it works or is off.</summary>
    public string? HotkeyProblem { get; private set; }

    /// <summary>The icon is in the notification area: closing the window may leave Vision running there.</summary>
    public bool IconShown => _icon?.IsShown == true;

    // The questions and notices it shows, which the app tests answer instead.
    internal Func<int, bool> ConfirmStopAll { get; set; } =
        count => Dialog.ConfirmOnTop(LaunchReplies.StopTitle, LaunchReplies.StopQuestion(count), "Stop All", destructive: true);
    internal Func<int, bool> ConfirmLinkStopAll { get; set; } = LinkConfirmation.AskToStopAll;
    internal Func<AgentLaunchRequest, AgentLaunchPlan, PermissionPreset, bool> ConfirmLinkStart { get; set; } = LinkConfirmation.AskToStart;
    internal Action<string, string> Inform { get; set; } = Dialog.InfoOnTop;

    /// <summary>The launcher, once it has been opened (the self-test reads it).</summary>
    internal TrayLauncherWindow? Launcher => _launcher;

    /// <summary>The last notification the icon showed (or would have, with no icon).</summary>
    internal string? LastNotice { get; private set; }

    /// <summary>Show the tray icon and listen for the hotkey (once, at startup). The icon goes with the window: closing it (rather
    /// than hiding it in the notification area) quits Vision.</summary>
    public static TrayController Install(AppModel model, MainWindow window)
    {
        if (Current is { } existing) return existing;
        var controller = new TrayController(model, window, withIcon: true);
        Current = controller;
        window.Closed += (_, _) => controller.Dispose();
        // Signing out, shutting down, or an installer closing Vision: the window closes for good then, whatever "Keep running in
        // the notification area" says.
        if (System.Windows.Application.Current is { } app) app.SessionEnding += (_, _) => window.NoteSessionEnding();
        return controller;
    }

    /// <param name="withIcon">False: no icon in the notification area (the app tests).</param>
    internal TrayController(AppModel model, ITrayWindow window, bool withIcon)
    {
        _model = model;
        _window = window;
        if (withIcon)
        {
            try
            {
                _icon = new TrayIcon(AppPaths.FolderName);
                _icon.Selected += (_, _) => ToggleLauncher();
                _icon.MenuRequested += ShowMenu;
                // A crash or an exit that skips OnExit mustn't leave a ghost icon behind until the pointer passes over it.
                AppDomain.CurrentDomain.ProcessExit += RemoveIcon;
                AppDomain.CurrentDomain.UnhandledException += RemoveIcon;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or DllNotFoundException or EntryPointNotFoundException)
            {
                // No notification area (Windows Server Core): links and the Jump List still work.
                _icon = null;
            }
        }
        _tipTimer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => RefreshTip(), window.Dispatcher);
        _tipTimer.Start();
        RefreshTip();
        // The setting is on but the key didn't register (another app took it since): say so once, rather than a key that does nothing.
        if (ApplyHotkey() is { } problem) _model.Host.Banner = "Ctrl+Alt+Space doesn't open the launcher this time. " + problem;
    }

    private void RemoveIcon(object? sender, EventArgs e) => _icon?.RemoveFromShell();

    // MARK: The tray icon

    /// <summary>The tooltip ("Vision — 2 agents working · 1 needs you") and the icon's working dot, every two seconds.</summary>
    private void RefreshTip()
    {
        if (_icon is null) return;
        try
        {
            var working = _model.ActiveAgentsNow().Count;
            _icon.SetTip(LaunchReplies.Tooltip(working, _model.Host.AttentionCount));
            _icon.SetWorking(working > 0 || _model.AnythingRunning || _model.Host.QueueRunning);
        }
        catch (InvalidOperationException)
        {
            // The chats changed while they were read: the next tick reads them again.
        }
    }

    private void ToggleLauncher()
    {
        // The click that took the focus from the launcher already closed it: that click means "close", not "open again".
        if (_launcher is { } launcher && (DateTime.UtcNow - launcher.ClosedAt).TotalMilliseconds < 400) return;
        // Still open, so it never had the focus to lose (Windows kept a link's launcher from taking it): bring it forward.
        if (_launcher is { IsVisible: true } open)
        {
            open.Activate();
            return;
        }
        ShowLauncher();
    }

    private void ShowMenu(int x, int y)
    {
        if (_icon is null) return;
        var running = AnythingToStop;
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

    private bool AnythingToStop => _model.AnythingRunning || _model.Host.QueueRunning;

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

    /// <summary>Settings, over the window (it owns the Settings window, so it comes forward first).</summary>
    public void OpenSettings()
    {
        _window.BringToFront();
        _model.ShowSettings();
    }

    /// <summary>The window, with the sidebar's Active Agents list unfolded (vision://agents; Vision for macOS's
    /// showActiveAgentsInSidebar). The list remembers being unfolded.</summary>
    public void ShowAgents()
    {
        _model.Config.SidebarActiveAgentsCollapsed = false;
        _window.ShowActiveAgents();
    }

    /// <summary>Stop everything, after asking: it all stops at once and work in progress is lost. Asked from the tray menu or
    /// the launcher (the user's own click), so Enter may answer it; a link asks the careful way (<see cref="LinkQuestion"/>).</summary>
    public void StopAllAsking() => StopAll(ConfirmStopAll);

    /// <summary>With nothing working it says so; otherwise it asks how <paramref name="ask"/> does, stops everything (the task
    /// lists included) and says how much stopped. Vision for macOS's StopAllAgentsIntent.</summary>
    private void StopAll(Func<int, bool> ask)
    {
        var count = _model.ActiveAgentsNow().Count;
        if (count == 0 && !AnythingToStop)
        {
            Inform("Nothing is working", LaunchReplies.Stopped(0));
            return;
        }
        if (!ask(count)) return;
        _model.StopAll();
        Notify(LaunchReplies.Stopped(count));
        RefreshTip();
    }

    /// <summary>Quit as File › Exit does (it asks first when agents are working, in the window).</summary>
    public void Quit()
    {
        _launcher?.Dismiss();
        _window.QuitVision();
    }

    /// <summary>A notification from the icon (Windows shows it as a toast, quiet in focus time).</summary>
    private void Notify(string text)
    {
        LastNotice = text;
        _icon?.ShowBalloon(AppPaths.FolderName, text);
    }

    /// <summary>The first time closing the window leaves Vision running in the notification area, it says so.</summary>
    public void SayStillRunning() =>
        _icon?.ShowBalloon($"{AppPaths.FolderName} is still running", "It keeps working here. Right-click the icon to quit.");

    // MARK: Links

    /// <summary>A <c>vision://</c> link, from this process's command line or forwarded by a second launch.</summary>
    public void HandleLink(string link)
    {
        // One question at a time: a link that comes while another one's question is open (a question runs its own message loop)
        // is dropped, so a new window can't take the place of the one being read.
        if (_askingAboutALink)
        {
            _model.Host.Banner = $"A vision:// link was ignored: {AppPaths.FolderName} was still asking about the one before it.";
            return;
        }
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
            case VisionLinkCommand.ShowAgents:
                ShowAgents();
                break;
            case VisionLinkCommand.Status:
                ShowStatus();
                break;
            case VisionLinkCommand.StopAll:
                WhileAsking(() => StopAll(ConfirmLinkStopAll));
                break;
            case VisionLinkCommand.OpenLauncher prefill:
                ShowLauncher(prefill);
                break;
            case VisionLinkCommand.StartAgent start:
                StartFromLink(start.Request);
                break;
        }
    }

    private void WhileAsking(Action ask)
    {
        _askingAboutALink = true;
        try
        {
            ask();
        }
        finally
        {
            _askingAboutALink = false;
        }
    }

    /// <summary>A link that starts an agent always asks first, showing the whole task, the kind of chat and where it would run —
    /// and that is what starts, even if the open project changes while the question waits.</summary>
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
        var yes = false;
        WhileAsking(() => yes = ConfirmLinkStart(request, plan, _model.Host.LaunchPreset(plan.Mode)));
        if (!yes) return;
        var outcome = _model.LaunchAgent(request, "Started from a vision:// link.");
        if (outcome is { Started: true, Session: { } session })
        {
            var projectName = session.IsAgent || session.WorkspacePath is null ? null : AgentLaunchRequest.FolderName(session.WorkspacePath);
            Notify(LaunchReplies.Started(request, projectName));
            RefreshTip();
            return;
        }
        // Someone said yes to it: show them why nothing started (in its chat, when one was made).
        _window.BringToFront();
        if (outcome.Session is { } failed) _model.OpenLaunched(failed);
        _model.Host.Banner = outcome.Problem;
    }

    // MARK: The hotkey

    /// <summary>Register or release Ctrl+Alt+Space as the setting says. Returns <see cref="HotkeyProblem"/>: null when it
    /// works (or is off), else why it doesn't.</summary>
    public string? ApplyHotkey()
    {
        HotkeyRegistered = false;
        HotkeyProblem = null;
        if (!_model.Config.LauncherHotkey)
        {
            _icon?.UnregisterHotkey(LauncherHotkeyId);
            return null;
        }
        // The key is heard by the notification icon's window.
        if (_icon is null)
            return HotkeyProblem = $"{AppPaths.FolderName} couldn't add its icon to the notification area, and that is what listens for the key.";
        HotkeyRegistered = _icon.RegisterHotkey(LauncherHotkeyId, ModControl | ModAlt | ModNoRepeat, VkSpace, () =>
        {
            if (_launcher?.IsVisible == true) _launcher.Activate();
            else ShowLauncher();
        });
        if (!HotkeyRegistered)
            HotkeyProblem = $"Another app already uses Ctrl+Alt+Space, so {AppPaths.FolderName} can't. The launcher is still a click on " +
                            $"{AppPaths.FolderName}'s icon in the notification area.";
        return HotkeyProblem;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _tipTimer.Stop();
        _launcher?.CloseForGood();
        if (_icon is not null)
        {
            AppDomain.CurrentDomain.ProcessExit -= RemoveIcon;
            AppDomain.CurrentDomain.UnhandledException -= RemoveIcon;
            _icon.Dispose();
        }
        if (Current == this) Current = null;
    }
}
