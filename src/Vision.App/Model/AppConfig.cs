using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Vision.Core;

namespace Vision.App.Model;

/// <summary>What the user chose for one chat: skills selected by hand, and whether the model may
/// also pick skills itself.</summary>
public sealed record SessionSkillSelection(IReadOnlyList<string> Pinned, bool Auto = true)
{
    public static SessionSkillSelection Default { get; } = new([], true);
}

/// <summary>A chat's model choice: the route it talks to and its thinking level (a <see cref="ThinkingLevel"/> raw value).</summary>
public sealed record ChatChoice(string? Route, string? Thinking);

/// <summary>What code mode reopens with for one project. <paramref name="Editor"/>: whether the editor showed in the
/// centre (null in layouts saved before it had a switch: shown when files were open).</summary>
public sealed record CodeState(IReadOnlyList<string> Files, string? Active, bool Terminal, bool Tree, bool Chat = true, bool? Editor = null);

/// <summary>Settings › AI Models › Sensitive data: whether the shield masks what goes to models that aren't private,
/// which kinds of value, and the user's own terms (one per line; "re:" for a regular expression).</summary>
public sealed record PrivacySettings
{
    public bool Mask { get; init; } = true;
    public bool Secrets { get; init; } = true;
    public bool Emails { get; init; } = true;
    public bool Phones { get; init; } = true;
    public bool Ids { get; init; } = true;
    public bool Ips { get; init; }
    public bool Terms { get; init; } = true;
    public string CustomTerms { get; init; } = "";

    public static PrivacySettings Default { get; } = new();

    [JsonIgnore]
    public SensitiveCategories Categories =>
        (Secrets ? SensitiveCategories.Secrets : 0) | (Emails ? SensitiveCategories.Emails : 0) | (Phones ? SensitiveCategories.Phones : 0)
        | (Ids ? SensitiveCategories.Ids : 0) | (Ips ? SensitiveCategories.Ips : 0) | (Terms ? SensitiveCategories.CustomTerms : 0);

    [JsonIgnore]
    public IReadOnlyList<string> TermLines => LinesOf(CustomTerms);

    /// <summary>The terms in <paramref name="text"/>: its lines, trimmed, without the empty ones.</summary>
    public static IReadOnlyList<string> LinesOf(string text) =>
        text.Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
}

/// <summary>Persisted app configuration: providers, active model, permission preset, recent
/// projects, editor/terminal preferences, skills choices, window placement. Stored as JSON in
/// %APPDATA%\Vision\settings.json. API keys are kept out of it — they live in Windows Credential
/// Manager, keyed by the provider's stable identity.</summary>
public sealed partial class AppConfig : ObservableObject
{
    private readonly string _path;
    private bool _loading;
    private bool _saveScheduled;
    /// <summary>API keys read from Credential Manager. Guarded by its own lock: a subagent resolving its server's key runs
    /// on a pool thread while the UI thread reads the active route's.</summary>
    private readonly Dictionary<string, string> _keyCache = new(StringComparer.Ordinal);
    private readonly object _keyLock = new();

    public ObservableCollection<ProviderProfile> Providers { get; } = [];
    public ObservableCollection<string> RecentProjects { get; } = [];
    /// <summary>The Spark Swapper boxes Vision knows (a DGX Spark, a Strix Halo…). Their tokens and passwords live in
    /// Credential Manager.</summary>
    public ObservableCollection<SwapperConnection> SwapperConnections { get; } = [];

    /// <summary>Identity of the active route: "&lt;provider name&gt;|&lt;model&gt;".</summary>
    [ObservableProperty] private string? _activeRoute;
    /// <summary>A PermissionPreset raw value for new chats.</summary>
    [ObservableProperty] private string _preset = PermissionPreset.WorkspaceWrite.RawValue();
    /// <summary>A PermissionPreset raw value for Code mode, or "inherit" to follow <see cref="Preset"/>.</summary>
    [ObservableProperty] private string _codePreset = PresetSections.Inherit;
    /// <summary>A PermissionPreset raw value for Agent mode threads, or "inherit".</summary>
    [ObservableProperty] private string _agentPreset = PresetSections.Inherit;
    /// <summary>A PermissionPreset raw value for automation runs, or "inherit".</summary>
    [ObservableProperty] private string _automationsPreset = PresetSections.Inherit;
    [ObservableProperty] private bool _wizardCompleted;

    [ObservableProperty] private double _editorFontSize = 13;
    [ObservableProperty] private bool _editorWraps;
    [ObservableProperty] private bool _editorLineNumbers = true;
    [ObservableProperty] private double _terminalFontSize = 13;
    /// <summary>The terminal panel's shell: "" (PowerShell), a keyword, or a full command line.</summary>
    [ObservableProperty] private string _terminalShell = "";
    /// <summary>The agent's shell: auto | powershell | windowspowershell | cmd | bash | a path.</summary>
    [ObservableProperty] private string _agentShell = Vision.Core.AgentShell.Auto;
    /// <summary>"chat" or "code" — the workspace reopens where you left it.</summary>
    [ObservableProperty] private string _lastMode = "chat";
    /// <summary>"system", "light" or "dark".</summary>
    [ObservableProperty] private string _theme = "system";
    [ObservableProperty] private bool _checkForUpdates = true;
    [ObservableProperty] private bool _computerToolsEnabled = true;
    /// <summary>Fix spelling and grammar in what the user types in the composer, as they type it.</summary>
    [ObservableProperty] private bool _autoCorrectPrompts = true;
    /// <summary>Let a pasted picture or file attach straight to the prompt (Ctrl+V with a picture on the clipboard).</summary>
    [ObservableProperty] private bool _pasteAttachmentsEnabled = true;
    /// <summary>Each chat may click and type only in apps it started itself (and what those started).</summary>
    [ObservableProperty] private bool _machineOwnAppsOnly;
    /// <summary>Settings › Guardian › "Send my prompts to the notebook" (on by default; masked either way).</summary>
    [ObservableProperty] private bool _guardianPromptSync = true;
    [ObservableProperty] private int _skillSourcesRaw = (int)SkillSources.All;
    /// <summary>The one-time notice about bringing in Claude Code and Cursor has been shown or used, so it
    /// doesn't come back.</summary>
    [ObservableProperty] private bool _externalImportOffered;
    /// <summary>Settings › Claude Code: the claude program to run ("" = look on PATH and where its installers put it).</summary>
    [ObservableProperty] private string _claudeCodePath = "";

    /// <summary>The one Swapper of versions before several boxes (Settings › DGX Spark). Read once to make the first
    /// <see cref="SwapperConnections"/> entry, and written back unchanged, so an older version still finds it.</summary>
    [ObservableProperty] private string _sparkUrl = "";
    [ObservableProperty] private string _sparkUser = "";
    [ObservableProperty] private string? _sparkPin;

    /// <summary>The sensitive-data shield's settings.</summary>
    [ObservableProperty] private PrivacySettings _privacy = PrivacySettings.Default;
    /// <summary>Project folders whose new chats start Sensitive ("" = chats without a project; see SensitivityPolicy).</summary>
    public HashSet<string> SensitiveProjects { get; } = new(StringComparer.OrdinalIgnoreCase);

    [ObservableProperty] private double _sidebarWidth = 260;
    public WindowPlacement? Window { get; set; }

    /// <summary>Chats whose task list was running when the app quit (or crashed): they pick it back up
    /// on launch. A list the user stopped, or that ran dry, isn't here.</summary>
    public HashSet<string> QueueResumeChats { get; } = new(StringComparer.Ordinal);
    /// <summary>The task list panel is showing.</summary>
    [ObservableProperty] private bool _queuePanelOpen;
    [ObservableProperty] private double _queuePanelWidth = 360;

    /// <summary>The Plan panel (what the agent is working through, top right) is showing.</summary>
    [ObservableProperty] private bool _planPanelOpen;
    [ObservableProperty] private double _planPanelWidth = 340;
    /// <summary>Open the Plan panel by itself when the agent makes a plan.</summary>
    [ObservableProperty] private bool _planPanelAutoOpen = true;
    /// <summary>How many times validation may send a /goal or a task back to work; null or 0 = unlimited (the default — the
    /// no-progress check still stops one that keeps failing the same way). Stored as "validationRetryCap".</summary>
    [ObservableProperty] private int? _validationRetryCap;
    /// <summary>Remember things between chats: notes ride along with messages when relevant, and the agent
    /// can save and look them up. Off switches all of it off.</summary>
    [ObservableProperty] private bool _memoryEnabled = true;
    /// <summary>When every subagent server (worker) is busy, let subagents also run on the main model server.</summary>
    [ObservableProperty] private bool _subagentsUsePrimary = true;
    /// <summary>Settings › General › Pictures per request: how many pictures one request may carry. A vision model takes
    /// only so many (vLLM refuses the whole request past its limit), so older ones roll off and are kept on disk. The
    /// same setting and the same default (8) as Vision for macOS.</summary>
    [ObservableProperty] private int _picturesPerRequest = 8;
    /// <summary>Settings › General › Keep git in sync: fetch, fast-forward, push or rebase the open project's branch before
    /// turns (never forcing, never touching uncommitted work). On by default, as on the Mac; `/git-sync off` per chat.</summary>
    [ObservableProperty] private bool _gitSyncEnabled = true;
    /// <summary>Settings › General › Local API server: expose the primary model on loopback for other programs on this PC.</summary>
    [ObservableProperty] private bool _apiServerEnabled = false;
    /// <summary>The local API server's port (default 8337, as on the Mac).</summary>
    [ObservableProperty] private int _apiServerPort = 8337;
    /// <summary>In Agent mode, skills the agent writes go live at once. Off: they wait as drafts for approval, like every
    /// other chat (Settings › Agent mode).</summary>
    [ObservableProperty] private bool _agentSavesSkills = true;

    /// <summary>Skill ids (file paths) switched off everywhere.</summary>
    public HashSet<string> DisabledSkills { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Per-chat skill choices.</summary>
    public Dictionary<string, SessionSkillSelection> SessionSkills { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, CodeState> CodeStates { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Per project folder ("" = chats without a project): the model and thinking level its chats last chose — what a
    /// new chat there starts with (see AgentHost.ChatRoutes.cs).</summary>
    public Dictionary<string, ChatChoice> ProjectChoices { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Project folders (<see cref="ProjectKey"/>; a repository's main checkout for one inside it, see
    /// AgentHost.SetAutoMergeFor) with Auto-merge on: their chats finish code work by merging it (see
    /// <see cref="Vision.Core.AutoMerge"/>). Off everywhere else. Older builds ignore it.</summary>
    public HashSet<string> AutoMergeProjects { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Guardian's models enlisted for subagents while signed in (model id → subagents at a time, 0 = the default 2): they
    /// are routes without being saved, so their "Subagent" tick lives here. A saved Guardian route keeps its own flag, which
    /// wins. Older builds ignore it.</summary>
    public Dictionary<string, int> GuardianSubagents { get; } = new(StringComparer.Ordinal);

    /// <summary>Raised when <see cref="GuardianSubagents"/> changes (the fleet and the chats' pools follow it).</summary>
    public event Action? GuardianSubagentsChanged;

    /// <summary>Enlist Guardian's model <paramref name="modelId"/> for subagents, or stop.</summary>
    public void SetGuardianSubagent(string modelId, bool on, int parallel = 0)
    {
        if (on) GuardianSubagents[modelId] = Math.Clamp(parallel, 0, 16);
        else if (!GuardianSubagents.Remove(modelId)) return;
        Persist();
        GuardianSubagentsChanged?.Invoke();
    }

    public sealed record WindowPlacement(double Left, double Top, double Width, double Height, bool Maximized);

    public AppConfig(string? path = null)
    {
        _path = path ?? AppPaths.Settings;
        Load();
        Providers.CollectionChanged += (_, _) => Persist();
        RecentProjects.CollectionChanged += (_, _) => Persist();
        SwapperConnections.CollectionChanged += (_, _) => Persist();
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        Persist();
    }

    /// <summary>A section's stored preset, tolerantly: an older build's absent or unknown value means inherit.</summary>
    private static string StoredPreset(string? raw) =>
        raw is { Length: > 0 } value && PermissionPresets.FromRaw(value) is not null ? value : PresetSections.Inherit;

    public SkillSources SkillSources
    {
        get => (SkillSources)SkillSourcesRaw;
        set => SkillSourcesRaw = (int)value;
    }

    public PermissionPreset AsPreset => PermissionPresets.FromRaw(Preset) ?? PermissionPreset.WorkspaceWrite;

    /// <summary>The preset this section's new chats start with: its own when one is chosen, otherwise the one new
    /// chats start with (so a single choice still governs everything until a section is set apart).</summary>
    public PermissionPreset PresetFor(PresetSection section)
    {
        var raw = section switch
        {
            PresetSection.Code => CodePreset,
            PresetSection.Agent => AgentPreset,
            _ => AutomationsPreset,
        };
        return PermissionPresets.FromRaw(raw) ?? AsPreset;
    }

    /// <summary>The stored value for a section (for the menu's tick and the settings page).</summary>
    public string RawPresetFor(PresetSection section) => section switch
    {
        PresetSection.Code => CodePreset,
        PresetSection.Agent => AgentPreset,
        _ => AutomationsPreset,
    };

    /// <summary>Set a section's preset, or "inherit" to follow the default again.</summary>
    public void SetPresetFor(PresetSection section, string raw)
    {
        switch (section)
        {
            case PresetSection.Code: CodePreset = raw; break;
            case PresetSection.Agent: AgentPreset = raw; break;
            default: AutomationsPreset = raw; break;
        }
    }

    public Vision.Core.AgentShell ResolvedAgentShell => Vision.Core.AgentShell.Resolve(AgentShell);

    // MARK: - Active route

    /// <summary>The provider/model pair new turns use, with its API key filled in.</summary>
    public ProviderProfile? ActiveProvider
    {
        get
        {
            if (ActiveRoute is null) return null;
            var stored = Providers.FirstOrDefault(p => p.RouteId == ActiveRoute);
            if (stored is null) return null;
            var resolved = stored.DeepCopy();
            var key = ApiKey(stored);
            resolved.ApiKey = key.Length == 0 ? null : key;
            return resolved;
        }
    }

    public bool IsConfigured => ActiveProvider is not null;

    /// <summary>Make this provider the active route (adding or replacing it). The primary is always on.</summary>
    public void Activate(ProviderProfile provider)
    {
        var copy = provider.DeepCopy();
        copy.ApiKey = null;
        if (copy.Enabled == false) copy.Enabled = null;
        var index = Providers.ToList().FindIndex(p => p.RouteId == copy.RouteId);
        if (index >= 0) Providers[index] = copy; else Providers.Add(copy);
        ActiveRoute = copy.RouteId;
        OnPropertyChanged(nameof(ActiveProvider));
    }

    /// <summary>Make the stored route <paramref name="routeId"/> the primary (switching it on if it was off).</summary>
    public void MakePrimary(string routeId)
    {
        var index = Providers.ToList().FindIndex(p => p.RouteId == routeId);
        if (index < 0) return;
        if (Providers[index].Enabled == false)
        {
            var on = Providers[index].DeepCopy();
            on.Enabled = null;
            Providers[index] = on;
        }
        ActiveRoute = routeId;
    }

    /// <summary>A name for a route serving <paramref name="model"/> that no other route has with that model (route ids are
    /// "name|model"): <paramref name="name"/> itself, else "name 2", "name 3"… Case doesn't tell two apart: Windows Credential
    /// Manager ignores it, so their keys would be one entry.</summary>
    public string UniqueRouteName(string name, string model, string? exceptRouteId = null)
    {
        bool Taken(string candidate) => Providers.Any(p => p.RouteId != exceptRouteId
                                                            && p.RouteId.Equals($"{candidate}|{model}", StringComparison.OrdinalIgnoreCase));
        if (!Taken(name)) return name;
        for (var n = 2; ; n++)
        {
            if (!Taken($"{name} {n}")) return $"{name} {n}";
        }
    }

    /// <summary>Add a route the user filled in by hand, with its key, and make it the primary. One that is already there with
    /// that name and model would be the same route to Vision, so then nothing changes — not that route, its key or its roles, nor
    /// the primary — and what to do about it is returned. Null: it was added.</summary>
    public string? AddRoute(ProviderProfile route, string apiKey)
    {
        var free = UniqueRouteName(route.Name, route.Model);
        if (free != route.Name)
            return $"“{route.Name}” already serves {route.Model}. Give this route a different name (for example “{free}”), or cancel and choose Edit… on the one you have.";
        Activate(route);
        // An empty box is no key, whatever a removed route of this name left behind.
        SetApiKey(apiKey, route);
        return null;
    }

    /// <summary>The saved route that <paramref name="route"/>, as the setup wizard has it, sets up again: one of its name and model
    /// at the same server, or a preset of a fresh install nobody has filled in. Null when there is none — also when the one of
    /// that name and model is another server's.</summary>
    private ProviderProfile? SetUpAgain(ProviderProfile route, string? exceptRouteId) =>
        Providers.FirstOrDefault(p => p.RouteId == route.RouteId && p.RouteId != exceptRouteId
                                      && ((p.Kind == route.Kind && SwapperConnection.SameBase(p.BaseUrl, route.BaseUrl))
                                          || (p.IsUntouchedPreset && ApiKey(p).Length == 0)));

    /// <summary>Save the route the setup wizard's steps describe, with its key, and make it the primary.
    /// <paramref name="draft"/> puts the steps' answers on the route it is given, or (null) on the one the wizard works on,
    /// <paramref name="editing"/>, which the saved one replaces. A server and model set up again (a new key, say) stay the one
    /// route they were, with what the steps don't show; so does a preset nobody has filled in. Another server's route of that
    /// name and model is left as it is, with its key: the new one gets a name of its own. No <paramref name="key"/> leaves the
    /// one there is when it is the same server's; another's is never sent to this one. Returns the route as saved, and its
    /// key.</summary>
    public (ProviderProfile Route, string Key) SetUpRoute(Func<ProviderProfile?, ProviderProfile> draft, string key, ProviderProfile? editing)
    {
        var route = draft(null);
        if (SetUpAgain(route, editing?.RouteId) is { } again)
        {
            route = draft(again);
            if (key.Length == 0) key = ApiKey(again);
        }
        else route.Name = UniqueRouteName(route.Name, route.Model, editing?.RouteId);
        route.ApiKey = null;
        // The key kept under this name may be the one of the server the wizard began with, or of a route that was removed.
        // (Case doesn't tell two names apart: Credential Manager has one entry for both.)
        var sameServer = Providers.Any(p => p.RouteId.Equals(route.RouteId, StringComparison.OrdinalIgnoreCase)
                                            && p.Kind == route.Kind && SwapperConnection.SameBase(p.BaseUrl, route.BaseUrl));
        if (editing is not null && editing.RouteId != route.RouteId && Providers.Any(p => p.RouteId == editing.RouteId))
            RemoveProvider(editing);
        Activate(route);
        if (key.Length > 0 || !sameServer) SetApiKey(key, route);
        return (route, key);
    }

    /// <summary>Put <paramref name="updated"/> where the route <paramref name="oldRouteId"/> was — the same place in the
    /// list, still the primary if it was — or add it when there was none. A route with the same id that isn't this one is
    /// never overwritten: the new one gets a name of its own. Its key is <paramref name="apiKey"/> when given, else the
    /// one it had (moved along when its id changed). Returns the route as stored.</summary>
    public ProviderProfile ReplaceProvider(string? oldRouteId, ProviderProfile updated, string? apiKey = null)
    {
        var copy = updated.DeepCopy();
        copy.ApiKey = null;
        copy.Name = UniqueRouteName(copy.Name, copy.Model, oldRouteId);
        var list = Providers.ToList();
        var index = oldRouteId is null ? -1 : list.FindIndex(p => p.RouteId == oldRouteId);
        var old = index >= 0 ? list[index] : null;
        var wasPrimary = old is not null && ActiveRoute == old.RouteId;
        if (wasPrimary && copy.Enabled == false) copy.Enabled = null;
        var key = apiKey ?? (old is null ? null : ApiKey(old));
        if (index >= 0) Providers[index] = copy; else Providers.Add(copy);
        if (key is not null) SetApiKey(key, copy);
        if (old is not null && old.RouteId != copy.RouteId)
        {
            lock (_keyLock)
            {
                _keyCache.Remove(old.RouteId);
                ForgetSecretFailureLocked(SecretStore.ProviderTarget(old.RouteId));
            }
            // (Credential Manager ignores case: renamed from "Spark" to "spark", the old entry is the one just written.)
            if (!old.RouteId.Equals(copy.RouteId, StringComparison.OrdinalIgnoreCase))
            {
                try { SecretStore.Delete(SecretStore.ProviderTarget(old.RouteId)); } catch (Exception) { }
            }
        }
        if (wasPrimary) ActiveRoute = copy.RouteId;
        OnPropertyChanged(nameof(ActiveProvider));
        if (old is not null && old.RouteId != copy.RouteId) NoteRouteRenamed(old.RouteId, copy.RouteId);
        return copy;
    }

    /// <summary>Add or replace a route without changing which one is active (editing a spare or a subagent server must not make it the main model).</summary>
    public void Store(ProviderProfile provider)
    {
        var copy = provider.DeepCopy();
        copy.ApiKey = null;
        var index = Providers.ToList().FindIndex(p => p.RouteId == copy.RouteId);
        if (index >= 0) Providers[index] = copy; else Providers.Add(copy);
        OnPropertyChanged(nameof(ActiveProvider));
    }

    /// <summary>Remove a route. When it was the primary, the first route that is on takes over — or none (and the setup
    /// wizard asks for one): a switched-off route never becomes the primary by itself.</summary>
    public void RemoveProvider(ProviderProfile provider)
    {
        var existing = Providers.FirstOrDefault(p => p.RouteId == provider.RouteId);
        if (existing is not null) Providers.Remove(existing);
        // Its key goes with it (Settings › Models deletes the saved one), and so does a read of it that failed.
        lock (_keyLock)
        {
            _keyCache.Remove(provider.RouteId);
            ForgetSecretFailureLocked(SecretStore.ProviderTarget(provider.RouteId));
        }
        if (ActiveRoute == provider.RouteId) ActiveRoute = Providers.FirstOrDefault(p => p.IsEnabled)?.RouteId;
        OnPropertyChanged(nameof(ActiveProvider));
    }

    partial void OnActiveRouteChanged(string? value) => OnPropertyChanged(nameof(ActiveProvider));

    // MARK: - Each chat's own model

    /// <summary>A route was saved under a new id (renamed, or its model changed): the chats on it follow it there.</summary>
    public event Action<string, string>? RouteRenamed;

    /// <summary>Tell the chats on <paramref name="oldRouteId"/> that it is now <paramref name="newRouteId"/>.</summary>
    public void NoteRouteRenamed(string oldRouteId, string newRouteId)
    {
        if (oldRouteId == newRouteId) return;
        foreach (var (key, choice) in ProjectChoices.ToList())
            if (choice.Route == oldRouteId) ProjectChoices[key] = choice with { Route = newRouteId };
        RouteRenamed?.Invoke(oldRouteId, newRouteId);
        Persist();
    }

    /// <summary>A configured route that is switched on, with its API key (null when it is gone or off) — or, for an id no saved
    /// route has, a route someone else supplies (<see cref="LiveRoute"/>: Guardian's models while signed in).</summary>
    public ProviderProfile? UsableRoute(string? routeId)
    {
        if (routeId is null) return null;
        if (Providers.FirstOrDefault(p => p.RouteId == routeId) is not { } stored) return LiveRoute?.Invoke(routeId);
        if (!stored.IsEnabled) return null;
        var resolved = stored.DeepCopy();
        var key = ApiKey(stored);
        resolved.ApiKey = key.Length == 0 ? null : key;
        return resolved;
    }

    /// <summary>Routes that aren't saved but can be chosen in a chat: the signed-in Guardian account's models (set by the
    /// Guardian connection). Given a route id, the route with its key, or null.</summary>
    public Func<string, ProviderProfile?>? LiveRoute { get; set; }

    /// <summary>The key a project's choice is kept under: its folder ("" for chats without a project).</summary>
    public static string ProjectKey(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.TrimEnd('\\', '/');
        }
    }

    /// <summary>What a new chat in this project starts with (null = nothing chosen there yet).</summary>
    public ChatChoice? LastChoice(string? project) => ProjectChoices.GetValueOrDefault(ProjectKey(project));

    public void RememberChoice(ChatChoice choice, string? project)
    {
        var key = ProjectKey(project);
        if (ProjectChoices.GetValueOrDefault(key) == choice) return;
        ProjectChoices[key] = choice;
        Persist();
    }

    // MARK: - Sensitive projects

    /// <summary>Whether new chats in <paramref name="project"/> (null = without a project) start Sensitive.</summary>
    public bool IsSensitiveProject(string? project) => SensitiveProjects.Contains(ProjectKey(project));

    public void SetSensitiveProject(string? project, bool sensitive)
    {
        var key = ProjectKey(project);
        if (sensitive ? SensitiveProjects.Add(key) : SensitiveProjects.Remove(key)) OnPropertyChanged(nameof(SensitiveProjects));
    }

    /// <summary>Auto-merge is kept as on for exactly this folder (never for chats without a project). AgentHost.AutoMergesFolder also
    /// asks for the folder's repository.</summary>
    public bool AutoMerges(string? project)
    {
        var key = ProjectKey(project);
        return key.Length > 0 && AutoMergeProjects.Contains(key);
    }

    /// <summary>Turn Auto-merge on or off for a project folder, and save it.</summary>
    public void SetAutoMerge(string? project, bool on)
    {
        var key = ProjectKey(project);
        if (key.Length == 0) return;
        if (!(on ? AutoMergeProjects.Add(key) : AutoMergeProjects.Remove(key))) return;
        Persist();
    }

    // MARK: - Secrets (Credential Manager)

    public void SetApiKey(string key, ProviderProfile provider)
    {
        lock (_keyLock)
        {
            _keyCache[provider.RouteId] = key;
            ForgetSecretFailureLocked(SecretStore.ProviderTarget(provider.RouteId));
        }
        try
        {
            SecretStore.Write(SecretStore.ProviderTarget(provider.RouteId), key);
        }
        catch (Exception)
        {
            // Keep it for this session at least.
        }
        OnPropertyChanged(nameof(ActiveProvider));
    }

    public string ApiKey(ProviderProfile provider)
    {
        lock (_keyLock)
        {
            if (_keyCache.TryGetValue(provider.RouteId, out var cached)) return cached;
        }
        // A read that failed is never kept for the session: it is remembered briefly, then asked again (AppConfig.Health.cs).
        if (ReadSecretRemembered(SecretStore.ProviderTarget(provider.RouteId)) is not { } key)
        {
            lock (_keyLock) return _keyCache.GetValueOrDefault(provider.RouteId, "");
        }
        lock (_keyLock) return _keyCache.TryAdd(provider.RouteId, key) ? key : _keyCache[provider.RouteId];
    }

    // MARK: - Swapper connections

    private readonly Dictionary<string, string> _swapperSecrets = new(StringComparer.Ordinal);

    /// <summary>Add a Swapper box, or replace the one with the same id, keeping its token or password in Credential
    /// Manager (not changed when <paramref name="secret"/> is null).</summary>
    public void SaveSwapper(SwapperConnection connection, string? secret)
    {
        var copy = connection.DeepCopy();
        var index = SwapperConnections.ToList().FindIndex(c => c.Id == copy.Id);
        if (index >= 0) SwapperConnections[index] = copy; else SwapperConnections.Add(copy);
        if (secret is not null)
        {
            lock (_keyLock)
            {
                _swapperSecrets[copy.Id] = secret;
                ForgetSecretFailureLocked(copy.SecretTarget);
            }
            try
            {
                SecretStore.Write(copy.SecretTarget, secret, copy.Username);
            }
            catch (Exception)
            {
                // Kept for this session at least.
            }
        }
    }

    /// <summary>Forget a Swapper box and its secret.</summary>
    public void RemoveSwapper(string id)
    {
        if (SwapperConnections.FirstOrDefault(c => c.Id == id) is not { } existing) return;
        SwapperConnections.Remove(existing);
        lock (_keyLock)
        {
            _swapperSecrets.Remove(id);
            ForgetSecretFailureLocked(existing.SecretTarget);
        }
        try { SecretStore.Delete(existing.SecretTarget); } catch (Exception) { }
    }

    /// <summary>A Swapper box's token or password ("" when there is none).</summary>
    public string SwapperSecret(SwapperConnection connection)
    {
        lock (_keyLock)
        {
            if (_swapperSecrets.TryGetValue(connection.Id, out var cached)) return cached;
        }
        // A read that failed is never kept for the session (AppConfig.Health.cs).
        if (ReadSecretRemembered(connection.SecretTarget) is not { } secret)
        {
            lock (_keyLock) return _swapperSecrets.GetValueOrDefault(connection.Id, "");
        }
        lock (_keyLock) return _swapperSecrets.TryAdd(connection.Id, secret) ? secret : _swapperSecrets[connection.Id];
    }

    /// <summary>Bring DSH's (Vision's former name) Credential Manager entries for every route and Swapper box over to
    /// Vision's names now, rather than at each one's first use — copied, checked, then DSH's removed (see
    /// <see cref="SecretStore"/>). Returns how many were brought over. Never shows or logs a secret.</summary>
    public int BringLegacySecretsOver()
    {
        var targets = Providers.Select(p => SecretStore.ProviderTarget(p.RouteId))
            .Concat(SwapperConnections.Select(c => c.SecretTarget))
            .Append(SecretStore.SparkTarget)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return SecretStore.BringOver(targets);
    }

    /// <summary>Before there could be several boxes: make the one Swapper the user set up the first connection (its
    /// password copied to the connection's own entry; the old entry and settings stay, for an older version).</summary>
    private void MigrateLegacySwapper()
    {
        string legacyPassword;
        try
        {
            legacyPassword = SecretStore.Read(SecretStore.SparkTarget) ?? "";
        }
        catch (Exception)
        {
            legacyPassword = "";
        }
        if (Vision.Core.SwapperConnections.MigrateLegacy(SparkUrl, SparkUser, SparkPin, legacyPassword.Length > 0, Providers) is not { } connection) return;
        SwapperConnections.Add(connection);
        if (legacyPassword.Length > 0)
        {
            lock (_keyLock) _swapperSecrets[connection.Id] = legacyPassword;
            try { SecretStore.Write(connection.SecretTarget, legacyPassword, connection.Username); } catch (Exception) { }
        }
    }

    // MARK: - Projects

    /// <summary>Record a folder as recently opened (newest first, capped).</summary>
    public void TouchProject(string path)
    {
        var existing = RecentProjects.FirstOrDefault(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) RecentProjects.Remove(existing);
        RecentProjects.Insert(0, path);
        while (RecentProjects.Count > 12) RecentProjects.RemoveAt(RecentProjects.Count - 1);
    }

    public void ForgetProject(string path)
    {
        var existing = RecentProjects.FirstOrDefault(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) RecentProjects.Remove(existing);
    }

    /// <summary>Recent projects that still exist on disk.</summary>
    public IReadOnlyList<string> LiveRecentProjects => RecentProjects.Where(Directory.Exists).ToList();

    // MARK: - Skills

    public void SetSkillEnabled(string id, bool enabled)
    {
        if (enabled) DisabledSkills.Remove(id); else DisabledSkills.Add(id);
        OnPropertyChanged(nameof(DisabledSkills));
    }

    /// <summary>Remember (or forget) that <paramref name="chatId"/>'s task list should resume on launch.</summary>
    public void SetQueueResume(string chatId, bool resume)
    {
        if (resume ? QueueResumeChats.Add(chatId) : QueueResumeChats.Remove(chatId)) OnPropertyChanged(nameof(QueueResumeChats));
    }

    public SessionSkillSelection SkillsFor(string sessionId) =>
        SessionSkills.GetValueOrDefault(sessionId) ?? SessionSkillSelection.Default;

    public void SetSkillsFor(string sessionId, SessionSkillSelection? selection)
    {
        if (selection is null) SessionSkills.Remove(sessionId); else SessionSkills[sessionId] = selection;
        OnPropertyChanged(nameof(SessionSkills));
    }

    public void SetCodeState(string root, CodeState state)
    {
        CodeStates[root] = state;
        Persist();
    }

    public void SaveWindow(WindowPlacement placement)
    {
        Window = placement;
        Persist();
    }

    // MARK: - Persistence

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed class Stored
    {
        public List<ProviderProfile>? Providers { get; set; }
        public string? ActiveRoute { get; set; }
        public string? Preset { get; set; }
        public string? CodePreset { get; set; }
        public string? AgentPreset { get; set; }
        public string? AutomationsPreset { get; set; }
        public List<string>? RecentProjects { get; set; }
        public bool WizardCompleted { get; set; }
        public double? EditorFontSize { get; set; }
        public bool? EditorWraps { get; set; }
        public bool? EditorLineNumbers { get; set; }
        public double? TerminalFontSize { get; set; }
        public string? TerminalShell { get; set; }
        public string? AgentShell { get; set; }
        public string? LastMode { get; set; }
        public string? Theme { get; set; }
        public string? ColorTheme { get; set; }
        public bool? CheckForUpdates { get; set; }
        public bool? LauncherHotkey { get; set; }
        /// <summary>Settings › General › Windows › Keep running in the notification area (AppConfig.Tray.cs); only a "yes" is written.</summary>
        public bool? KeepRunningInTray { get; set; }
        public bool? TrayNoticeShown { get; set; }
        /// <summary>Settings › General › Power (AppConfig.LongRuns.cs); absent while Keep computer awake is off.</summary>
        public StoredPower? Power { get; set; }
        /// <summary>Settings › General › Usage limits; only a "no" is written.</summary>
        public bool? WaitOutUsageLimits { get; set; }
        public bool? ComputerToolsEnabled { get; set; }
        /// <summary>Settings › General › Your browser; only a "no" is written (older builds ignore it).</summary>
        public bool? BrowserToolsEnabled { get; set; }
        /// <summary>Fix spelling and grammar in the composer as the user types.</summary>
        public bool? AutoCorrectPrompts { get; set; }
        /// <summary>Settings › General › Chats › Name chats ("off", "firstReply"; absent = "keepUp", the default).</summary>
        public string? ChatNaming { get; set; }
        /// <summary>Settings › General › Planning ("alwaysPlan", "conversational"; absent = "automatic", the default).</summary>
        public string? TurnStyle { get; set; }
        /// <summary>Ctrl+V with a picture or files on the clipboard attaches them to the prompt.</summary>
        public bool? PasteAttachmentsEnabled { get; set; }
        public bool? MachineOwnAppsOnly { get; set; }
        public bool? GuardianPromptSync { get; set; }
        public int? SkillSources { get; set; }
        public bool? ExternalImportOffered { get; set; }
        public string? ClaudeCodePath { get; set; }
        public List<string>? DisabledSkills { get; set; }
        public Dictionary<string, SessionSkillSelection>? SessionSkills { get; set; }
        public Dictionary<string, CodeState>? CodeStates { get; set; }
        public Dictionary<string, ChatChoice>? ProjectChoices { get; set; }
        public Dictionary<string, string>? MovedRoutes { get; set; }
        /// <summary>What to say about routes that moved off retired models (AppConfig.RetiredModels.cs); absent once shown.</summary>
        public string? PendingRouteNotice { get; set; }
        public List<string>? AutoMergeProjects { get; set; }
        /// <summary>Main checkouts whose new code chats each get a worktree (Use worktree); absent while none is on.</summary>
        public List<string>? WorktreeProjects { get; set; }
        /// <summary>Settings › General › Git › Clean up a worktree when its chat is archived; only a "no" is written.</summary>
        public bool? CleanUpWorktreeWhenArchived { get; set; }
        public Dictionary<string, int>? GuardianSubagents { get; set; }
        public string? SparkUrl { get; set; }
        public string? SparkUser { get; set; }
        public string? SparkPin { get; set; }
        public double? SidebarWidth { get; set; }
        public bool? SidebarActiveAgentsCollapsed { get; set; }
        public WindowPlacement? Window { get; set; }
        public List<string>? QueueResumeChats { get; set; }
        public bool? QueuePanelOpen { get; set; }
        public double? QueuePanelWidth { get; set; }
        public string? ChangedFilesScope { get; set; }
        public bool? PlanPanelOpen { get; set; }
        public double? PlanPanelWidth { get; set; }
        public bool? PlanPanelAutoOpen { get; set; }
        public int? ValidationRetryCap { get; set; }
        /// <summary>Settings › General › Cap how long a turn can run (AppConfig.GoalScreenshots.cs); absent while there is none.</summary>
        public int? TurnStepCap { get; set; }
        /// <summary>Settings › General › Offer a screenshot when a goal is done; only a "no" is written.</summary>
        public bool? OffersGoalScreenshots { get; set; }
        /// <summary>Settings › General › Show the work after each iteration (AppConfig.ShowWork.cs); absent while it is Automatically.</summary>
        public string? WorkPictures { get; set; }
        public bool? MemoryEnabled { get; set; }
        public bool? SubagentsUsePrimary { get; set; }
        public int? PicturesPerRequest { get; set; }
        /// <summary>Settings › General › Voice (AppConfig.Voice.cs); absent while every voice setting is at its default.</summary>
        public StoredVoice? Voice { get; set; }
        /// <summary>Settings › General › Knowledge packs and Periscope (AppConfig.Knowledge.cs); absent while all are at their defaults.</summary>
        public StoredKnowledge? Knowledge { get; set; }
        public bool? GitSyncEnabled { get; set; }
        public bool? ApiServerEnabled { get; set; }
        public bool? AgentSavesSkills { get; set; }
        public int? ApiServerPort { get; set; }
        public List<SwapperConnection>? SwapperConnections { get; set; }
        public StoredPrivacy? Privacy { get; set; }
        public List<string>? SensitiveProjects { get; set; }
        /// <summary>Legacy: Bedrock routes DSH saved without a profile have been given DSH's profile by name
        /// (<see cref="AwsSignIn.PinLegacyDefaultProfile"/>); done once.</summary>
        public bool? LegacyAwsProfilePinned { get; set; }
    }

    private void Load()
    {
        var migrateSwapper = false;
        var migratePrivacy = false;
        var pinAwsProfile = false;
        _loading = true;
        try
        {
            Stored? stored = null;
            try
            {
                if (File.Exists(_path)) stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(_path), Json);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // A damaged settings file: keep a copy for the curious and start fresh.
                try { File.Copy(_path, _path + ".damaged", overwrite: true); } catch (Exception) { }
            }
            foreach (var p in stored?.Providers is { Count: > 0 } list ? list : ProviderProfile.Presets.ToList()) Providers.Add(p);
            MoveOffRetiredModels(); // a route on a model its service retired moves to the replacement (AppConfig.RetiredModels.cs)
            ActiveRoute = stored?.ActiveRoute;
            Preset = stored?.Preset ?? PermissionPreset.WorkspaceWrite.RawValue();
            CodePreset = StoredPreset(stored?.CodePreset);
            AgentPreset = StoredPreset(stored?.AgentPreset);
            AutomationsPreset = StoredPreset(stored?.AutomationsPreset);
            foreach (var p in stored?.RecentProjects ?? []) RecentProjects.Add(p);
            WizardCompleted = stored?.WizardCompleted ?? false;
            EditorFontSize = stored?.EditorFontSize ?? 13;
            EditorWraps = stored?.EditorWraps ?? false;
            EditorLineNumbers = stored?.EditorLineNumbers ?? true;
            TerminalFontSize = stored?.TerminalFontSize ?? 13;
            TerminalShell = stored?.TerminalShell ?? "";
            AgentShell = stored?.AgentShell ?? Vision.Core.AgentShell.Auto;
            LastMode = stored?.LastMode ?? "chat";
            Theme = stored?.Theme ?? "system";
            ColorTheme = ThemeCatalog.Theme(stored?.ColorTheme).Id;
            CheckForUpdates = stored?.CheckForUpdates ?? true;
            LauncherHotkey = stored?.LauncherHotkey ?? false;
            KeepRunningInTray = stored?.KeepRunningInTray ?? false;
            TrayNoticeShown = stored?.TrayNoticeShown ?? false;
            ReadPower(stored?.Power);
            WaitOutUsageLimits = stored?.WaitOutUsageLimits ?? true;
            ComputerToolsEnabled = stored?.ComputerToolsEnabled ?? true;
            BrowserToolsEnabled = stored?.BrowserToolsEnabled ?? true;
            AutoCorrectPrompts = stored?.AutoCorrectPrompts ?? true;
            ChatNaming = StoredChatNaming(stored?.ChatNaming);
            TurnStyle = StoredTurnStyle(stored?.TurnStyle);
            PasteAttachmentsEnabled = stored?.PasteAttachmentsEnabled ?? true;
            MachineOwnAppsOnly = stored?.MachineOwnAppsOnly ?? false;
            GuardianPromptSync = stored?.GuardianPromptSync ?? true;
            SkillSourcesRaw = stored?.SkillSources ?? (int)SkillSources.All;
            ExternalImportOffered = stored?.ExternalImportOffered ?? false;
            ClaudeCodePath = stored?.ClaudeCodePath ?? "";
            foreach (var id in stored?.DisabledSkills ?? []) DisabledSkills.Add(id);
            foreach (var (k, v) in stored?.SessionSkills ?? []) SessionSkills[k] = v;
            foreach (var (k, v) in stored?.CodeStates ?? []) CodeStates[k] = v;
            foreach (var (k, v) in stored?.ProjectChoices ?? []) if (v is not null) ProjectChoices[k] = v;
            foreach (var (k, v) in stored?.MovedRoutes ?? []) if (!string.IsNullOrEmpty(v)) MovedRoutes[k] = v;
            PendingRouteNotice = string.IsNullOrWhiteSpace(stored?.PendingRouteNotice) ? null : stored.PendingRouteNotice;
            foreach (var p in stored?.AutoMergeProjects ?? []) if (!string.IsNullOrWhiteSpace(p)) AutoMergeProjects.Add(ProjectKey(p));
            LoadWorktreeProjects(stored?.WorktreeProjects);
            CleanUpWorktreeWhenArchived = stored?.CleanUpWorktreeWhenArchived ?? true;
            foreach (var (k, v) in stored?.GuardianSubagents ?? []) GuardianSubagents[k] = Math.Clamp(v, 0, 16);
            SparkUrl = stored?.SparkUrl ?? "";
            SparkUser = stored?.SparkUser ?? "";
            SparkPin = stored?.SparkPin;
            SidebarWidth = stored?.SidebarWidth ?? 260;
            SidebarActiveAgentsCollapsed = stored?.SidebarActiveAgentsCollapsed ?? true;
            Window = stored?.Window;
            foreach (var id in stored?.QueueResumeChats ?? []) QueueResumeChats.Add(id);
            QueuePanelOpen = stored?.QueuePanelOpen ?? false;
            QueuePanelWidth = stored?.QueuePanelWidth ?? 360;
            ChangedFilesScope = stored?.ChangedFilesScope is "whole" ? "whole" : "latest";
            PlanPanelOpen = stored?.PlanPanelOpen ?? false;
            PlanPanelWidth = stored?.PlanPanelWidth ?? 340;
            PlanPanelAutoOpen = stored?.PlanPanelAutoOpen ?? true;
            ValidationRetryCap = stored?.ValidationRetryCap is > 0 and var cap ? cap : null;
            TurnStepCap = ClampTurnStepCap(stored?.TurnStepCap);
            OffersGoalScreenshots = stored?.OffersGoalScreenshots ?? true;
            WorkPictures = StoredWorkPictures(stored?.WorkPictures, OffersGoalScreenshots);
            MemoryEnabled = stored?.MemoryEnabled ?? true;
            SubagentsUsePrimary = stored?.SubagentsUsePrimary ?? true;
            PicturesPerRequest = Math.Clamp(stored?.PicturesPerRequest ?? 8, 0, 64);
            ReadVoice(stored?.Voice);
            ReadKnowledge(stored?.Knowledge);
            GitSyncEnabled = stored?.GitSyncEnabled ?? true;
            ApiServerEnabled = stored?.ApiServerEnabled ?? false;
            ApiServerPort = Math.Clamp(stored?.ApiServerPort ?? 8337, 1, 65535);
            AgentSavesSkills = stored?.AgentSavesSkills ?? true;
            Privacy = ReadPrivacy(stored?.Privacy, out migratePrivacy);
            foreach (var project in stored?.SensitiveProjects ?? []) SensitiveProjects.Add(project);
            // Legacy: settings DSH (the app's former name) wrote. New settings have nothing to pin, and must not be pinned later.
            pinAwsProfile = stored is not null && stored.LegacyAwsProfilePinned != true;
            if (stored?.SwapperConnections is { } connections)
                foreach (var connection in connections) SwapperConnections.Add(connection);
            else
                migrateSwapper = true; // settings from before several boxes: their one Swapper becomes the first
        }
        finally
        {
            _loading = false;
        }
        FollowRetiredModelMoves();
        if (migrateSwapper)
        {
            MigrateLegacySwapper();
            if (SwapperConnections.Count > 0) SaveNow();
        }
        // Custom terms an earlier version kept in plain text are written back encrypted straight away.
        if (migratePrivacy) SaveNow();
        if (pinAwsProfile)
        {
            AwsSignIn.PinLegacyDefaultProfile(Providers, p => ApiKey(p).Length > 0);
            SaveNow(); // also records that it was done
        }
    }

    // MARK: - The shield's custom terms (encrypted)

    /// <summary>The sensitive-data settings as stored: the switches as they are, the custom terms encrypted for this Windows
    /// account (DPAPI) — client and patient names don't belong in a settings file anyone can read.</summary>
    internal sealed class StoredPrivacy
    {
        public bool Mask { get; set; } = true;
        public bool Secrets { get; set; } = true;
        public bool Emails { get; set; } = true;
        public bool Phones { get; set; } = true;
        public bool Ids { get; set; } = true;
        public bool Ips { get; set; }
        public bool Terms { get; set; } = true;
        /// <summary>The terms as an earlier version stored them, in plain text: read once, never written.</summary>
        public string? CustomTerms { get; set; }
        /// <summary>The terms, encrypted with Windows Data Protection for the current user, in base64.</summary>
        public string? ProtectedTerms { get; set; }
    }

    /// <summary>A frozen constant (<see cref="FrozenEntropy"/>): changing it would make every user's saved terms unreadable.</summary>
    private static readonly byte[] TermsEntropy = FrozenEntropy.PrivacyTerms;

    /// <summary>Encrypted terms this account can't read (settings copied from another account or PC): kept as they are
    /// until the user writes new terms, rather than lost.</summary>
    private string? _unreadableTerms;

    private PrivacySettings ReadPrivacy(StoredPrivacy? stored, out bool migrate)
    {
        migrate = false;
        if (stored is null) return PrivacySettings.Default;
        var terms = "";
        if (stored.ProtectedTerms is { Length: > 0 } sealedTerms)
        {
            try
            {
                terms = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(sealedTerms), TermsEntropy, DataProtectionScope.CurrentUser));
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or PlatformNotSupportedException)
            {
                _unreadableTerms = sealedTerms;
            }
        }
        else if (stored.CustomTerms is { Length: > 0 } plain)
        {
            terms = plain;
            migrate = true;
        }
        return new PrivacySettings
        {
            Mask = stored.Mask, Secrets = stored.Secrets, Emails = stored.Emails, Phones = stored.Phones, Ids = stored.Ids,
            Ips = stored.Ips, Terms = stored.Terms, CustomTerms = terms,
        };
    }

    private StoredPrivacy WritePrivacy(PrivacySettings privacy)
    {
        string? sealedTerms = null;
        if (privacy.CustomTerms.Length > 0)
        {
            _unreadableTerms = null; // new terms replace ones this account couldn't read
            // Sealed once per change of the terms, not on every save (AppConfig.Writes.cs).
            if (SealedAlready(privacy.CustomTerms) is { } kept) sealedTerms = kept;
            else
            {
                try
                {
                    sealedTerms = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(privacy.CustomTerms), TermsEntropy, DataProtectionScope.CurrentUser));
                    Sealed(privacy.CustomTerms, sealedTerms);
                }
                catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
                {
                    // Never in plain text: without encryption the terms last this session only.
                }
            }
        }
        return new StoredPrivacy
        {
            Mask = privacy.Mask, Secrets = privacy.Secrets, Emails = privacy.Emails, Phones = privacy.Phones, Ids = privacy.Ids,
            Ips = privacy.Ips, Terms = privacy.Terms, ProtectedTerms = sealedTerms ?? _unreadableTerms,
        };
    }

    /// <summary>Save soon: several changes in one UI tick are written once.</summary>
    public void Persist()
    {
        if (_loading) return;
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || !dispatcher.CheckAccess())
        {
            SaveNow();
            return;
        }
        if (_saveScheduled) return;
        _saveScheduled = true;
        dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _saveScheduled = false;
            SaveInBackground(); // copied here, written off the UI thread (AppConfig.Writes.cs)
        });
    }

    /// <summary>Everything settings.json holds, copied as it is now: cheap, on the thread that changed it. Written by
    /// <see cref="SaveNow"/> or, from the UI thread, in the background (AppConfig.Writes.cs).</summary>
    private Stored Snapshot()
    {
        var stored = new Stored
        {
            Providers = Providers.Select(p => p.DeepCopy() with { ApiKey = null }).ToList(),
            ActiveRoute = ActiveRoute,
            Preset = Preset,
            CodePreset = CodePreset == PresetSections.Inherit ? null : CodePreset,
            AgentPreset = AgentPreset == PresetSections.Inherit ? null : AgentPreset,
            AutomationsPreset = AutomationsPreset == PresetSections.Inherit ? null : AutomationsPreset,
            RecentProjects = RecentProjects.ToList(),
            WizardCompleted = WizardCompleted,
            EditorFontSize = EditorFontSize,
            EditorWraps = EditorWraps,
            EditorLineNumbers = EditorLineNumbers,
            TerminalFontSize = TerminalFontSize,
            TerminalShell = TerminalShell,
            AgentShell = AgentShell,
            LastMode = LastMode,
            Theme = Theme,
            ColorTheme = ColorTheme,
            CheckForUpdates = CheckForUpdates,
            // Off is the default: only an explicit "yes" is written.
            LauncherHotkey = LauncherHotkey ? true : null,
            KeepRunningInTray = KeepRunningInTray ? true : null,
            TrayNoticeShown = TrayNoticeShown ? true : null,
            Power = WritePower(),
            WaitOutUsageLimits = WaitOutUsageLimits ? null : false,
            ComputerToolsEnabled = ComputerToolsEnabled,
            BrowserToolsEnabled = BrowserToolsEnabled ? null : false,
            // On is the default: only an explicit "no" is written, the way MachineOwnAppsOnly is.
            AutoCorrectPrompts = AutoCorrectPrompts ? null : false,
            ChatNaming = ChatNamingToStore,
            TurnStyle = TurnStyleToStore,
            PasteAttachmentsEnabled = PasteAttachmentsEnabled ? null : false,
            MachineOwnAppsOnly = MachineOwnAppsOnly ? true : null,
            GuardianPromptSync = GuardianPromptSync ? null : false,
            SkillSources = SkillSourcesRaw,
            ExternalImportOffered = ExternalImportOffered,
            ClaudeCodePath = ClaudeCodePath.Length == 0 ? null : ClaudeCodePath,
            DisabledSkills = DisabledSkills.OrderBy(s => s, StringComparer.Ordinal).ToList(),
            SessionSkills = new Dictionary<string, SessionSkillSelection>(SessionSkills),
            CodeStates = new Dictionary<string, CodeState>(CodeStates),
            ProjectChoices = ProjectChoices.Count == 0 ? null : new Dictionary<string, ChatChoice>(ProjectChoices),
            MovedRoutes = MovedRoutes.Count == 0 ? null : new Dictionary<string, string>(MovedRoutes),
            PendingRouteNotice = PendingRouteNotice,
            AutoMergeProjects = AutoMergeProjects.Count == 0 ? null : AutoMergeProjects.Order(StringComparer.OrdinalIgnoreCase).ToList(),
            WorktreeProjects = WorktreeProjectsToStore,
            CleanUpWorktreeWhenArchived = CleanUpWorktreeWhenArchived ? null : false,
            GuardianSubagents = GuardianSubagents.Count == 0 ? null : new Dictionary<string, int>(GuardianSubagents),
            SparkUrl = SparkUrl,
            SparkUser = SparkUser,
            SparkPin = SparkPin,
            SidebarWidth = SidebarWidth,
            SidebarActiveAgentsCollapsed = SidebarActiveAgentsCollapsed,
            Window = Window,
            QueueResumeChats = QueueResumeChats.Count == 0 ? null : QueueResumeChats.OrderBy(s => s, StringComparer.Ordinal).ToList(),
            QueuePanelOpen = QueuePanelOpen,
            QueuePanelWidth = QueuePanelWidth,
            ChangedFilesScope = ChangedFilesScope,
            PlanPanelOpen = PlanPanelOpen,
            PlanPanelWidth = PlanPanelWidth,
            PlanPanelAutoOpen = PlanPanelAutoOpen,
            ValidationRetryCap = ValidationRetryCap,
            TurnStepCap = TurnStepCap,
            OffersGoalScreenshots = OffersGoalScreenshots ? null : false,
            WorkPictures = WorkPicturesToStore,
            MemoryEnabled = MemoryEnabled,
            PicturesPerRequest = PicturesPerRequest,
            Voice = WriteVoice(),
            Knowledge = WriteKnowledge(),
            GitSyncEnabled = GitSyncEnabled,
            ApiServerEnabled = ApiServerEnabled,
            ApiServerPort = ApiServerPort,
            AgentSavesSkills = AgentSavesSkills,
            SubagentsUsePrimary = SubagentsUsePrimary,
            SwapperConnections = SwapperConnections.Select(c => c.DeepCopy()).ToList(),
            Privacy = WritePrivacy(Privacy),
            SensitiveProjects = SensitiveProjects.Count == 0 ? null : SensitiveProjects.OrderBy(s => s, StringComparer.Ordinal).ToList(),
            LegacyAwsProfilePinned = true,
        };
        return stored;
    }
}
