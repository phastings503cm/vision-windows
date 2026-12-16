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
public enum SettingsTab { General, Models, Spark, Skills, Plugins, Editor, Guardian, ImportExport, ClaudeCode, Mcp }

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
        Host.OnSwapCommand = (arg, vm) => _ = Spark.HandleCommandAsync(arg, vm);
        Host.OnRewindCommand = (vm, turnId) => ShowRewind(vm, turnId, null, ask: turnId is not null);
        // The agent's file writes drive the editor's live reload.
        Host.OnFilesChanged = changes => Code.ApplyExternalChanges(changes);
        Code.ImageRequested += path => ImageRequested?.Invoke(path);
        // A chat whose first message made it a worktree: when it is the one on screen, the file tree, editor and terminal
        // follow it there, as they do when a worktree chat is selected — unless that would close something (see FollowChat).
        Host.WorktreeAttached += session =>
        {
            if (Host.SelectedId == session.Id && session.WorkspacePath is { } path) FollowChat(session, path, automatic: true);
        };

        // Reopen the most recent project so the app comes back where it left off.
        if (config.LiveRecentProjects.FirstOrDefault() is { } recent) OpenProject(recent, activateSession: false);
        // The scheduled prompts start their own chats when their time comes (Automations, Ctrl+3). The self-test renders
        // views against fixed demo data, so its clock never fires anything.
        Host.StartAutomations(tick: Vision.App.SelfTest.Current is null);
        // The local API server (Settings › General), when it is switched on: the primary model on loopback.
        Host.StartApiServer();
    }

    public bool IsChatMode => Mode == WorkspaceMode.Chat;
    public bool IsCodeMode => Mode == WorkspaceMode.Code;
    public bool IsAgentMode => Mode == WorkspaceMode.Agent;
    public bool IsAutomationsMode => Mode == WorkspaceMode.Automations;
    public string? ProjectName => Project is null ? null : Path.GetFileName(Project.TrimEnd('\\', '/'));
    public SessionVM? SelectedSession => Host.Selected;
    public bool NeedsSetup => !Config.WizardCompleted || !Config.IsConfigured;

    partial void OnModeChanged(WorkspaceMode value) => Config.LastMode = value switch
    {
        WorkspaceMode.Code => "code",
        WorkspaceMode.Agent => "agent",
        WorkspaceMode.Automations => "automations",
        _ => "chat",
    };

    public void Start()
    {
        StartGuardian();
        // The MCP servers that are on connect now, so their tools are there for the first turn.
        Host.StartMcp();
        Spark.StartMonitoring();
        Host.EnsureContextProbe();
        // A task list interrupted mid-run (crash, restart, quit) resumes by itself; one the user stopped
        // on purpose does not.
        Host.ResumeQueueIfNeeded();
        StartDispatchWatch();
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
    /// <param name="remember">Put it at the top of Recent Projects (the project the next launch opens). Not for a chat's own
    /// worktree, which the panes only follow the chat into (Vision for macOS: <c>openProject(remember: false)</c>).</param>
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
        Code.Open(path);
        // Which repository it is in (git, in the background): the Auto-merge switch and "Use worktree" are the repository's.
        _ = Host.ResolveRepositoryAsync(path);

        if (!activateSession) return;
        // Return to this project's most recent chat rather than piling up empty ones.
        if (Host.Sessions.FirstOrDefault(s => SamePath(s.WorkspacePath, path)) is { } existing) Select(existing.Id);
        else NewChat();
    }

    public void CloseProject()
    {
        if (!Code.ConfirmCloseAll()) return;
        Project = null;
        Host.AdoptProject(null);
        Code.Close();
    }

    public void ForgetProject(string path)
    {
        Config.ForgetProject(path);
        if (SamePath(Project, path)) CloseProject();
    }

    /// <summary>The file tree, editor and terminal follow a chat into its folder (a chat selected, a new one started, one just
    /// moved into its own worktree). Re-rooting them closes every editor and ends every terminal, so unsaved edits are asked
    /// about first (Cancel leaves the panes where they are). A chat's own worktree isn't remembered as a recent project. True
    /// when the panes are on the chat's folder.</summary>
    /// <param name="automatic">Nobody asked for it (the chat's first message has just made its worktree): the panes move only
    /// when nothing would be lost — no unsaved edits and no terminal (a dev server, say) — and otherwise stay, saying so.</param>
    private bool FollowChat(SessionVM session, string folder, bool automatic = false)
    {
        if (SamePath(folder, Project)) return true;
        if (!Directory.Exists(folder)) return false;
        if (automatic && (Code.HasUnsavedChanges || Code.HasTerminals))
        {
            session.Note($"The file tree, editor and terminal stay on {ProjectName ?? "the project"} so your unsaved edits and terminals aren't closed; " +
                         "they open the worktree the next time you select this chat.");
            return false;
        }
        if (!Code.ConfirmCloseAll()) return false;
        OpenProject(folder, activateSession: false, remember: !Host.IsChatWorktree(folder));
        return true;
    }

    private static bool SamePath(string? a, string? b) =>
        a is not null && b is not null &&
        string.Equals(a.TrimEnd('\\', '/'), b.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    // MARK: - Sessions

    public void Select(string? id)
    {
        Host.SelectedId = id;
        if (Host.Selected is not { } session) return;
        Host.Hydrate(session);
        // Make sure the context gauge has a number before the user asks.
        Host.EnsureContextProbe();
        // Following a chat into its project keeps both modes in step. (A chat without a project has none to follow; its
        // scratch folder is not a project.)
        if (session.WorkspacePath is { } cwd) FollowChat(session, cwd);
    }

    public SessionVM NewChat()
    {
        // A chat started in Code mode is a Code chat, so it takes that section's preset (which follows the default
        // unless Code mode has been given one of its own).
        // With "Use worktree" on, one started while another chat's worktree is open starts in the repository itself (and the
        // code panes go back there with it).
        var folder = Mode == WorkspaceMode.Code ? Host.NewCodeChatFolder(Project) : Project;
        if (folder is not null && !SamePath(folder, Project) && Directory.Exists(folder) && Code.ConfirmCloseAll())
            OpenProject(folder, activateSession: false, remember: !Host.IsChatWorktree(folder));
        var session = Mode == WorkspaceMode.Code
            ? Host.NewSession(folder, Config.PresetFor(PresetSection.Code))
            : Host.NewSession(Project);
        Host.EnsureContextProbe();
        return session;
    }

    /// <summary>A regular chat, with no project folder — even while a project is open.</summary>
    public SessionVM NewPlainChat()
    {
        Mode = WorkspaceMode.Chat;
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

    /// <summary>Send what was typed. From Code mode a new chat's first message may first get its own worktree ("Use worktree").</summary>
    public void Send(string text, SessionVM session, IReadOnlyList<MessageAttachment>? attachments = null) =>
        Host.Send(text, session.Id, attachments, codeChat: Mode == WorkspaceMode.Code);

    // MARK: - Stopping

    public void StopSelected()
    {
        // Also while git makes the chat's worktree for its first message: the message goes back to the box.
        var running = SelectedSession is { } session && (session.Running || session.WorktreeSetup is WorktreeSetup.Creating)
            ? session.Id : null;
        // Ctrl+. also quiets a reply being read aloud, and the reply that stopping cuts short isn't read out (said first:
        // the turn may end at once).
        SpeechReader.Shared.Stop(hushing: running);
        if (running is not null) Host.StopSession(running);
    }

    public void StopAll() => Host.StopAll();

    /// <summary>App exit: cancel everything without marking the queue as stopped by the user.</summary>
    public void Shutdown()
    {
        _dispatchTimer?.Stop();
        Host.Shutdown();
    }

    /// <summary>Anything working — a turn, a queue task, or a background agent.</summary>
    public bool AnythingRunning => Host.AnythingRunning;

    /// <summary>Open the chat an active agent works in (a subagent's: the chat that started it), switching first to the mode
    /// that lists it (<see cref="RevealMode"/>). Agent mode is come into and left the way its buttons do it.</summary>
    public void Reveal(ActiveAgent agent)
    {
        if (Host.Session(agent.SessionId) is not { } session) return;
        var target = RevealMode(Mode, session.IsAgent);
        if (target == WorkspaceMode.Agent && Mode != WorkspaceMode.Agent)
        {
            Mode = WorkspaceMode.Agent;
            Host.EnterAgentMode(session);
        }
        else if (target != WorkspaceMode.Agent && Mode == WorkspaceMode.Agent)
        {
            Host.LeaveAgentMode();
        }
        Mode = target;
        Select(session.Id);
    }

    /// <summary>The mode that shows a chat the Active Agents list opens: Agent mode for an Agent thread. An ordinary chat stays
    /// in Chat or Code mode (both list every chat; Windows keeps no separate Code chats) and comes to Chat mode from Agent or
    /// Automations mode.</summary>
    public static WorkspaceMode RevealMode(WorkspaceMode current, bool agentThread) =>
        agentThread ? WorkspaceMode.Agent
        : current is WorkspaceMode.Agent or WorkspaceMode.Automations ? WorkspaceMode.Chat
        : current;

    /// <summary>Jump to a chat by id (the queue's "Open chat").</summary>
    public void OpenSession(string id)
    {
        Mode = WorkspaceMode.Chat;
        Select(id);
    }

    // MARK: - Windows

    public void ShowSettings(SettingsTab tab = SettingsTab.General, SkillsAction? action = null) => SettingsRequested?.Invoke(tab, action);
    public void ShowWizard() => WizardRequested?.Invoke();
    public void ShowBedrockGuide(Views.Guide.BedrockPage page = Views.Guide.BedrockPage.Welcome, ProviderProfile? route = null) =>
        BedrockGuideRequested?.Invoke(page, route);
    /// <summary>"Connect my Spark Swapper": paste a connection code (or sign in with an address and login).</summary>
    public void ShowSwapperGuide(bool login = false) => SwapperGuideRequested?.Invoke(login);
    /// <summary>"Connect a subscription plan": GLM, Kimi, Qwen or OpenAI.</summary>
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
