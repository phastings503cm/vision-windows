using System.IO;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Vision.App.Model.Code;
using Vision.Core;
using Microsoft.Win32;

namespace Vision.App.Model;

/// <summary>Which half of the window is showing.</summary>
public enum WorkspaceMode { Chat, Code, Agent, Automations }

/// <summary>Settings pages. (<see cref="Spark"/> is the "Model servers" page: the Spark Swapper boxes.)</summary>
public enum SettingsTab { General, Themes, Models, Spark, Skills, Plugins, Editor, Guardian, ImportExport, ClaudeCode, Mcp, Integrations }

public enum SkillsAction { Generate, Import, NewManual }

/// <summary>Root-level state: the config, the host that drives sessions, the current project
/// folder, and the code-mode workspace.</summary>
public sealed partial class AppModel : ObservableObject
{
    public AppConfig Config { get; }
    public AgentHost Host { get; }
    /// <summary>The DGX Spark's model switcher.</summary>
    public SparkController Spark { get; }
    /// <summary>File tree, open editors, and terminals for the current project.</summary>
    public CodeWorkspace Code { get; }

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsChatMode), nameof(IsCodeMode), nameof(IsAgentMode), nameof(IsAutomationsMode))] private WorkspaceMode _mode;
    /// <summary>The folder both modes operate in.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ProjectName))] private string? _project;
    /// <summary>A newer release is available (shown as a banner until dismissed).</summary>
    [ObservableProperty] private UpdateInfo? _update;
    /// <summary>The plan panel is on screen (the transcript's plan card then shrinks to a line).</summary>
    [ObservableProperty] private bool _planPanelVisible;

    /// <summary>The last connection test of each route (Settings › AI Models shows it as a dot): route id → result.</summary>
    public Dictionary<string, RouteCheck> RouteChecks { get; } = new(StringComparer.Ordinal);

    public sealed record RouteCheck(bool Ok, string Detail, DateTimeOffset At);

    public sealed record UpdateInfo(string Version, string Url);

    /// <summary>Views ask the shell to open windows through these.</summary>
    public event Action<SettingsTab, SkillsAction?>? SettingsRequested;
    public event Action? WizardRequested;
    /// <summary>Open the setup window straight into the Amazon Bedrock guide, on the given page (for an
    /// existing Bedrock route, starting from its sign-in and Region).</summary>
    public event Action<Views.Guide.BedrockPage, ProviderProfile?>? BedrockGuideRequested;
    /// <summary>Open the setup window on "Connect my Spark Swapper" (true: straight to the address-and-login form).</summary>
    public event Action<bool>? SwapperGuideRequested;
    /// <summary>Open the setup window on "Connect a subscription plan" (optionally with a plan already chosen).</summary>
    public event Action<string?>? PlanGuideRequested;
    public event Action? MemoryRequested;
    /// <summary>/rewind, or a turn's "Changes…": the Rewind window for a chat, at a turn and file (null = the newest), asking to
    /// rewind that turn when told to (/rewind n).</summary>
    public event Action<SessionVM, string?, string?, bool>? RewindRequested;
    public event Action? ExternalImportRequested;
    public event Action? MemoriesRequested;
    public event Action? OpenClawImportRequested;
    public event Action<string>? ImageRequested;

    /// <param name="host">The agent host to use (tests pass one with their own files); by default one
    /// over <paramref name="config"/> and <paramref name="log"/>.</param>
    public AppModel(AppConfig config, ConversationLog log, Dispatcher dispatcher, AgentHost? host = null)
    {
        Config = config;
        Host = host ?? new AgentHost(config, log, dispatcher);
        Spark = new SparkController(config, Host);
        Host.Spark = Spark;
        Code = new CodeWorkspace(config, dispatcher);
        _mode = config.LastMode switch
        {
            "code" => WorkspaceMode.Code,
            "agent" => WorkspaceMode.Agent,
            "automations" => WorkspaceMode.Automations,
            _ => WorkspaceMode.Chat,
        };

        // Only the primary model's own box switching holds the chats back (another box may switch freely).
        Host.IsServerSwitching = () => Spark.IsSwitchingFor(Config.Providers.FirstOrDefault(p => p.RouteId == Config.ActiveRoute));
        // A chat waits only for its own model's box: another chat's box switching holds nothing back.
        Host.IsRouteSwitching = route => Spark.IsSwitchingFor(route);
        // Agents that reported while a chat's box was busy switching models are heard as soon as that box is done — whichever
        // box it is (each chat checks its own box again). (Every status poll raises IsSwitching, changed or not, so only the
        // step from switching to not switching counts.)
        var edge = new SwitchEdge();
        Spark.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SparkController.IsSwitching) && edge.Finished(Spark.Boxes.Where(b => b.IsSwitching).Select(b => b.Id)))
                Host.ResumeAfterServerSwitch();
        };
        // It asks the servers before it answers: until then the chat isn't a new one nobody used (AgentHost.NewChats.cs).
        Host.OnSwapCommand = (arg, vm) => Host.AwaitAnswer(vm, Spark.HandleCommandAsync(arg, vm));
        Host.OnRewindCommand = (vm, turnId) => ShowRewind(vm, turnId, null, ask: turnId is not null);
        // The agent's file writes drive the editor's live reload.
        Host.OnFilesChanged = changes => Code.ApplyExternalChanges(changes);
        Code.ImageRequested += path => ImageRequested?.Invoke(path);
        // The open project follows a chat into its first message's worktree; an archived chat's place goes to the next one.
        InitWorktrees();
        // Deleting the chat on screen opens the next one the way a click does (AppModel.Responsiveness.cs).
        InitResponsiveness();
        // New chats nobody used go when they are left, from before the window opens the first prompt box (AppModel.NewChats.cs).
        InitNewChats(ownHost: host is null);

        // Reopen the most recent project so the app comes back where it left off.
        if (config.LiveRecentProjects.FirstOrDefault() is { } recent) OpenProject(recent, activateSession: false);
        // The scheduled prompts start their own chats when their time comes (Automations, Ctrl+3). The self-test renders
        // views against fixed demo data, so its clock never fires anything.
        Host.StartAutomations(tick: Vision.App.SelfTest.Current is null);
        // The local API server (Settings › General), when it is switched on: the primary model on loopback.
        Host.StartApiServer();
        // Voice input and reading aloud (Settings › General › Voice).
        InitVoice(dispatcher);
        // A chat selected where its mode doesn't show it moves to the mode that does (AppModel.OpenAcrossModes.cs).
        InitOpenAcrossModes(dispatcher);
    }

    public bool IsChatMode => Mode == WorkspaceMode.Chat;
    public bool IsCodeMode => Mode == WorkspaceMode.Code;
    public bool IsAgentMode => Mode == WorkspaceMode.Agent;
    public bool IsAutomationsMode => Mode == WorkspaceMode.Automations;
    public string? ProjectName => Project is null ? null : Path.GetFileName(Project.TrimEnd('\\', '/'));
    public SessionVM? SelectedSession => Host.Selected;
    public bool NeedsSetup => !Config.WizardCompleted || !Config.IsConfigured;

    partial void OnModeChanged(WorkspaceMode value)
    {
        Config.LastMode = value switch
        {
            WorkspaceMode.Code => "code",
            WorkspaceMode.Agent => "agent",
            WorkspaceMode.Automations => "automations",
            _ => "chat",
        };
        // Code mode comes on screen at the open project (AppModel.Responsiveness.cs).
        FollowProjectIntoCodeMode(value);
    }

    public void Start()
    {
        // New chats nobody used go from now on, and the leftovers of earlier runs go (AppModel.NewChats.cs).
        StartNewChats();
        StartRunControl();
        StartGuardian();
        // The MCP servers that are on connect now, so their tools are there for the first turn.
        Host.StartMcp();
        Spark.StartMonitoring();
        Host.EnsureContextProbe();
        // A task list interrupted mid-run (crash, restart, quit) resumes by itself; one the user stopped
        // on purpose does not.
        Host.ResumeQueueIfNeeded();
        StartDispatchWatch();
        // After a long sleep, streams that were open are cut and retried at once.
        StartHealth();
    }

    // MARK: - Projects

    /// <summary>Ask for a folder and adopt it.</summary>
    public void ChooseProject()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose the folder the agent should work in",
            Multiselect = false,
        };
        if (Project is not null && Directory.Exists(Project)) dialog.InitialDirectory = Project;
        var owner = Application.Current?.MainWindow;
        if ((owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) == true) OpenProject(dialog.FolderName);
    }

    /// <summary>Adopt a folder as the project: it becomes the agent's working directory, the
    /// permission boundary, and the root of the file tree.</summary>
    /// <param name="remember">Put it in Open Recent (not a chat's worktree folder, which the project only follows).</param>
    public void OpenProject(string path, bool activateSession = true, bool remember = true)
    {
        path = Path.GetFullPath(path);
        if (!Directory.Exists(path))
        {
            Config.ForgetProject(path);
            Host.Banner = $"{path} no longer exists.";
            return;
        }
        Project = path;
        if (remember) Config.TouchProject(path);
        Host.AdoptProject(path);
        // Re-rooted only while code mode is showing: a sidebar click in another mode keeps its terminals and editors
        // (AppModel.Responsiveness.cs).
        if (Mode == WorkspaceMode.Code) Code.Open(path);

        if (!activateSession) return;
        // Return to this project's most recent chat rather than piling up empty ones.
        if (Host.Sessions.FirstOrDefault(s => SamePath(s.WorkspacePath, path)) is { } existing) Select(existing.Id);
        else NewChat();
    }

    public void CloseProject()
    {
        if (!Code.ConfirmCloseAll()) return;
        // A new chat nobody has used belongs to the project: it goes with it, and one without a project takes its place.
        var newHere = NewChatOfTheProjectOnScreen();
        Project = null;
        Host.AdoptProject(null);
        Code.Close();
        if (newHere) NewChat();
    }

    public void ForgetProject(string path)
    {
        Config.ForgetProject(path);
        if (SamePath(Project, path)) CloseProject();
    }

    private static bool SamePath(string? a, string? b) =>
        a is not null && b is not null &&
        string.Equals(a.TrimEnd('\\', '/'), b.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    // MARK: - Sessions

    public void Select(string? id)
    {
        // A chat this mode doesn't list opens in the mode that does, in one step (AppModel.OpenAcrossModes.cs).
        if (OpensElsewhere(id)) return;
        // The chat being left has its last changes written now, not after the delay.
        if (Host.SelectedId is { } previous && previous != id) Host.Log.Flush(previous);
        Host.SelectedId = id;
        if (Host.Selected is not { } session) return;
        // A long chat is read off the UI thread and lands in one change; a short one is there at once.
        Host.HydrateAsync(session);
        // Opened: an error it ended in has been seen.
        Host.NoteOpened(session);
        // The chats opened longest ago let their timelines go (the most recent few keep theirs).
        Host.RememberOpened(session);
        // Make sure the context gauge has a number before the user asks.
        Host.EnsureContextProbe();
        // Following a chat into its project keeps both modes in step. (A chat without a project has none to follow; its
        // scratch folder is not a project.) The chat already on screen chosen again doesn't end a terminal the panes stayed for.
        if (session.WorkspacePath is { } cwd && !SamePath(cwd, Project) && Directory.Exists(cwd) && !FilesStayFor(session, cwd))
            OpenProject(cwd, activateSession: false, remember: Host.WorktreeFor(session.Id) is null);
    }

    /// <param name="emptyBox">Voice input's new chat: a fresh one whose prompt starts empty (what was typed before waits for the
    /// next new chat). Otherwise a new chat of the same kind already on screen is the one (AppModel.NewChats.cs).</param>
    public SessionVM NewChat(bool emptyBox = false)
    {
        if (!emptyBox && ReusableNewChat() is { } open)
        {
            FollowNewCodeChat(open);
            return open;
        }
        // A chat started in Code mode is a Code chat, so it takes that section's preset (which follows the default
        // unless Code mode has been given one of its own).
        var session = Mode == WorkspaceMode.Code
            ? Host.NewSession(NewCodeChatFolder(), Config.PresetFor(PresetSection.Code), select: false)
            : Host.NewSession(Project, select: false);
        // Only a Code mode chat is a code chat (one that Use worktree gives a worktree of its own).
        Host.SetBucket(session, Mode == WorkspaceMode.Code && session.WorkspacePath is not null);
        if (emptyBox) Host.StartWithEmptyBox(session);
        // Selected once it is what it is: the prompt box it opens is the one for its mode and project.
        Host.SelectedId = session.Id;
        // One that starts in the repository rather than the worktree that was open takes Code mode there (AppModel.Worktrees.cs).
        FollowNewCodeChat(session);
        Host.EnsureContextProbe();
        return session;
    }

    /// <summary>A regular chat, with no project folder — even while a project is open.</summary>
    public SessionVM NewPlainChat()
    {
        SwitchModeForChosenChat(WorkspaceMode.Chat);
        // A new one without a project on screen already: that is it.
        if (Host.NewChatOnScreen(null, code: false) is { } open) return open;
        var session = Host.NewSession(null);
        Host.EnsureContextProbe();
        return session;
    }

    /// <summary>Re-read what a restore changed: the chat list, the project, the skills and the memories.</summary>
    public void RefreshAll()
    {
        Host.ReloadAfterRestore();
        OnPropertyChanged(nameof(SelectedSession));
    }

    public void Send(string text, SessionVM session, IReadOnlyList<MessageAttachment>? attachments = null) =>
        Host.Send(text, session.Id, attachments);

    // MARK: - Stopping

    public void StopSelected()
    {
        var hushing = SelectedSession is { Running: true } running ? running.Id : null;
        // A first message waiting on git for its worktree stops too (it comes back to the box once git is done).
        if (SelectedSession is { } session && (session.Running || session.WorktreeSetup is WorktreeSetup.Creating)) Host.StopSession(session.Id);
        // Ctrl+. also silences a reply being read, even with nothing running; the reply a stopped turn cuts short isn't read.
        Voice.SpeechReader.Shared.Stop(hushing);
    }

    public void StopAll() => Host.StopAll();

    /// <summary>App exit: cancel everything without marking the queue as stopped by the user.</summary>
    public void Shutdown()
    {
        _dispatchTimer?.Stop();
        StopHealth();
        ShutdownVoice();
        Host.Shutdown();
    }

    /// <summary>Anything working — a turn, a queue task, or a background agent.</summary>
    public bool AnythingRunning => Host.AnythingRunning;

    /// <summary>Jump to a chat by id (the queue's "Open chat"), in the mode that lists it.</summary>
    public void OpenSession(string id) => Reveal(id);

    // MARK: - Windows

    public void ShowSettings(SettingsTab tab = SettingsTab.General, SkillsAction? action = null) => SettingsRequested?.Invoke(tab, action);
    public void ShowWizard() => WizardRequested?.Invoke();
    public void ShowBedrockGuide(Views.Guide.BedrockPage page = Views.Guide.BedrockPage.Welcome, ProviderProfile? route = null) =>
        BedrockGuideRequested?.Invoke(page, route);
    /// <summary>"Connect my Spark Swapper": paste a connection code (or sign in with an address and login).</summary>
    public void ShowSwapperGuide(bool login = false) => SwapperGuideRequested?.Invoke(login);
    /// <summary>"Connect a subscription plan": GLM, Kimi, Qwen, DeepSeek, OpenAI, Anthropic, Fireworks AI or DigitalOcean.</summary>
    public void ShowPlanGuide(string? plan = null) => PlanGuideRequested?.Invoke(plan);
    public void ShowMemory() => MemoryRequested?.Invoke();
    /// <summary>Open the Rewind window for <paramref name="session"/> (at a turn and file, or its newest).</summary>
    public void ShowRewind(SessionVM session, string? turnId, string? file, bool ask) => RewindRequested?.Invoke(session, turnId, file, ask);
    /// <summary>Open "Bring in Claude Code &amp; Cursor".</summary>
    public void ShowExternalImport() => ExternalImportRequested?.Invoke();
    /// <summary>Open the remembered-notes manager.</summary>
    public void ShowMemories() => MemoriesRequested?.Invoke();
    /// <summary>Open "Bring in from OpenClaw".</summary>
    public void ShowOpenClawImport() => OpenClawImportRequested?.Invoke();
}
